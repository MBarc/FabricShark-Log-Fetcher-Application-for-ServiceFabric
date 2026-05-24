using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace LogFetcher
{
    /// <summary>
    /// One node's network (packet) capture for a group, driven by pktmon. Produces an .etl,
    /// converted to .pcapng on stop where the OS supports it. Filtered to the target app's
    /// listening ports when we can resolve them; otherwise an unfiltered, header-truncated
    /// capture of the node.
    /// </summary>
    public sealed class NetworkCaptureSession
    {
        public Guid GroupId { get; }
        public Uri ApplicationName { get; }
        public string NodeName { get; }
        public IReadOnlyCollection<int> FilterPorts { get; }
        public int PktSizeBytes { get; }
        public DateTime StartedUtc { get; private set; }
        public DateTime? StoppedUtc { get; private set; }
        public CaptureState State { get; private set; } = CaptureState.Starting;
        public string FaultMessage { get; private set; }
        public bool PcapngReady { get; private set; }

        private readonly string _etlPath;
        private readonly string _pcapngPath;
        private readonly int _maxFileMB;
        private readonly Action<string> _log;

        public NetworkCaptureSession(Guid groupId, Uri app, string nodeName, IReadOnlyCollection<int> ports,
                                     int pktSizeBytes, int maxFileMB, string dir, Action<string> log)
        {
            GroupId = groupId;
            ApplicationName = app;
            NodeName = nodeName;
            FilterPorts = ports ?? Array.Empty<int>();
            PktSizeBytes = pktSizeBytes;
            _maxFileMB = maxFileMB;
            _log = log ?? (_ => { });
            _etlPath = Path.Combine(dir, groupId.ToString("N") + ".etl");
            _pcapngPath = Path.Combine(dir, groupId.ToString("N") + ".pcapng");
        }

        public void Start()
        {
            PktMon.Reset(); // clear any stale session/filters first
            foreach (var p in FilterPorts)
            {
                var r = PktMon.AddPortFilter(p);
                if (!r.Ok) _log($"net {GroupId:N}: filter add {p} failed: {r.Output}");
            }

            // Fresh capture file each start.
            try { if (File.Exists(_etlPath)) File.Delete(_etlPath); } catch { }
            var start = PktMon.Start(_etlPath, PktSizeBytes, _maxFileMB);
            if (!start.Ok)
            {
                State = CaptureState.Faulted;
                FaultMessage = string.IsNullOrEmpty(start.Output) ? "pktmon failed to start" : start.Output;
                PktMon.Reset();
                _log($"net {GroupId:N}: start failed: {FaultMessage}");
                return;
            }
            StartedUtc = DateTime.UtcNow;
            State = CaptureState.Running;
            _log($"net {GroupId:N}: started ({(FilterPorts.Count == 0 ? "unfiltered" : FilterPorts.Count + " port filter(s)")}, pkt-size {PktSizeBytes})");
        }

        public void Stop()
        {
            if (State != CaptureState.Running) return;
            PktMon.Stop();
            StoppedUtc = DateTime.UtcNow;
            State = CaptureState.Stopped;
            try { PcapngReady = PktMon.ConvertToPcapng(_etlPath, _pcapngPath) && File.Exists(_pcapngPath); }
            catch { PcapngReady = false; }
            PktMon.Reset(); // release the global filters so another capture can run
            _log($"net {GroupId:N}: stopped (pcapng {(PcapngReady ? "ready" : "unavailable; .etl only")})");
        }

        /// <summary>Path + filename to serve for download (pcapng if available, else the raw etl).</summary>
        public (string Path, string FileName) DownloadFile()
        {
            if (PcapngReady && File.Exists(_pcapngPath)) return (_pcapngPath, FileBase() + ".pcapng");
            return (_etlPath, FileBase() + ".etl");
        }

        private string FileBase()
        {
            var appShort = ApplicationName?.ToString().Replace("fabric:/", "").Replace('/', '-') ?? "capture";
            var safe = new string(appShort.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_').ToArray());
            return $"fabricshark-net-{safe}-{NodeName}";
        }

        // pktmon is a per-node singleton, so its global counters ARE this capture's. Only
        // meaningful while running; (-1,-1) otherwise.
        public (long Packets, long Bytes) ReadCounters()
            => State == CaptureState.Running ? PktMon.ReadCounters() : (-1, -1);

        public long FileSizeBytes()
        {
            try
            {
                var path = (PcapngReady && File.Exists(_pcapngPath)) ? _pcapngPath : _etlPath;
                return File.Exists(path) ? new FileInfo(path).Length : 0;
            }
            catch { return 0; }
        }

        public void DeleteFiles()
        {
            try { if (File.Exists(_etlPath)) File.Delete(_etlPath); } catch { }
            try { if (File.Exists(_pcapngPath)) File.Delete(_pcapngPath); } catch { }
        }
    }
}
