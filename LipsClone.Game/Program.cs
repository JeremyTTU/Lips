using LipsClone.Game.Services;

namespace LipsClone.Game;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) =>
        {
            var exception = eventArgs.ExceptionObject as Exception;
            DiagnosticConsole.Error("Unhandled AppDomain exception.", exception);
        };

        TaskScheduler.UnobservedTaskException += (_, eventArgs) =>
        {
            DiagnosticConsole.Error("Unobserved task exception.", eventArgs.Exception);
            eventArgs.SetObserved();
        };

        try
        {
            DiagnosticConsole.Info("Starting LipsClone.Game.");

            if (SdlFfmpegGameplayRunner.TryHandleStandaloneLaunch(args))
            {
                DiagnosticConsole.Info("Standalone SDL gameplay session finished.");
                return 0;
            }

            using var app = new SdlShellApp();
            app.Run();
            DiagnosticConsole.Info("Application shutdown complete.");
            return 0;
        }
        catch (Exception exception)
        {
            DiagnosticConsole.Error("Fatal exception during application startup.", exception);
            return 1;
        }
    }
}
