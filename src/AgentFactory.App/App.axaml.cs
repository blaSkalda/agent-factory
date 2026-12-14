using AgentFactory.App.Services;
using AgentFactory.Core.Security;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace AgentFactory.App;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        // A bug in a view must not take a running flow down with it (2026-11-21: a null item in the new DiffView killed
        // the app). An exception on the UI thread is written to <data>/crash.log, shown in the status bar, and the
        // app goes on; the flow's own record is unaffected.
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            LogCrash(e.Exception);
            e.Handled = true;
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: MainWindow window })
                window.ViewModel.StatusText = $"Chyba v zobrazení (aplikace běží dál, podrobnosti v crash.log): {e.Exception.Message}";
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => { if (e.ExceptionObject is Exception ex) LogCrash(ex); };
        // Fire-and-forget tasks (a model list, a probe, a remote restart) that fail are written down too, not lost
        // (agy code review M-30).
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogCrash(e.Exception);
            e.SetObserved();
        };

        Controls.CopyMenu.Register();
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new MainWindow();

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>crash.log is cut back to its newest half past this size: a view that fails on every frame must not fill the disk (M-30).</summary>
    private const long MaxCrashLogBytes = 2 * 1024 * 1024;

    private static void LogCrash(Exception ex)
    {
        try
        {
            Directory.CreateDirectory(AppSettings.Folder);
            var path = Path.Combine(AppSettings.Folder, "crash.log");
            if (File.Exists(path) && new FileInfo(path).Length > MaxCrashLogBytes)
            {
                var text = File.ReadAllText(path);
                File.WriteAllText(path, "--- (starší záznamy zkráceny)" + Environment.NewLine + text[(text.Length / 2)..]);
            }
            File.AppendAllText(path,
                $"--- {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} {MainWindow.AppVersion}\n{SecretRedactor.Redact(ex.ToString())}\n");
        }
        catch (Exception) { /* nothing more to do */ }
    }
}
