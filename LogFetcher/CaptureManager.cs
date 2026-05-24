using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Diagnostics.Tracing;

namespace LogFetcher
{
    /// <summary>
    /// Owns the set of live captures on this node: enforces the concurrency cap, arms the
    /// auto-stop timer that protects the node from a forgotten session, and disposes
    /// everything cleanly on service shutdown.
    ///
    /// Captures are indexed by a cluster-wide <b>group id</b> as well as their local id, so
    /// any FabricShark instance acting as coordinator can address "this node's slice of
    /// group G" without knowing the local id the node assigned.
    /// </summary>
    public sealed class CaptureManager : IDisposable
    {
        private readonly FabricSharkConfig _config;
        private readonly int _ownPid;
        private readonly Action<string> _log;
        private readonly ConcurrentDictionary<Guid, Entry> _captures = new ConcurrentDictionary<Guid, Entry>();
        private readonly ConcurrentDictionary<Guid, Guid> _byGroup = new ConcurrentDictionary<Guid, Guid>(); // group -> local id
        private readonly object _startLock = new object();

        private sealed class Entry
        {
            public ILogCaptureSession Session;
            public Timer AutoStop;
        }

        public CaptureManager(FabricSharkConfig config, int ownPid, Action<string> log)
        {
            _config = config;
            _ownPid = ownPid;
            _log = log ?? (_ => { });
        }

        /// <summary>
        /// Starts (or returns the existing) local capture for a group. Idempotent per group so
        /// a retried fan-out, or a poll that races the start, never double-starts a node.
        /// Throws InvalidOperationException at the concurrency cap, or whatever
        /// EtwCaptureSession.Start throws (e.g. UnauthorizedAccessException when not elevated).
        /// </summary>
        /// <summary>
        /// Starts (or returns the existing) real-time ETW log capture for a group. Idempotent
        /// per group. Throws at the concurrency cap or whatever the session's Start throws
        /// (e.g. UnauthorizedAccessException when not elevated).
        /// </summary>
        public ILogCaptureSession StartForGroup(Guid groupId, Uri appName, IReadOnlyDictionary<int, string> targetPids,
                                                IReadOnlySet<TraceEventLevel> levels, Func<Task<IReadOnlyDictionary<int, string>>> reresolve = null)
            => StartInternal(groupId, appName, id => new EtwCaptureSession(
                id, groupId, appName, targetPids, levels,
                _config.MaxBufferedEventsPerCapture, _config.RedactSecrets, _ownPid,
                reresolve, _config.RestartFollowSeconds, _log));

        /// <summary>
        /// Starts (or returns the existing) Windows Event Log capture for a group - surfaces the
        /// .NET crash / SF-runtime errors that the per-PID ETW capture can't see.
        /// </summary>
        public ILogCaptureSession StartForGroupEventLog(Guid groupId, Uri appName, IReadOnlyCollection<string> processNames, IReadOnlySet<TraceEventLevel> levels)
            => StartInternal(groupId, appName, id => new EventLogCaptureSession(
                id, groupId, appName, processNames, levels,
                _config.MaxBufferedEventsPerCapture, _config.RedactSecrets, _log));

        // Shared lifecycle: atomic cap-check + group-idempotency + start + auto-stop timer.
        private ILogCaptureSession StartInternal(Guid groupId, Uri appName, Func<Guid, ILogCaptureSession> build)
        {
            lock (_startLock)
            {
                if (_byGroup.TryGetValue(groupId, out var existingId) &&
                    _captures.TryGetValue(existingId, out var existing))
                {
                    return existing.Session;
                }

                int running = _captures.Values.Count(e => e.Session.State == CaptureState.Running);
                if (running >= _config.MaxConcurrentCaptures)
                    throw new InvalidOperationException(
                        $"Maximum of {_config.MaxConcurrentCaptures} concurrent captures reached on this node. Stop one first.");

                var id = Guid.NewGuid();
                var session = build(id);
                session.Start(); // may throw; nothing registered yet

                var entry = new Entry { Session = session };
                entry.AutoStop = new Timer(
                    _ => AutoStop(id),
                    null,
                    TimeSpan.FromSeconds(_config.CaptureAutoStopSeconds),
                    Timeout.InfiniteTimeSpan);
                _captures[id] = entry;
                _byGroup[groupId] = id;

                _log($"capture {id:N} (group {groupId:N}) started for {appName} ({session.TargetPids.Count} pid(s), {session.EnabledProviderCount} provider/channel(s))");
                return session;
            }
        }

        public ILogCaptureSession Get(Guid localId)
            => _captures.TryGetValue(localId, out var e) ? e.Session : null;

        public ILogCaptureSession GetByGroup(Guid groupId)
            => _byGroup.TryGetValue(groupId, out var id) ? Get(id) : null;

        public IReadOnlyList<ILogCaptureSession> ListActive()
            => _captures.Values.Select(e => e.Session).ToList();

        public void StopGroup(Guid groupId)
        {
            if (_byGroup.TryGetValue(groupId, out var id)) Stop(id);
        }

        public void Stop(Guid localId)
        {
            if (_captures.TryGetValue(localId, out var e))
            {
                e.Session.Stop();
                _log($"capture {localId:N} stopped (manual)");
            }
        }

        private void AutoStop(Guid id)
        {
            if (_captures.TryGetValue(id, out var e) && e.Session.State == CaptureState.Running)
            {
                e.Session.Stop();
                _log($"capture {id:N} auto-stopped after {_config.CaptureAutoStopSeconds}s");
            }
        }

        public void Dispose()
        {
            foreach (var e in _captures.Values)
            {
                try { e.AutoStop?.Dispose(); } catch { }
                try { e.Session.Dispose(); } catch { }
            }
            _captures.Clear();
            _byGroup.Clear();
        }
    }
}
