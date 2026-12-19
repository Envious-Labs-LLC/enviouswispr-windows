using EnviousWispr.Core.History;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace EnviousWispr.App;

public static class Program
{
    private static App? _application;

    [STAThread]
    public static void Main(string[] args)
    {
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
}
