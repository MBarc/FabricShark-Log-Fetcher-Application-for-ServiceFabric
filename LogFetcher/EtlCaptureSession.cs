using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;

namespace LogFetcher
{
    /// <summary>
    /// One node's ETW capture recorded straight to a <c>.etl</c> file for offline analysis in
    /// PerfView / WPA. Unlike the live log capture, there is no in-process callback or PID
    /// filtering - a file-mode session writes the enabled providers' events directly to disk.
    ///
    /// We enable the providers the target's processes registered (so it is scoped to the
    /// provider set the app uses, not the whole machine), with the noisy CLR provider reduced
    /// to Exception+Loader. Because the same code re-registers the same providers, a restart is
    /// captured automatically. Filter by process in PerfView for exact scoping.
    /// </summary>
    public sealed class EtlCaptureSession
    {
        private const string ClrProviderName = "Microsoft-Windows-DotNETRuntime";
        private const ulong ClrException = 0x8000;
        private const ulong ClrLoader = 0x8;

        public Guid GroupId { get; }
        public Uri ApplicationName { get; }
        public string NodeName { get; }
        public IReadOnlyCollection<int> Pids { get; }
        public int EnabledProviderCount { get; private set; }
        public DateTime StartedUtc { get; private set; }
        public DateTime? StoppedUtc { get; private set; }
        public CaptureState State { get; private set; } = CaptureState.Starting;
        public string FaultMessage { get; private set; }

        private readonly int _circularMB;
        private readonly string _etlPath;
        private readonly Action<string> _log;
        private TraceEventSession _session;

        public EtlCaptureSession(Guid group, Uri app, string nodeName, IReadOnlyCollection<int> pids,
                                 int circularMB, string dir, Action<string> log)
        {
            GroupId = group;
            ApplicationName = app;
            NodeName = nodeName;
            Pids = pids ?? Array.Empty<int>();
            _circularMB = circularMB;
            _log = log ?? (_ => { });
            _etlPath = Path.Combine(dir, group.ToString("N") + ".etl");
        }

        public void Start()
        {
            try { if (File.Exists(_etlPath)) File.Delete(_etlPath); } catch { }
            try
            {
                // File-mode, circular so the .etl is size-bounded; the OS writes events to it.
                _session = new TraceEventSession("FabricShark-Etl-" + GroupId.ToString("N"), _etlPath)
                {
                    StopOnDispose = true,
                    CircularBufferMB = _circularMB,
                };

                var seen = new HashSet<Guid>();
                foreach (var pid in Pids)
                {
                    IEnumerable<Guid> guids;
                    try { guids = TraceEventProviders.GetRegisteredProvidersInProcess(pid); }
                    catch (Exception ex) { _log($"etl {GroupId:N}: provider enum for pid {pid} failed: {ex.Message}"); continue; }

                    foreach (var g in guids)
                    {
                        if (!seen.Add(g)) continue;
                        string name;
                        try { name = TraceEventProviders.GetProviderName(g); }
                        catch { name = g.ToString(); }
                        try
                        {
                            if (string.Equals(name, ClrProviderName, StringComparison.OrdinalIgnoreCase))
                                _session.EnableProvider(g, TraceEventLevel.Informational, ClrException | ClrLoader);
                            else
                                _session.EnableProvider(g, TraceEventLevel.Verbose, ulong.MaxValue);
                            EnabledProviderCount++;
                        }
                        catch (Exception ex) { _log($"etl {GroupId:N}: enable {name} failed: {ex.Message}"); }
                    }
                }

                StartedUtc = DateTime.UtcNow;
                State = CaptureState.Running;
                _log($"etl {GroupId:N}: recording {EnabledProviderCount} provider(s) to {_etlPath}");
            }
            catch (UnauthorizedAccessException)
            {
                State = CaptureState.Faulted;
                FaultMessage = "ETW session requires LocalSystem on this node";
            }
            catch (Exception ex)
            {
                State = CaptureState.Faulted;
                FaultMessage = ex.Message;
                _log($"etl {GroupId:N}: start failed: {ex.Message}");
            }
        }

        public void Stop()
        {
            if (State != CaptureState.Running) return;
            State = CaptureState.Stopped;
            StoppedUtc = DateTime.UtcNow;
            try { _session?.Dispose(); } catch { } // disposing finalizes/flushes the .etl
            _session = null;
            _log($"etl {GroupId:N}: stopped");
        }

        public (string Path, string FileName) DownloadFile()
        {
            var appShort = ApplicationName?.ToString().Replace("fabric:/", "").Replace('/', '-') ?? "capture";
            var safe = new string(appShort.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_').ToArray());
            return (_etlPath, $"fabricshark-etl-{safe}-{NodeName}.etl");
        }

        public long FileSizeBytes()
        {
            try { return File.Exists(_etlPath) ? new FileInfo(_etlPath).Length : 0; }
            catch { return 0; }
        }

        public void DeleteFiles()
        {
            try { if (File.Exists(_etlPath)) File.Delete(_etlPath); } catch { }
        }
    }
}
