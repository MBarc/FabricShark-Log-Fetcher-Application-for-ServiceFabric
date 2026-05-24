using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace LogFetcher
{
    /// <summary>
    /// Owns this node's network captures. Because pktmon is a machine-wide singleton, only one
    /// network capture may run per node at a time - enforced here. Arms the same auto-stop
    /// safety timer as the log path and cleans up capture files on shutdown.
    /// </summary>
    public sealed class NetworkCaptureManager : IDisposable
    {
        private readonly FabricSharkConfig _config;
        private readonly string _dir;
        private readonly Action<string> _log;
        private readonly ConcurrentDictionary<Guid, Entry> _byGroup = new ConcurrentDictionary<Guid, Entry>();
        private readonly object _gate = new object();
        private Guid _runningGroup = Guid.Empty;

        private sealed class Entry
        {
            public NetworkCaptureSession Session;
            public Timer AutoStop;
        }

        public NetworkCaptureManager(FabricSharkConfig config, string workDir, Action<string> log)
        {
            _config = config;
            _log = log ?? (_ => { });
            _dir = Path.Combine(string.IsNullOrEmpty(workDir) ? Path.GetTempPath() : workDir, "fabricshark-net");
            try { Directory.CreateDirectory(_dir); } catch { }
        }

        /// <summary>
        /// Starts (or returns the existing) network capture for a group. Throws
        /// InvalidOperationException if another group is already capturing on this node
        /// (pktmon singleton) or if network capture is disabled by config.
        /// </summary>
        public NetworkCaptureSession StartForGroup(Guid group, Uri app, string nodeName, IReadOnlyCollection<int> filterPorts)
        {
            if (!_config.EnableNetworkCapture)
                throw new InvalidOperationException("Network capture is disabled on this cluster (FabricShark_EnableNetworkCapture=false).");

            lock (_gate)
            {
                if (_byGroup.TryGetValue(group, out var existing)) return existing.Session;

                if (_runningGroup != Guid.Empty && _byGroup.TryGetValue(_runningGroup, out var cur)
                    && cur.Session.State == CaptureState.Running)
                {
                    throw new InvalidOperationException(
                        "A network capture is already running on this node (pktmon allows one at a time). Stop it first.");
                }

                // Ports are resolved by the caller (PID-owned listening ports + the app's declared
                // endpoint ports). Empty => unfiltered (whole-node) capture, headers-only.
                var ports = filterPorts?.ToList() ?? new System.Collections.Generic.List<int>();
                int pktSize = _config.NetworkHeadersOnlyBytes;
                var session = new NetworkCaptureSession(group, app, nodeName, ports, pktSize,
                    _config.NetworkCaptureMaxFileMB, _dir, _log);
                session.Start();

                var entry = new Entry { Session = session };
                entry.AutoStop = new Timer(_ => AutoStop(group), null,
                    TimeSpan.FromSeconds(_config.CaptureAutoStopSeconds), Timeout.InfiniteTimeSpan);
                _byGroup[group] = entry;
                _runningGroup = group;
                return session;
            }
        }

        public NetworkCaptureSession GetByGroup(Guid group)
            => _byGroup.TryGetValue(group, out var e) ? e.Session : null;

        public void StopGroup(Guid group)
        {
            if (_byGroup.TryGetValue(group, out var e))
            {
                e.Session.Stop();
                lock (_gate) { if (_runningGroup == group) _runningGroup = Guid.Empty; }
                _log($"net {group:N} stopped (manual)");
            }
        }

        private void AutoStop(Guid group)
        {
            if (_byGroup.TryGetValue(group, out var e) && e.Session.State == CaptureState.Running)
            {
                e.Session.Stop();
                lock (_gate) { if (_runningGroup == group) _runningGroup = Guid.Empty; }
                _log($"net {group:N} auto-stopped after {_config.CaptureAutoStopSeconds}s");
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
            try { PktMon.Reset(); } catch { }
        }
    }
}
