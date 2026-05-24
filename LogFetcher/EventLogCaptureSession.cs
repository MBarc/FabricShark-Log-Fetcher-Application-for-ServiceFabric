using System;
using System.Collections.Generic;
using System.Diagnostics.Eventing.Reader;
using System.Linq;
using System.Threading;
using Microsoft.Diagnostics.Tracing;

namespace LogFetcher
{
    /// <summary>
    /// Captures persisted Windows Event Log entries - a different channel than the real-time
    /// per-PID ETW session. It catches the .NET crash and Service Fabric runtime errors that
    /// show up in SFX / Event Viewer but never in an app's own ETW stream:
    ///   - Application log: any Error/Critical from ANY source (so we never miss a .NET source
    ///     regardless of flavor: ".NET Runtime" on .NET Framework, "Application Error" /
    ///     "Windows Error Reporting" on modern .NET), PLUS those named crash sources explicitly
    ///     (Windows Error Reporting logs at Information level, so a level filter alone misses it).
    ///   - Microsoft-ServiceFabric Admin/Operational: the SF runtime errors behind SFX health.
    /// Tails channels live via EventLogWatcher and emits the same LogEvent shape as the ETW
    /// capture, so it flows through the same live view, filters, fan-out and export.
    /// </summary>
    public sealed class EventLogCaptureSession : ILogCaptureSession
    {
        // (channel, xpath, scopeToTargetProcessName)
        private static readonly (string Channel, string Xpath, bool NameScope)[] Channels = new[]
        {
            ("Application",
             "*[System[(Level<=2) or Provider[@Name='.NET Runtime' or @Name='Application Error' or @Name='Application Hang' or @Name='Windows Error Reporting']]]",
             true),
            ("Microsoft-ServiceFabric/Admin",       "*[System[(Level<=3)]]", false),
            ("Microsoft-ServiceFabric/Operational", "*[System[(Level<=3)]]", false),
        };

        // Named .NET crash / fault sources. These are the reason this capture exists, so they pass
        // the level filter regardless of which severity checkboxes are ticked (Windows Error
        // Reporting in particular logs at Information level).
        private static readonly HashSet<string> CrashSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { ".NET Runtime", "Application Error", "Application Hang", "Windows Error Reporting" };

        private readonly IReadOnlySet<TraceEventLevel> _levels;
        private readonly int _maxBuffered;
        private readonly bool _redact;
        private readonly IReadOnlyCollection<string> _processNames;
        private readonly Action<string> _log;

        private readonly object _bufferLock = new object();
        private readonly Queue<LogEvent> _buffer = new Queue<LogEvent>();
        private long _seq, _totalCaptured, _totalDropped;
        private readonly List<EventLogWatcher> _watchers = new List<EventLogWatcher>();
        private volatile CaptureState _state = CaptureState.Starting;

        public Guid Id { get; }
        public Guid GroupId { get; }
        public Uri ApplicationName { get; }
        public CaptureState State => _state;
        public long TotalCaptured => Interlocked.Read(ref _totalCaptured);
        public long TotalDropped => Interlocked.Read(ref _totalDropped);
        public IReadOnlyDictionary<int, string> TargetPids { get; } = new Dictionary<int, string>();
        public IReadOnlySet<TraceEventLevel> Levels => _levels;
        public int EnabledProviderCount { get; private set; } // channels successfully watched

        public EventLogCaptureSession(Guid id, Guid groupId, Uri app, IReadOnlyCollection<string> processNames,
                                      IReadOnlySet<TraceEventLevel> levels, int maxBuffered, bool redact, Action<string> log)
        {
            Id = id; GroupId = groupId; ApplicationName = app;
            _processNames = processNames ?? Array.Empty<string>();
            _levels = levels ?? new HashSet<TraceEventLevel>(); _maxBuffered = maxBuffered; _redact = redact;
            _log = log ?? (_ => { });
        }

        public void Start()
        {
            foreach (var c in Channels)
            {
                try
                {
                    var q = new EventLogQuery(c.Channel, PathType.LogName, c.Xpath) { TolerateQueryErrors = true };
                    var w = new EventLogWatcher(q);
                    bool nameScope = c.NameScope;
                    w.EventRecordWritten += (_, e) => { if (e.EventRecord != null) OnRecord(e.EventRecord, nameScope); };
                    w.Enabled = true; // tails events written from here on
                    _watchers.Add(w);
                    EnabledProviderCount++;
                }
                catch (Exception ex)
                {
                    _log($"evtlog {Id:N}: cannot watch channel {c.Channel}: {ex.Message}");
                }
            }
            _state = CaptureState.Running;
            if (EnabledProviderCount == 0) _log($"evtlog {Id:N}: no channels could be watched");
        }

        private void OnRecord(EventRecord rec, bool nameScope)
        {
            try
            {
                int level = rec.Level ?? 4;
                // Keep if the severity is one the user selected, OR it's a named crash source (always).
                // 0 = LogAlways and always passes.
                if (level != 0 && !_levels.Contains((TraceEventLevel)level) && !IsCrashSource(rec)) return;

                string message = SafeDescription(rec);

                // Application-channel events are best-effort scoped to the target app's process
                // name (e.g. "TRPDashboard.exe"); SF-channel events are included as-is.
                if (nameScope && _processNames.Count > 0 &&
                    !_processNames.Any(n => (message ?? "").IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0))
                    return;

                if (_redact) message = Redactor.Apply(message);

                var evt = new LogEvent
                {
                    Seq = Interlocked.Increment(ref _seq),
                    TimeStampUtc = (rec.TimeCreated ?? DateTime.Now).ToUniversalTime(),
                    ProcessId = rec.ProcessId ?? 0,
                    ProcessName = string.Empty,
                    ProviderName = rec.ProviderName ?? rec.LogName ?? "EventLog",
                    EventName = "Id " + rec.Id,
                    Level = level,
                    LevelName = SafeLevelName(rec, level),
                    Message = message,
                };

                Interlocked.Increment(ref _totalCaptured);
                lock (_bufferLock)
                {
                    _buffer.Enqueue(evt);
                    while (_buffer.Count > _maxBuffered) { _buffer.Dequeue(); Interlocked.Increment(ref _totalDropped); }
                }
            }
            catch { /* never let a bad record kill the watcher */ }
            finally { try { rec.Dispose(); } catch { } }
        }

        private static bool IsCrashSource(EventRecord rec)
        {
            try { return rec.ProviderName != null && CrashSources.Contains(rec.ProviderName); }
            catch { return false; }
        }

        private static string SafeDescription(EventRecord rec)
        {
            try { var d = rec.FormatDescription(); if (!string.IsNullOrEmpty(d)) return d.Replace("\r\n", " ").Replace("\n", " ").Trim(); }
            catch { }
            try
            {
                if (rec.Properties != null && rec.Properties.Count > 0)
                    return string.Join(" | ", rec.Properties.Select(p => Convert.ToString(p.Value)));
            }
            catch { }
            return "(no description; Event ID " + rec.Id + ")";
        }

        private static string SafeLevelName(EventRecord rec, int level)
        {
            try { var n = rec.LevelDisplayName; if (!string.IsNullOrEmpty(n)) return n; } catch { }
            return level switch { 1 => "Critical", 2 => "Error", 3 => "Warning", 4 => "Information", 5 => "Verbose", _ => "LogAlways" };
        }

        public List<LogEvent> Snapshot(long afterSeq = 0)
        {
            lock (_bufferLock)
                return afterSeq <= 0 ? _buffer.ToList() : _buffer.Where(e => e.Seq > afterSeq).ToList();
        }

        public void Stop()
        {
            if (_state == CaptureState.Running) _state = CaptureState.Stopped;
            foreach (var w in _watchers)
            {
                try { w.Enabled = false; } catch { }
                try { w.Dispose(); } catch { }
            }
            _watchers.Clear();
        }

        public void Dispose() => Stop();
    }
}
