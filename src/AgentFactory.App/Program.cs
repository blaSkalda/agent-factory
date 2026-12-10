using Avalonia;

namespace AgentFactory.App;

internal static class Program
{
    // Nothing that touches Avalonia or a SynchronizationContext may run before AppMain.
    [STAThread]
    public static void Main(string[] args)
    {
        // A relaunch by the MSI after an update inherits a broken PATH (see PathRepair); fix it before any tool runs.
        AgentFactory.Core.Processes.PathRepair.ApplyToThisProcess();
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Also used by the visual designer.
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();
}
