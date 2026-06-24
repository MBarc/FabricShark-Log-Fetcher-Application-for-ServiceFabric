using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;

namespace LogFetcher
{
    public enum CaptureState { Starting, Running, Stopped, Faulted }

    /// <summary>
    /// A single real-time ETW capture, scoped to one target application's processes on
    /// THIS node. This is the packet-capture analogue: we open a live trace session,
    /// enable every ETW provider the target processes have registered, then keep only the
    /// events whose ProcessID belongs to the target (and never our own).
    ///
    /// Restart-following: if a reresolve delegate is supplied, a timer periodically re-asks SF
    /// for the app's current PIDs on this node. When a restarted process shows up with a new
    /// PID we add it to the filter AND enable the providers it registered - otherwise a crash/
    /// restart mid-capture would silently go dark, exactly when you need the logs most.
    ///
    /// One session == one OS-level ETW session + one background processing thread. The PID set
    /// is a volatile snapshot reference, swapped atomically; provider enabling is serialized.
    /// </summary>
    public sealed class EtwCaptureSession : ILogCaptureSession
    {
        // The .NET runtime registers its own provider in every managed process. At Verbose
        // with all keywords it emits a torrent of GC/JIT events that would bury the app's
        // own logs, so when we encounter it we keep only the genuinely useful keywords.
        private const string ClrProviderName = "Microsoft-Windows-DotNETRuntime";
        private const ulong ClrException = 0x8000;   // ExceptionKeyword
        private const ulong ClrLoader = 0x8;         // LoaderKeyword

        private readonly string _sessionName;
        private volatile IReadOnlyDictionary<int, string> _targetPids; // pid -> process name (swapped on restart-follow)
        private readonly IReadOnlySet<TraceEventLevel> _levels;
        private readonly int _maxBuffered;
        private readonly bool _redact;
        private readonly int _ownPid;
        private readonly Func<Task<IReadOnlyDictionary<int, string>>> _reresolve;
        private readonly int _followSeconds;
        private readonly Action<string> _log;

        private readonly object _bufferLock = new object();
        private readonly Queue<LogEvent> _buffer = new Queue<LogEvent>();
        private long _seq;
        private long _totalCaptured;
        private long _totalDropped;

        // Provider enabling is serialized (start + follow timer both touch the session).
        private readonly object _providerLock = new object();
        private readonly HashSet<Guid> _enabledProviders = new HashSet<Guid>();
        private readonly HashSet<int> _scannedPids = new HashSet<int>();
        private volatile int _enabledProviderCount;
        private int _restartFollowCount;

        private TraceEventSession _session;
        private Thread _processingThread;
        private Timer _followTimer;
        private volatile CaptureState _state = CaptureState.Starting;

        public Guid Id { get; }
        public Guid GroupId { get; }
        public Uri ApplicationName { get; }
        public DateTime StartedUtc { get; private set; }
        public DateTime? StoppedUtc { get; private set; }
        public int EnabledProviderCount => _enabledProviderCount;
        public int RestartFollowCount => Volatile.Read(ref _restartFollowCount);
        public string FaultMessage { get; private set; }
        public CaptureState State => _state;
        public long TotalCaptured => Interlocked.Read(ref _totalCaptured);
        public long TotalDropped => Interlocked.Read(ref _totalDropped);
        public IReadOnlyDictionary<int, string> TargetPids => _targetPids;
        public IReadOnlySet<TraceEventLevel> Levels => _levels;

        public EtwCaptureSession(
            Guid id,
            Guid groupId,
            Uri applicationName,
            IReadOnlyDictionary<int, string> targetPids,
            IReadOnlySet<TraceEventLevel> levels,
            int maxBuffered,
            bool redact,
            int ownPid,
            Func<Task<IReadOnlyDictionary<int, string>>> reresolve,
            int followSeconds,
            Action<string> log)
        {
            Id = id;
            GroupId = groupId;
            ApplicationName = applicationName;
            _targetPids = targetPids ?? new Dictionary<int, string>();
            _levels = levels ?? new HashSet<TraceEventLevel>();
            _maxBuffered = maxBuffered;
            _redact = redact;
            _ownPid = ownPid;
            _reresolve = reresolve;
            _followSeconds = followSeconds;
            _log = log ?? (_ => { });
            // ETW session names are machine-global; prefix + id keeps ours unique and
            // identifiable (and orphan sessions easy to spot with `logman query -ets`).
            _sessionName = "FabricShark-" + id.ToString("N");
        }

        /// <summary>
        /// Opens the ETW session and starts processing. Throws on failure to start
        /// (most commonly UnauthorizedAccessException when the service is not running
        /// elevated / as LocalSystem) so the caller can surface a precise message.
        /// </summary>
        public void Start()
        {
            // StopOnDispose guarantees the kernel session dies with this object, even on
            // an unclean shutdown - no orphaned sessions leaking buffers on the node.
            _session = new TraceEventSession(_sessionName) { StopOnDispose = true };

            EnableProvidersFor(_targetPids.Keys.ToList());
            if (_enabledProviderCount == 0)
            {
                // No registered providers yet usually means the target processes are managed
                // but have not instantiated any EventSource, or are native. Restart-following
                // (or a later reproduce) will pick providers up as they appear.
                _log($"capture {Id:N}: no ETW providers registered in target PIDs yet");
            }

            _session.Source.Dynamic.All += OnEvent;

            _processingThread = new Thread(ProcessLoop)
            {
                IsBackground = true,
                Name = "FabricShark-Capture-" + Id.ToString("N").Substring(0, 8),
            };
            StartedUtc = DateTime.UtcNow;
            _state = CaptureState.Running;
            _processingThread.Start();

            if (_reresolve != null && _followSeconds > 0)
            {
                var period = TimeSpan.FromSeconds(_followSeconds);
                _followTimer = new Timer(_ => Follow(), null, period, period);
            }
        }

        // Enable the ETW providers registered in the given PIDs that we have not enabled yet.
        // Safe to call on a running session (start thread and the follow timer both use it).
        private void EnableProvidersFor(IReadOnlyCollection<int> pids)
        {
            lock (_providerLock)
            {
                if (_session == null) return;
                foreach (var pid in pids)
                {
                    if (!_scannedPids.Add(pid)) continue; // already scanned this pid

                    IEnumerable<Guid> guids;
                    try { guids = TraceEventProviders.GetRegisteredProvidersInProcess(pid); }
                    catch (Exception ex)
                    {
                        _log($"capture {Id:N}: could not enumerate providers for pid {pid}: {ex.Message}");
                        continue;
                    }

                    foreach (var g in guids)
                    {
                        if (!_enabledProviders.Add(g)) continue; // already enabled
                        string name;
                        try { name = TraceEventProviders.GetProviderName(g); }
                        catch { name = g.ToString(); }
                        try
                        {
                            if (string.Equals(name, ClrProviderName, StringComparison.OrdinalIgnoreCase))
                                _session.EnableProvider(g, TraceEventLevel.Informational, ClrException | ClrLoader);
                            else
                                _session.EnableProvider(g, TraceEventLevel.Verbose, ulong.MaxValue);
                        }
                        catch (Exception ex)
                        {
                            _enabledProviders.Remove(g);
                            _log($"capture {Id:N}: failed to enable provider {name} ({g}): {ex.Message}");
                        }
                    }
                }
                _enabledProviderCount = _enabledProviders.Count;
            }
        }

        // Re-resolve the app's current PIDs and fold in any new ones (a restarted process gets
        // a fresh PID). Union semantics: never drop a PID on a transient query miss; a dead PID
        // simply stops producing events.
        private async void Follow()
        {
            if (_state != CaptureState.Running) return;
            try
            {
                var fresh = _reresolve == null ? null : await _reresolve().ConfigureAwait(false);
                if (fresh == null || fresh.Count == 0) return;

                var current = _targetPids;
                var newPids = fresh.Keys.Where(p => !current.ContainsKey(p)).ToList();
                if (newPids.Count == 0) return;

                var merged = new Dictionary<int, string>(current);
                foreach (var kv in fresh) merged[kv.Key] = kv.Value;
                _targetPids = merged; // atomic reference swap; OnEvent sees the new set next event

                EnableProvidersFor(newPids);
                Interlocked.Add(ref _restartFollowCount, newPids.Count);
                _log($"capture {Id:N}: restart-follow picked up {newPids.Count} new pid(s): {string.Join(",", newPids)}");
            }
            catch (Exception ex)
            {
                _log($"capture {Id:N}: restart-follow failed: {ex.Message}");
            }
        }

        private void ProcessLoop()
        {
            try
            {
                // Blocks until the session is disposed/stopped.
                _session.Source.Process();
                if (_state == CaptureState.Running) _state = CaptureState.Stopped;
            }
            catch (Exception ex)
            {
                _state = CaptureState.Faulted;
                FaultMessage = ex.Message;
                _log($"capture {Id:N}: processing loop faulted: {ex}");
            }
            finally
            {
                StoppedUtc ??= DateTime.UtcNow;
            }
        }

        private void OnEvent(TraceEvent data)
        {
            int pid = data.ProcessID;
            var targets = _targetPids; // volatile snapshot
            // The two filters that make this a per-app tap: keep only the target's
            // processes, and never capture our own events (that would feedback-loop,
            // since this service is itself an EventSource).
            if (pid == _ownPid) return;
            if (!targets.TryGetValue(pid, out var procName)) return;
            if (data.Level != TraceEventLevel.Always && !_levels.Contains(data.Level)) return;
            // Drop ETW manifest plumbing: "ManifestData" events (id 0xFFFE) are a provider's own
            // self-describing manifest blob, not log content. They have no message template, so
            // they render as a useless "Format=.., PayloadLength=.." field dump. TraceEvent's
            // parser has already consumed them to decode the real events by the time we get here.
            if ((int)data.ID == 0xFFFE || data.EventName == "ManifestData") return;

            string message = SafeFormat(data);
            var payload = ExtractPayload(data);
            if (_redact)
            {
                message = Redactor.Apply(message);
                if (payload != null)
                {
                    foreach (var k in payload.Keys.ToList())
                        payload[k] = Redactor.Apply(payload[k]);
                }
            }

            var evt = new LogEvent
            {
                Seq = Interlocked.Increment(ref _seq),
                TimeStampUtc = data.TimeStamp.ToUniversalTime(),
                ProcessId = pid,
                ProcessName = string.IsNullOrEmpty(procName) ? data.ProcessName : procName,
                ProviderName = data.ProviderName,
                EventName = data.EventName,
                Level = (int)data.Level,
                LevelName = data.Level.ToString(),
                Message = message,
                Payload = payload,
            };

            Interlocked.Increment(ref _totalCaptured);
            lock (_bufferLock)
            {
                _buffer.Enqueue(evt);
                while (_buffer.Count > _maxBuffered)
                {
                    _buffer.Dequeue();
                    Interlocked.Increment(ref _totalDropped);
                }
            }
        }

        // FormattedMessage is null when the manifest has no message template; fall back to
        // a name=value rendering of the payload so the event is never blank.
        private static string SafeFormat(TraceEvent data)
        {
            try
            {
                var msg = data.FormattedMessage;
                if (!string.IsNullOrEmpty(msg)) return msg;
            }
            catch { /* some events throw while formatting; fall through */ }

            try
            {
                var names = data.PayloadNames;
                if (names == null || names.Length == 0) return data.EventName ?? string.Empty;
                var sb = new StringBuilder();
                for (int i = 0; i < names.Length; i++)
                {
                    if (i > 0) sb.Append(", ");
                    sb.Append(names[i]).Append('=').Append(SafeValue(data, i));
                }
                return sb.ToString();
            }
            catch
            {
                return data.EventName ?? string.Empty;
            }
        }

        private static Dictionary<string, string> ExtractPayload(TraceEvent data)
        {
            try
            {
                var names = data.PayloadNames;
                if (names == null || names.Length == 0) return null;
                var dict = new Dictionary<string, string>(names.Length);
                for (int i = 0; i < names.Length; i++)
                    dict[names[i]] = SafeValue(data, i);
                return dict;
            }
            catch
            {
                return null;
            }
        }

        private static string SafeValue(TraceEvent data, int index)
        {
            try { return Convert.ToString(data.PayloadValue(index)) ?? string.Empty; }
            catch { return string.Empty; }
        }

        /// <summary>Returns a copy of all retained events with Seq greater than <paramref name="afterSeq"/>.</summary>
        public List<LogEvent> Snapshot(long afterSeq = 0)
        {
            lock (_bufferLock)
            {
                return afterSeq <= 0
                    ? _buffer.ToList()
                    : _buffer.Where(e => e.Seq > afterSeq).ToList();
            }
        }

        public void Stop()
        {
            if (_state == CaptureState.Running) _state = CaptureState.Stopped;
            StoppedUtc ??= DateTime.UtcNow;
            try { _followTimer?.Dispose(); } catch { }
            _followTimer = null;
            try { _session?.Stop(); } catch { /* already gone */ }
        }

        public void Dispose()
        {
            Stop();
            try { _session?.Dispose(); } catch { /* already gone */ }
            _session = null;
        }
    }
}
