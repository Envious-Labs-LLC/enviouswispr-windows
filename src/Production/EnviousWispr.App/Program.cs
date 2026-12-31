using EnviousWispr.App.Localization;
using EnviousWispr.Core.History;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
#if ENVIOUSWISPR_UNPACKAGED
using EnviousWispr.Services.Distribution;
using Velopack;
#endif

namespace EnviousWispr.App;

public static class Program
{
    private static App? _application;

    [STAThread]
    public static void Main(string[] args)
    {
#if ENVIOUSWISPR_UNPACKAGED
        // FIRST, BEFORE ANYTHING ELSE. The installer starts the app with its own arguments while it installs
        // or removes it, and Velopack answers and exits here; a normal launch falls straight through.
        VelopackApp.Build()
            .SetArgs(args)
            .SetAutoApplyOnStartup(false)
            .OnBeforeUninstallFastCallback(_ => RemoveSignInStartup())
            .Run();
#endif

        // A copy started by "Relaunch to apply" waits here for the one it replaces.
        args = AppRelaunch.WaitForTheOldCopy(args);

        // Before anything draws or a type keeps a sentence: the language is fixed for the whole run.
        InterfaceLanguageStartup.Apply(
            Environment.GetEnvironmentVariable(InterfaceLanguageStartup.TestVariable),
            App.ResolveDataDirectory);

        var initialMediaPath = MediaFileHandoffPolicy.ExtractLaunchTarget(args);
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(unused =>
        {
            _ = unused;
            var context = new DispatcherQueueSynchronizationContext(
                DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _application = new App(initialMediaPath);
        });
    }

#if ENVIOUSWISPR_UNPACKAGED
    /// <summary>Turns off "start when I sign in" on uninstall, so Windows is not left starting a missing app.</summary>
    /// <remarks>Only this copy's own entry is removed, and the person's data is never touched.</remarks>
    private static void RemoveSignInStartup() =>
        _ = new WindowsStartupRegistration().SetEnabledAsync(enabled: false).GetAwaiter().GetResult();
#endif
}
