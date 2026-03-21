using System.Diagnostics;

namespace LipsClone.Game.Services;

public static class DiagnosticConsole
{
    public static void Info(string message)
    {
        Write("INFO", message);
    }

    public static void Warn(string message)
    {
        Write("WARN", message);
    }

    public static void Error(string message, Exception? exception = null)
    {
        Write("ERROR", exception is null ? message : $"{message}{Environment.NewLine}{exception}");
    }

    private static void Write(string level, string message)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] {message}";

        try
        {
            Console.WriteLine(line);
        }
        catch
        {
            // Keep logging failures from taking down the app.
        }

        Trace.WriteLine(line);
    }
}
