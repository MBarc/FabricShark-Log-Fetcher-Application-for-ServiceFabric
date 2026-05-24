using System;
using System.Diagnostics.Tracing;
using System.Threading.Tasks;

namespace LogFetcher
{
    /// <summary>
    /// FabricShark's own ETW EventSource. Carries operational logging plus an audit trail of
    /// who started/stopped captures and who was denied access - important for a tool that
    /// reads other applications' logs while running as LocalSystem.
    ///
    /// Note: the capture engine excludes our own PID, so these events are never swept into
    /// a capture of some other application.
    /// </summary>
    [EventSource(Name = "FabricShark-LogFetcher")]
    internal sealed class ServiceEventSource : EventSource
    {
        public static readonly ServiceEventSource Current = new ServiceEventSource();

        static ServiceEventSource()
        {
            // Workaround so ETW activities are tracked before the Task infrastructure spins up.
            Task.Run(() => { });
        }

        private ServiceEventSource() : base() { }

        public static class Keywords
        {
            public const EventKeywords Requests = (EventKeywords)0x1L;
            public const EventKeywords ServiceInitialization = (EventKeywords)0x2L;
            public const EventKeywords Errors = (EventKeywords)0x4L;
            public const EventKeywords Audit = (EventKeywords)0x8L;
        }

        [NonEvent]
        public void Message(string message, params object[] args)
        {
            if (IsEnabled())
            {
                Message(args is { Length: > 0 } ? string.Format(message, args) : message);
            }
        }

        [Event(1, Level = EventLevel.Informational, Message = "{0}")]
        public void Message(string message)
        {
            if (IsEnabled()) WriteEvent(1, message);
        }

        [Event(3, Level = EventLevel.Informational, Message = "Service host process {0} registered service type {1}", Keywords = Keywords.ServiceInitialization)]
        public void ServiceTypeRegistered(int hostProcessId, string serviceType)
            => WriteEvent(3, hostProcessId, serviceType);

        [Event(4, Level = EventLevel.Error, Message = "Service host initialization failed", Keywords = Keywords.ServiceInitialization)]
        public void ServiceHostInitializationFailed(string exception)
            => WriteEvent(4, exception);

        [Event(7, Level = EventLevel.Error, Message = "Service request failed: {0}", Keywords = Keywords.Requests)]
        public void ServiceRequestFailed(string path, string exception)
            => WriteEvent(7, path, exception);

        [Event(8, Level = EventLevel.Error, Message = "HTTP Listener error: {0}", Keywords = Keywords.Errors)]
        public void HttpListenerError(string error)
            => WriteEvent(8, error);

        [Event(9, Level = EventLevel.Informational, Message = "HTTP Listener started on: {0}", Keywords = Keywords.ServiceInitialization)]
        public void HttpListenerStarted(string address)
            => WriteEvent(9, address);

        [Event(10, Level = EventLevel.Warning, Message = "FabricClient creation failed: {0}", Keywords = Keywords.Errors)]
        public void FabricClientCreationFailed(string error)
            => WriteEvent(10, error);

        // ---- audit ----

        [Event(20, Level = EventLevel.Informational, Message = "Capture {0} started for {1} ({2} pids) by {3}", Keywords = Keywords.Audit)]
        public void CaptureStarted(string captureId, string application, int pidCount, string subject)
            => WriteEvent(20, captureId, application, pidCount, subject);

        [Event(21, Level = EventLevel.Informational, Message = "Capture {0} stopped", Keywords = Keywords.Audit)]
        public void CaptureStopped(string captureId)
            => WriteEvent(21, captureId);

        [Event(22, Level = EventLevel.Warning, Message = "Access denied from {0} to {1}: {2}", Keywords = Keywords.Audit)]
        public void AccessDenied(string remote, string path, string reason)
            => WriteEvent(22, remote, path, reason);
    }
}
