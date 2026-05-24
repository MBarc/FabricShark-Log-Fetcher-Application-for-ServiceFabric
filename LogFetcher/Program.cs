using System;
using System.Diagnostics;
using System.Fabric;
using System.Threading;
using Microsoft.ServiceFabric.Services.Runtime;

namespace LogFetcher
{
    internal static class Program
    {
        private static void Main()
        {
            try
            {
                ServiceRuntime.RegisterServiceAsync(
                    "LogFetcherType",
                    context => new LogFetcherService(context))
                    .GetAwaiter().GetResult();

                ServiceEventSource.Current.ServiceTypeRegistered(
                    Process.GetCurrentProcess().Id, typeof(LogFetcherService).Name);

                Thread.Sleep(Timeout.Infinite);
            }
            catch (FabricException ex) when (ex.ErrorCode == FabricErrorCode.ServiceTypeAlreadyRegistered)
            {
                // Restart race: the type is still registered from the previous host. Give SF a
                // moment to finish tearing the old one down, then keep this host alive.
                ServiceEventSource.Current.Message($"Service type already registered (restart). PID {Environment.ProcessId}");
                Thread.Sleep(2000);
                Thread.Sleep(Timeout.Infinite);
            }
            catch (Exception e)
            {
                ServiceEventSource.Current.ServiceHostInitializationFailed(e.ToString());
                throw;
            }
        }
    }
}
