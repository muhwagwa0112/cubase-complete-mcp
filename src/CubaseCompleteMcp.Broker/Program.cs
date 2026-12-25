using System.IO;
using CubaseCompleteMcp.Broker;
using CubaseCompleteMcp.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// Protocol 2 uses its own mutex and pipe name, so a running protocol-1 broker is neither reused nor terminated.
// A short bounded wait avoids losing startup if a previous broker is in the middle of idle shutdown teardown.
using var mutex = new Mutex(false, CubaseConstants.BrokerMutexName);
bool ownsMutex;
try
{
    ownsMutex = mutex.WaitOne(TimeSpan.FromMilliseconds(1500));
}
catch (AbandonedMutexException)
{
    ownsMutex = true;
}
if (!ownsMutex)
{
    return;
}

try
{
    var builder = Host.CreateApplicationBuilder(args);
    builder.Logging.ClearProviders();
    builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
    builder.Services.AddSingleton(CubasePaths.Discover());
    builder.Services.AddSingleton(BuildIdentityService.Current());
    builder.Services.AddSingleton<ConfirmationStore>();
    builder.Services.AddSingleton<CubaseProcessInspector>();
    builder.Services.AddSingleton<IHostProcessProbe>(provider => provider.GetRequiredService<CubaseProcessInspector>());
    builder.Services.AddSingleton<WinMmMidiTransport>();
    builder.Services.AddSingleton<LoopMidiRuntime>();
    builder.Services.AddSingleton<CubaseMidiSession>();
    builder.Services.AddSingleton<ICubaseDriver>(provider => provider.GetRequiredService<CubaseMidiSession>());
    builder.Services.AddSingleton<CubaseUiAutomation>();
    builder.Services.AddSingleton<IWorkflowUi>(provider => provider.GetRequiredService<CubaseUiAutomation>());
    builder.Services.AddSingleton<IPluginCatalogProvider, UnavailablePluginCatalogProvider>();
    builder.Services.AddSingleton(provider => new MidiCompositionService(
        provider.GetRequiredService<CubasePaths>().LocalStateRoot));
    builder.Services.AddSingleton(provider => new ExecutionJournal(
        Path.Combine(provider.GetRequiredService<CubasePaths>().LocalStateRoot, "journal"),
        provider.GetRequiredService<BuildIdentity>().GitSha));
    builder.Services.AddSingleton(_ => new TargetHandleStore());
    builder.Services.AddSingleton(_ => new MutationCoordinator());
    builder.Services.AddSingleton(provider => new CubaseController(
        provider.GetRequiredService<CubasePaths>(), provider.GetRequiredService<ConfirmationStore>(),
        provider.GetRequiredService<IHostProcessProbe>(), provider.GetRequiredService<ICubaseDriver>(),
        provider.GetRequiredService<IWorkflowUi>(), provider.GetRequiredService<MidiCompositionService>(),
        provider.GetRequiredService<BuildIdentity>(), provider.GetRequiredService<ExecutionJournal>(),
        provider.GetRequiredService<TargetHandleStore>(), provider.GetRequiredService<MutationCoordinator>(),
        provider.GetRequiredService<IPluginCatalogProvider>()));
    builder.Services.AddHostedService<BrokerPipeService>();

    // Run synchronously on the thread that acquired the Win32 named mutex so ReleaseMutex runs on the same OS thread.
    builder.Build().Run();
}
finally
{
    try { mutex.ReleaseMutex(); }
    catch (ApplicationException) { }
}
