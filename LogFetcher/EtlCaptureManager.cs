using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace LogFetcher
{
    /// <summary>
    /// Owns this node's .etl recordings. Unlike pktmon, ETW allows several sessions at once, so
    /// this honors the same MaxConcurrentCaptures cap as the live log path. Arms the auto-stop
    /// timer and cleans up .etl files on shutdown.
    /// </summary>
    public sealed class EtlCaptureManager : IDisposable
    {
        private const int CircularBufferMB = 512; // size bound for each .etl; auto-stop bounds duration

        private readonly FabricSharkConfig _config;
        private readonly string _dir;
        private readonly Action<string> _log;
        private readonly ConcurrentDictionary<Guid, Entry> _byGroup = new ConcurrentDictionary<Guid, Entry>();
        private readonly object _startLock = new object();

        private sealed class Entry { public EtlCaptureSession Session; public Timer AutoStop; }

        public EtlCaptureManager(FabricSharkConfig config, string workDir, Action<string> log)
        {
            _config = config;
            _log = log ?? (_ => { });
            _dir = Path.Combine(string.IsNullOrEmpty(workDir) ? Path.GetTempPath() : workDir, "fabricshark-etl");
            try { Directory.CreateDirectory(_dir); } catch { }
        }

        public EtlCaptureSession StartForGroup(Guid group, Uri app, string nodeName, ISet<int> pids)
        {
            lock (_startLock)
            {
                if (_byGroup.TryGetValue(group, out var existing)) return existing.Session;

                int running = _byGroup.Values.Count(e => e.Session.State == CaptureState.Running);
                if (running >= _config.MaxConcurrentCaptures)
                    throw new InvalidOperationException(
                        $"Maximum of {_config.MaxConcurrentCaptures} concurrent captures reached on this node. Stop one first.");

                var session = new EtlCaptureSession(group, app, nodeName, pids.ToList(), CircularBufferMB, _dir, _log);
                session.Start();

                var entry = new Entry { Session = session };
                entry.AutoStop = new Timer(_ => AutoStop(group), null,
                    TimeSpan.FromSeconds(_config.CaptureAutoStopSeconds), Timeout.InfiniteTimeSpan);
                _byGroup[group] = entry;
                return session;
            }
        }

        public EtlCaptureSession GetByGroup(Guid group)
            => _byGroup.TryGetValue(group, out var e) ? e.Session : null;

        public void StopGroup(Guid group)
        {
            if (_byGroup.TryGetValue(group, out var e)) { e.Session.Stop(); _log($"etl {group:N} stopped (manual)"); }
        }

        private void AutoStop(Guid group)
        {
            if (_byGroup.TryGetValue(group, out var e) && e.Session.State == CaptureState.Running)
            {
                e.Session.Stop();
                _log($"etl {group:N} auto-stopped after {_config.CaptureAutoStopSeconds}s");
            }
        }

        public void Dispose()
        {
            foreach (var e in _byGroup.Values)
            {
                try { e.AutoStop?.Dispose(); } catch { }
                try { e.Session.Stop(); } catch { }
                try { e.Session.DeleteFiles(); } catch { }
            }
            _byGroup.Clear();
        }
    }
}
