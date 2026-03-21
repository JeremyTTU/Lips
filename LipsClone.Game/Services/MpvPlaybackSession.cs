using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace LipsClone.Game.Services;

public sealed class MpvPlaybackSession : IDisposable
{
    private Process? _process;
    private string? _socketPath;
    private Socket? _socket;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private CancellationTokenSource? _readLoopCts;
    private Task? _readLoopTask;

    public event EventHandler<string>? ErrorReported;

    public event EventHandler? PlaybackEnded;

    public TimeSpan CurrentPosition { get; private set; }

    public bool HasPlaybackEnded { get; private set; }

    public bool IsRunning => _process is { HasExited: false };

    public bool Start(MpvLaunchOptions options)
    {
        Stop();

        if (!MpvRuntimeState.IsAvailable || string.IsNullOrWhiteSpace(MpvRuntimeState.ExecutablePath))
        {
            return false;
        }

        _socketPath = Path.Combine(Path.GetTempPath(), $"lips-mpv-{Guid.NewGuid():N}.sock");
        CurrentPosition = TimeSpan.Zero;
        HasPlaybackEnded = false;

        var startInfo = new ProcessStartInfo
        {
            FileName = MpvRuntimeState.ExecutablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };

        startInfo.ArgumentList.Add("--no-config");
        startInfo.ArgumentList.Add("--idle=no");
        startInfo.ArgumentList.Add("--keep-open=no");
        startInfo.ArgumentList.Add("--force-window=" + (options.ShowVideoWindow ? "yes" : "no"));
        startInfo.ArgumentList.Add("--audio-display=no");
        startInfo.ArgumentList.Add("--input-ipc-server=" + _socketPath);
        startInfo.ArgumentList.Add("--title=LipsClone Gameplay");
        startInfo.ArgumentList.Add("--ontop=no");
        startInfo.ArgumentList.Add("--");

        if (!string.IsNullOrWhiteSpace(options.ExternalAudioPath))
        {
            startInfo.ArgumentList.Insert(startInfo.ArgumentList.Count - 1, "--audio-file=" + options.ExternalAudioPath);
        }

        if (options.StartPosition > TimeSpan.Zero)
        {
            startInfo.ArgumentList.Insert(
                startInfo.ArgumentList.Count - 1,
                "--start=" + options.StartPosition.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture));
        }

        startInfo.ArgumentList.Add(options.PrimaryMediaPath);

        DiagnosticConsole.Info($"Launching mpv with '{options.PrimaryMediaPath}'.");
        _process = Process.Start(startInfo);
        if (_process is null)
        {
            ReportError("mpv could not be started.");
            return false;
        }

        _ = Task.Run(() => DrainProcessOutputAsync(_process));

        if (!ConnectToSocket())
        {
            ReportError("mpv started but its IPC socket was not reachable.");
            return false;
        }

        _readLoopCts = new CancellationTokenSource();
        _readLoopTask = Task.Run(() => ReadLoopAsync(_readLoopCts.Token));
        SendCommand(new { command = new object[] { "observe_property", 1, "time-pos" } });
        return true;
    }

    public void Pause()
    {
        SendCommand(new { command = new object[] { "set_property", "pause", true } });
    }

    public void Stop()
    {
        try
        {
            SendCommand(new { command = new object[] { "quit" } });
        }
        catch
        {
            // Best effort.
        }

        _readLoopCts?.Cancel();

        try
        {
            if (_process is { HasExited: false })
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Best effort.
        }

        try
        {
            _readLoopTask?.Wait(TimeSpan.FromMilliseconds(250));
        }
        catch
        {
            // Ignore shutdown race conditions.
        }

        _reader?.Dispose();
        _writer?.Dispose();
        _socket?.Dispose();
        _readLoopCts?.Dispose();
        _process?.Dispose();

        _reader = null;
        _writer = null;
        _socket = null;
        _readLoopTask = null;
        _readLoopCts = null;
        _process = null;

        if (!string.IsNullOrWhiteSpace(_socketPath) && File.Exists(_socketPath))
        {
            try
            {
                File.Delete(_socketPath);
            }
            catch
            {
                // Best effort cleanup.
            }
        }

        _socketPath = null;
        CurrentPosition = TimeSpan.Zero;
        HasPlaybackEnded = false;
    }

    public void Dispose()
    {
        Stop();
    }

    private async Task DrainProcessOutputAsync(Process process)
    {
        try
        {
            while (!process.HasExited)
            {
                var stderrLine = await process.StandardError.ReadLineAsync();
                if (!string.IsNullOrWhiteSpace(stderrLine))
                {
                    DiagnosticConsole.Info($"mpv: {stderrLine}");
                }
                else if (process.HasExited)
                {
                    break;
                }
            }
        }
        catch
        {
            // Ignore output drain failures.
        }
    }

    private bool ConnectToSocket()
    {
        if (string.IsNullOrWhiteSpace(_socketPath))
        {
            return false;
        }

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);

        while (DateTime.UtcNow < deadline)
        {
            try
            {
                _socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                _socket.Connect(new UnixDomainSocketEndPoint(_socketPath));
                var stream = new NetworkStream(_socket, ownsSocket: false);
                _reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
                _writer = new StreamWriter(stream, Encoding.UTF8, leaveOpen: true)
                {
                    AutoFlush = true
                };
                return true;
            }
            catch
            {
                _socket?.Dispose();
                _socket = null;
                Thread.Sleep(100);
            }
        }

        return false;
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        if (_reader is null)
        {
            return;
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            string? line;

            try
            {
                line = await _reader.ReadLineAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception)
            {
                ReportError($"mpv IPC read failed: {exception.Message}");
                return;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;

                if (root.TryGetProperty("event", out var eventProperty))
                {
                    var eventName = eventProperty.GetString();
                    if (string.Equals(eventName, "property-change", StringComparison.Ordinal) &&
                        root.TryGetProperty("name", out var nameProperty) &&
                        string.Equals(nameProperty.GetString(), "time-pos", StringComparison.Ordinal) &&
                        root.TryGetProperty("data", out var dataProperty) &&
                        dataProperty.ValueKind == JsonValueKind.Number &&
                        dataProperty.TryGetDouble(out var seconds))
                    {
                        CurrentPosition = TimeSpan.FromSeconds(Math.Max(0, seconds));
                        continue;
                    }

                    if (string.Equals(eventName, "end-file", StringComparison.Ordinal))
                    {
                        HasPlaybackEnded = true;
                        PlaybackEnded?.Invoke(this, EventArgs.Empty);
                    }
                }

                if (root.TryGetProperty("error", out var errorProperty))
                {
                    var error = errorProperty.GetString();
                    if (!string.IsNullOrWhiteSpace(error) && !string.Equals(error, "success", StringComparison.Ordinal))
                    {
                        ReportError("mpv IPC error: " + error);
                    }
                }
            }
            catch (Exception exception)
            {
                ReportError($"mpv IPC message parsing failed: {exception.Message}");
            }
        }
    }

    private void SendCommand(object command)
    {
        if (_writer is null)
        {
            return;
        }

        var json = JsonSerializer.Serialize(command);
        _writer.WriteLine(json);
    }

    private void ReportError(string message)
    {
        DiagnosticConsole.Warn(message);
        ErrorReported?.Invoke(this, message);
    }
}

public sealed class MpvLaunchOptions
{
    public required string PrimaryMediaPath { get; init; }

    public string? ExternalAudioPath { get; init; }

    public bool ShowVideoWindow { get; init; }

    public TimeSpan StartPosition { get; init; }
}
