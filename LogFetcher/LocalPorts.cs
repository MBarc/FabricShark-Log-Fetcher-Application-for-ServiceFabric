using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace LogFetcher
{
    /// <summary>
    /// Maps target process IDs to the TCP ports they are LISTENING on, via the Windows TCP
    /// table. We use this to seed pktmon filters so a network capture is scoped to the target
    /// app's own traffic rather than the whole NIC. Best-effort: if it returns nothing, the
    /// caller falls back to an unfiltered (headers-only) capture and says so in the UI.
    /// </summary>
    public static class LocalPorts
    {
        private const int AF_INET = 2;
        private const int TCP_TABLE_OWNER_PID_ALL = 5;
        private const uint MIB_TCP_STATE_LISTEN = 2;

        // Port is stored big-endian in the low two bytes of the DWORD.
        private static int Port(int raw) => ((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF);

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedTcpTable(
            IntPtr pTcpTable, ref int pdwSize, bool bOrder, int ulAf, int tableClass, uint reserved);

        public static HashSet<int> ListeningTcpPortsForPids(ISet<int> pids)
        {
            var ports = new HashSet<int>();
            if (pids == null || pids.Count == 0) return ports;

            int size = 0;
            // First call sizes the buffer.
            GetExtendedTcpTable(IntPtr.Zero, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
            if (size <= 0) return ports;

            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (GetExtendedTcpTable(buffer, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0) != 0)
                    return ports;

                // MIB_TCPTABLE_OWNER_PID: DWORD count, then fixed-size rows of 6 DWORDs (24 bytes):
                // state, localAddr, localPort, remoteAddr, remotePort, owningPid.
                int count = Marshal.ReadInt32(buffer);
                int rowStart = 4;
                const int rowSize = 24;
                for (int i = 0; i < count; i++)
                {
                    int b = rowStart + i * rowSize;
                    uint state = (uint)Marshal.ReadInt32(buffer, b);
                    int localPortRaw = Marshal.ReadInt32(buffer, b + 8);
                    int owningPid = Marshal.ReadInt32(buffer, b + 20);

                    if (state != MIB_TCP_STATE_LISTEN) continue;
                    if (!pids.Contains(owningPid)) continue;

                    int port = Port(localPortRaw);
                    if (port > 0) ports.Add(port);
                }
            }
            catch
            {
                // Best-effort; return whatever we gathered.
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
            return ports;
        }

        /// <summary>
        /// The REMOTE ports of the app's outbound connections (its dependency services). We look at
        /// the target PIDs' non-listening connections whose LOCAL port is ephemeral (not one of the
        /// app's listening ports) - those are connections the app initiated, and their remote port
        /// is the dependency's service port. Unlike inbound, outbound sockets are owned by the app
        /// process, so this works even for http.sys apps. Sampled at capture start.
        /// </summary>
        public static HashSet<int> OutboundTcpPortsForPids(ISet<int> pids, ISet<int> listeningPorts)
        {
            var ports = new HashSet<int>();
            if (pids == null || pids.Count == 0) return ports;
            listeningPorts ??= new HashSet<int>();

            int size = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
            if (size <= 0) return ports;

            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (GetExtendedTcpTable(buffer, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0) != 0)
                    return ports;

                int count = Marshal.ReadInt32(buffer);
                int rowStart = 4;
                const int rowSize = 24;
                for (int i = 0; i < count; i++)
                {
                    int b = rowStart + i * rowSize;
                    uint state = (uint)Marshal.ReadInt32(buffer, b);
                    int localPortRaw = Marshal.ReadInt32(buffer, b + 8);
                    int remotePortRaw = Marshal.ReadInt32(buffer, b + 16);
                    int owningPid = Marshal.ReadInt32(buffer, b + 20);

                    if (state == MIB_TCP_STATE_LISTEN) continue;
                    if (!pids.Contains(owningPid)) continue;

                    int remotePort = Port(remotePortRaw);
                    if (remotePort <= 0) continue;
                    // Skip inbound-accepted connections (local port == a listening port); keep
                    // outbound ones, whose remote port is the dependency service port.
                    if (listeningPorts.Contains(Port(localPortRaw))) continue;
                    ports.Add(remotePort);
                }
            }
            catch
            {
                // Best-effort.
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
            return ports;
        }
    }
}
