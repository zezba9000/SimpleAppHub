using Avalonia;
using System;

namespace SimpleAppHub;

class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
#if BUILT_IN_UPDATES
        // The helper replaces and relaunches the hub; it must not start another UI.
        if (SimpleUpdate.AppUpdater.RunHelper(args)) return;
#endif
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
