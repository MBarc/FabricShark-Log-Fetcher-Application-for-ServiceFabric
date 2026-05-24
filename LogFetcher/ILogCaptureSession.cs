using System;
using System.Collections.Generic;
using Microsoft.Diagnostics.Tracing;

namespace LogFetcher
{
    /// <summary>
    /// A capture that produces <see cref="LogEvent"/>s into a bounded buffer the live view polls.
    /// Implemented by the real-time ETW capture (EtwCaptureSession) and the Windows Event Log
    /// capture (EventLogCaptureSession), so both share the same group lifecycle, multi-node
    /// fan-out, live table, display filters and export.
    /// </summary>
    public interface ILogCaptureSession : IDisposable
    {
        Guid Id { get; }
        Guid GroupId { get; }
        Uri ApplicationName { get; }
        CaptureState State { get; }
        long TotalCaptured { get; }
        long TotalDropped { get; }
        IReadOnlyDictionary<int, string> TargetPids { get; } // ETW: target processes; EventLog: empty
        IReadOnlySet<TraceEventLevel> Levels { get; }        // exact set of severities to capture
        int EnabledProviderCount { get; }                    // ETW: providers; EventLog: channels watched

        List<LogEvent> Snapshot(long afterSeq = 0);
        void Start();
        void Stop();
    }
}
