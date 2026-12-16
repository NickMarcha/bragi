using Avalonia;
using System;
using Velopack;

namespace Bragi.Client;

class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        // Must run before any other code (Avalonia included) - this is how
        // Velopack intercepts its own install/update/uninstall lifecycle
        // hooks, which arrive as CLI args on first launch after an update.
        VelopackApp.Build().Run();
        WorkingDirectory.LeaveInstallDir();

        // Another tray is running in this session: leave it be.
        using var instance = SingleInstance.TryAcquire(SingleInstance.Name, TimeSpan.FromSeconds(10));
        if (instance is null)
        {
            return;
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();
}
