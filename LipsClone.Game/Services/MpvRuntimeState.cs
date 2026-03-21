namespace LipsClone.Game.Services;

public static class MpvRuntimeState
{
    private static bool _initialized;

    public static bool IsAvailable { get; private set; }

    public static string? ExecutablePath { get; private set; }

    public static void Initialize()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        ExecutablePath = ResolveExecutablePath();
        IsAvailable = !string.IsNullOrWhiteSpace(ExecutablePath);

        if (IsAvailable)
        {
            DiagnosticConsole.Info($"mpv runtime detected at '{ExecutablePath}'.");
        }
        else
        {
            DiagnosticConsole.Warn("mpv runtime was not detected. Gameplay will run without background media until mpv is installed.");
        }
    }

    private static string? ResolveExecutablePath()
    {
        var candidates = new List<string>();

        var pathValue = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathValue))
        {
            foreach (var directory in pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                candidates.Add(Path.Combine(directory, "mpv"));
            }
        }

        candidates.Add("/opt/homebrew/bin/mpv");
        candidates.Add("/usr/local/bin/mpv");
        candidates.Add("/Applications/mpv.app/Contents/MacOS/mpv");

        foreach (var candidate in candidates.Distinct(StringComparer.Ordinal))
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}
