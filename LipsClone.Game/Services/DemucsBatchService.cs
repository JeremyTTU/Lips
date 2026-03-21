using System.Diagnostics;
using LipsClone.Game.Models;

namespace LipsClone.Game.Services;

public sealed class DemucsBatchService
{
    private static readonly string[] SupportedAudioExtensions = [".mp3", ".wav", ".flac", ".m4a", ".ogg", ".mp4"];
    private static readonly string[] DemucsStemCandidates = ["no_vocals.wav", "no_vocals.flac", "no_vocals.mp3"];
    private static readonly string[] DemucsPythonCandidates =
    [
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".demucs-venv", "bin", "python"),
        Path.Combine(Directory.GetCurrentDirectory(), ".demucs-venv", "bin", "python"),
        "python3"
    ];

    public int CountPendingSongs(IEnumerable<Song> songs) => BuildJobs(songs).Count(job => !HasSeparatedOutputs(job.SongFolder));

    public async Task RunMissingSongsAsync(
        IEnumerable<Song> songs,
        IProgress<DemucsBatchProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var jobs = BuildJobs(songs)
            .Where(job => !HasSeparatedOutputs(job.SongFolder))
            .ToArray();

        if (jobs.Length == 0)
        {
            progress?.Report(new DemucsBatchProgress(0, 0, 0, 0, "All songs", "Every song already has Demucs output.", false, true));
            return;
        }

        var processed = 0;
        var succeeded = 0;
        var failed = 0;

        for (var index = 0; index < jobs.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var job = jobs[index];
            progress?.Report(new DemucsBatchProgress(
                jobs.Length,
                processed,
                succeeded,
                failed,
                job.Song.Title,
                $"Starting Demucs for '{job.Song.Title}'.",
                true,
                false));

            try
            {
                await RunDemucsForSongAsync(job, line =>
                {
                    progress?.Report(new DemucsBatchProgress(
                        jobs.Length,
                        processed,
                        succeeded,
                        failed,
                        job.Song.Title,
                        line,
                        true,
                        false));
                }, cancellationToken);

                succeeded++;
                processed++;
                progress?.Report(new DemucsBatchProgress(
                    jobs.Length,
                    processed,
                    succeeded,
                    failed,
                    job.Song.Title,
                    $"Saved Demucs stems into '{Path.Combine(job.SongFolder, "demucs")}'.",
                    true,
                    false));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                failed++;
                processed++;
                DiagnosticConsole.Warn($"Demucs failed for '{job.Song.Title}': {exception.Message}");
                progress?.Report(new DemucsBatchProgress(
                    jobs.Length,
                    processed,
                    succeeded,
                    failed,
                    job.Song.Title,
                    $"Failed: {exception.Message}",
                    true,
                    false));
            }
        }

        progress?.Report(new DemucsBatchProgress(
            jobs.Length,
            processed,
            succeeded,
            failed,
            "Finished",
            failed == 0
                ? $"Demucs finished for {succeeded} song(s)."
                : $"Demucs finished with {failed} failure(s).",
            false,
            true));
    }

    public static string? FindSeparatedPlaybackTrack(Song song)
    {
        var songFolder = ResolveSongFolder(song);
        if (string.IsNullOrWhiteSpace(songFolder))
        {
            return null;
        }

        var demucsFolder = Path.Combine(songFolder, "demucs");
        if (!Directory.Exists(demucsFolder))
        {
            return null;
        }

        foreach (var candidate in DemucsStemCandidates)
        {
            var path = Path.Combine(demucsFolder, candidate);
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    private static IReadOnlyList<DemucsSongJob> BuildJobs(IEnumerable<Song> songs)
    {
        return songs
            .Select(song => CreateJob(song))
            .Where(job => job is not null)
            .Cast<DemucsSongJob>()
            .GroupBy(job => job.SongFolder, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
    }

    private static DemucsSongJob? CreateJob(Song song)
    {
        var audioPath = ResolveAudioPath(song);
        var songFolder = ResolveSongFolder(song);
        if (string.IsNullOrWhiteSpace(audioPath) || string.IsNullOrWhiteSpace(songFolder))
        {
            return null;
        }

        return new DemucsSongJob(song, audioPath, songFolder);
    }

    private static string? ResolveAudioPath(Song song)
    {
        if (!string.IsNullOrWhiteSpace(song.MediaAssets.AudioFilePath) && File.Exists(song.MediaAssets.AudioFilePath))
        {
            return song.MediaAssets.AudioFilePath;
        }

        if (!string.IsNullOrWhiteSpace(song.MediaAssets.BackgroundVideoPath) &&
            File.Exists(song.MediaAssets.BackgroundVideoPath) &&
            SupportedAudioExtensions.Contains(Path.GetExtension(song.MediaAssets.BackgroundVideoPath), StringComparer.OrdinalIgnoreCase))
        {
            return song.MediaAssets.BackgroundVideoPath;
        }

        return null;
    }

    private static string? ResolveSongFolder(Song song)
    {
        var path = song.MediaAssets.UltraStarFilePath
            ?? song.MediaAssets.AudioFilePath
            ?? song.MediaAssets.BackgroundVideoPath;

        return string.IsNullOrWhiteSpace(path) ? null : Path.GetDirectoryName(path);
    }

    private static bool HasSeparatedOutputs(string songFolder)
    {
        return DemucsStemCandidates.Any(candidate => File.Exists(Path.Combine(songFolder, "demucs", candidate)));
    }

    private static async Task RunDemucsForSongAsync(DemucsSongJob job, Action<string> reportLine, CancellationToken cancellationToken)
    {
        var tempRoot = Path.Combine(job.SongFolder, ".demucs-work");
        var finalRoot = Path.Combine(job.SongFolder, "demucs");
        Process? process = null;

        if (Directory.Exists(tempRoot))
        {
            Directory.Delete(tempRoot, recursive: true);
        }

        Directory.CreateDirectory(tempRoot);
        Directory.CreateDirectory(finalRoot);

        try
        {
            process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = ResolveDemucsPythonPath(),
                    Arguments = $"-m demucs.separate -n htdemucs --two-stems vocals -o \"{tempRoot}\" \"{job.AudioPath}\"",
                    WorkingDirectory = job.SongFolder,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                },
                EnableRaisingEvents = true
            };

            if (!process.Start())
            {
                throw new InvalidOperationException("Demucs could not be started.");
            }

            var stdoutTask = PumpReaderAsync(process.StandardOutput, reportLine, cancellationToken);
            var stderrTask = PumpReaderAsync(process.StandardError, reportLine, cancellationToken);

            await process.WaitForExitAsync(cancellationToken);
            await Task.WhenAll(stdoutTask, stderrTask);

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException($"Demucs exited with code {process.ExitCode}.");
            }

            MoveSeparatedOutputs(tempRoot, finalRoot);
        }
        catch (OperationCanceledException)
        {
            if (process is { HasExited: false })
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Best effort cancellation cleanup.
                }
            }

            throw;
        }
        catch
        {
            if (process is { HasExited: false })
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Best effort failure cleanup.
                }
            }

            if (Directory.Exists(tempRoot))
            {
                try
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
                catch
                {
                    // Best effort cleanup.
                }
            }

            throw;
        }
        finally
        {
            process?.Dispose();
        }

        if (Directory.Exists(tempRoot))
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static async Task PumpReaderAsync(StreamReader reader, Action<string> reportLine, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null)
            {
                break;
            }

            if (!string.IsNullOrWhiteSpace(line))
            {
                reportLine(line.Trim());
            }
        }
    }

    private static string ResolveDemucsPythonPath()
    {
        foreach (var candidate in DemucsPythonCandidates)
        {
            if (candidate == "python3")
            {
                return candidate;
            }

            var fullPath = Path.GetFullPath(candidate);
            if (File.Exists(fullPath))
            {
                return fullPath;
            }
        }

        return "python3";
    }

    private static void MoveSeparatedOutputs(string tempRoot, string finalRoot)
    {
        var files = Directory
            .EnumerateFiles(tempRoot, "*.*", SearchOption.AllDirectories)
            .Where(path => SupportedAudioExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
            .ToArray();

        if (files.Length == 0)
        {
            throw new InvalidOperationException("Demucs did not produce any stem files.");
        }

        foreach (var sourcePath in files)
        {
            var targetPath = Path.Combine(finalRoot, Path.GetFileName(sourcePath));
            File.Copy(sourcePath, targetPath, overwrite: true);
        }
    }

    private sealed record DemucsSongJob(Song Song, string AudioPath, string SongFolder);
}
