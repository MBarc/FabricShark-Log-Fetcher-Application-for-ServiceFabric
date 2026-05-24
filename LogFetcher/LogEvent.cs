using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace LogFetcher
{
    /// <summary>
    /// One captured ETW event, flattened into a serializable shape. Kept deliberately
    /// small (no references back into TraceEvent types) so a snapshot of the capture
    /// buffer can outlive the session that produced it and be exported safely.
    /// </summary>
    public sealed class LogEvent
    {
        // Monotonic per-capture sequence number. The live view polls "give me everything
        // after seq N", so this is what makes incremental refresh cheap and gap-free.
        public long Seq { get; set; }
        public DateTime TimeStampUtc { get; set; }
        public int ProcessId { get; set; }
        public string ProcessName { get; set; }
        public string ProviderName { get; set; }
        public string EventName { get; set; }
        public int Level { get; set; }
        public string LevelName { get; set; }
        public string Message { get; set; }

        // The cluster node this event was captured on. Set by the coordinator when it merges
        // a peer's events; null for events still inside their origin node's local session.
        public string Node { get; set; }

        // Payload field name -> value, already stringified. Null/empty when the event
        // carries no payload beyond its formatted message.
        public Dictionary<string, string> Payload { get; set; }

        private static readonly JsonSerializerOptions JsonOptions =
            new JsonSerializerOptions { WriteIndented = true };

        /// <summary>One human-readable log line, the default text export format.</summary>
        public string ToTextLine()
        {
            var sb = new StringBuilder();
            sb.Append(TimeStampUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
            sb.Append(" [").Append(LevelName).Append(']');
            if (!string.IsNullOrEmpty(Node)) sb.Append(" {").Append(Node).Append('}');
            sb.Append(' ').Append(ProviderName);
            if (!string.IsNullOrEmpty(EventName)) sb.Append('/').Append(EventName);
            sb.Append(" (pid ").Append(ProcessId);
            if (!string.IsNullOrEmpty(ProcessName)) sb.Append(' ').Append(ProcessName);
            sb.Append(") ");
            sb.Append(Message);
            return sb.ToString();
        }

        public static string ToJson(IEnumerable<LogEvent> events)
            => JsonSerializer.Serialize(events, JsonOptions);

        public static string ToCsv(IEnumerable<LogEvent> events)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Seq,TimeStampUtc,Node,Level,ProcessId,ProcessName,Provider,Event,Message");
            foreach (var e in events)
            {
                sb.Append(e.Seq).Append(',');
                sb.Append(Csv(e.TimeStampUtc.ToString("o", CultureInfo.InvariantCulture))).Append(',');
                sb.Append(Csv(e.Node)).Append(',');
                sb.Append(Csv(e.LevelName)).Append(',');
                sb.Append(e.ProcessId).Append(',');
                sb.Append(Csv(e.ProcessName)).Append(',');
                sb.Append(Csv(e.ProviderName)).Append(',');
                sb.Append(Csv(e.EventName)).Append(',');
                sb.Append(Csv(e.Message));
                sb.Append('\n');
            }
            return sb.ToString();
        }

        // Minimal RFC-4180 escaping: wrap in quotes and double any embedded quotes.
        private static string Csv(string value)
        {
            value ??= string.Empty;
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }
    }
}
