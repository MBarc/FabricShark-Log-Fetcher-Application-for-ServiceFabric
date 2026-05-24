using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json;

namespace LogFetcher
{
    /// <summary>
    /// Thin wrapper over the in-box <c>pktmon</c> CLI (Windows 10 1809+/Server 2019+). We run
    /// as LocalSystem so the elevated requirement is met. pktmon is a SINGLETON per machine -
    /// one active capture at a time - which NetworkCaptureManager enforces.
    ///
    /// .pcapng conversion needs a newer build (Win10 2004+/Server 2022); ConvertToPcapng
    /// returns false on older hosts and the caller serves the raw .etl instead.
    /// </summary>
    public static class PktMon
    {
        public readonly struct Result
        {
            public int ExitCode { get; init; }
            public string Output { get; init; }
            public bool Ok => ExitCode == 0;
        }

        private static Result Run(string args, int timeoutMs = 30000)
        {
            try
            {
                var psi = new ProcessStartInfo("pktmon", args)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                using var p = Process.Start(psi);
                string o = p.StandardOutput.ReadToEnd();
                string e = p.StandardError.ReadToEnd();
                if (!p.WaitForExit(timeoutMs))
                {
                    try { p.Kill(); } catch { }
                    return new Result { ExitCode = -2, Output = "pktmon timed out" };
                }
                return new Result { ExitCode = p.ExitCode, Output = (o + e).Trim() };
            }
            catch (Exception ex)
            {
                // Most commonly: pktmon not present on this OS build.
                return new Result { ExitCode = -1, Output = ex.Message };
            }
        }

        public static bool IsAvailable() => Run("help", 8000).ExitCode != -1;

        /// <summary>Stop any running capture and clear global filters (idempotent cleanup).</summary>
        public static void Reset()
        {
            Run("stop");
            Run("filter remove");
        }

        public static Result AddPortFilter(int port) => Run($"filter add FabricShark -p {port}");

        public static Result Start(string etlPath, int pktSizeBytes, int maxFileMB)
            => Run($"start --capture --pkt-size {pktSizeBytes} --file-name \"{etlPath}\" --file-size {maxFileMB}");

        public static Result Stop() => Run("stop");

        public static bool ConvertToPcapng(string etlPath, string pcapngPath)
            => Run($"pcapng \"{etlPath}\" -o \"{pcapngPath}\"", 120000).Ok;

        /// <summary>
        /// Best-effort live packet/byte totals from `pktmon counters --json`. Returns (-1,-1)
        /// when unavailable. The JSON schema isn't documented/stable across builds, so we walk
        /// it generically and take the largest packet-ish and byte-ish totals (ignoring drop
        /// counters). Confirm/adjust against real cluster output if the numbers look off.
        /// </summary>
        public static (long Packets, long Bytes) ReadCounters()
        {
            var r = Run("counters --json", 15000);
            if (!r.Ok || string.IsNullOrWhiteSpace(r.Output)) return (-1, -1);
            try
            {
                using var doc = JsonDocument.Parse(r.Output);
                long packets = -1, bytes = -1;
                var stack = new Stack<JsonElement>();
                stack.Push(doc.RootElement);
                while (stack.Count > 0)
                {
                    var el = stack.Pop();
                    if (el.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var p in el.EnumerateObject())
                        {
                            if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt64(out var n))
                            {
                                var name = p.Name.ToLowerInvariant();
                                if (name.Contains("drop")) continue;
                                if (name.Contains("packet")) packets = Math.Max(packets, n);
                                else if (name.Contains("byte")) bytes = Math.Max(bytes, n);
                            }
                            else { stack.Push(p.Value); }
                        }
                    }
                    else if (el.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in el.EnumerateArray()) stack.Push(item);
                    }
                }
                return (packets, bytes);
            }
            catch { return (-1, -1); }
        }
    }
}
