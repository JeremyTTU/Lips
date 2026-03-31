using System.Diagnostics;
using LipsClone.Game.Models;

namespace LipsClone.Game.Services;

public sealed class DemucsBatchService
{
    private static readonly string[] SupportedAudioExtensions = [".mp3", ".wav", ".flac", ".m4a", ".ogg", ".mp4"];
    private static readonly string[] StemOutputExtensionsByPreference = [".mp3", ".flac", ".wav"];
    private static readonly string[] PlaybackStemCandidates = ["no_vocals.mp3", "no_vocals.flac", "no_vocals.wav", "minus_vocals.mp3", "minus_vocals.flac", "minus_vocals.wav"];
    private static readonly string[] VocalStemCandidates = ["vocals.mp3", "vocals.flac", "vocals.wav"];
    private static readonly string[] RequiredStemBaseNames = ["vocals", "no_vocals"];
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

        var runtime = await ResolveDemucsRuntimeAsync(cancellationToken);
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
                await RunDemucsForSongAsync(job, runtime, line =>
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
        return FindSeparatedStemSet(song)?.AccompanimentPath;
    }

    public static string? FindSeparatedVocalsTrack(Song song)
    {
        return FindSeparatedStemSet(song)?.VocalsPath;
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
        var demucsFolder = Path.Combine(songFolder, "demucs");
        return RequiredStemBaseNames.All(stemName => TryFindStemPath(demucsFolder, stemName) is not null);
    }

    private static SeparatedStemSet? FindSeparatedStemSet(Song song)
    {
        var songFolder = ResolveSongFolder(song);
        if (string.IsNullOrWhiteSpace(songFolder))
        {
            return null;
        }

        SeparatedStemSet? accompanimentOnlySet = null;
        foreach (var root in GetStemSearchRoots(songFolder))
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            foreach (var directory in EnumerateStemDirectories(root))
            {
                var accompanimentPath = TryFindStemPath(directory, PlaybackStemCandidates);
                if (accompanimentPath is null)
                {
                    continue;
                }

                var vocalsPath = TryFindStemPath(directory, VocalStemCandidates);
                if (vocalsPath is not null)
                {
                    return new SeparatedStemSet(accompanimentPath, vocalsPath);
                }

                accompanimentOnlySet ??= new SeparatedStemSet(accompanimentPath, null);
            }
        }

        return accompanimentOnlySet;
    }

    private static IEnumerable<string> GetStemSearchRoots(string songFolder)
    {
        yield return Path.Combine(songFolder, "demucs");
        yield return Path.Combine(songFolder, "separated");
    }

    private static IEnumerable<string> EnumerateStemDirectories(string root)
    {
        yield return root;

        foreach (var directory in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                     .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            yield return directory;
        }
    }

    private static async Task RunDemucsForSongAsync(
        DemucsSongJob job,
        DemucsRuntime runtime,
        Action<string> reportLine,
        CancellationToken cancellationToken)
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
            reportLine($"Using Demucs default model on '{runtime.Device}'.");

            process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = runtime.PythonPath,
                    WorkingDirectory = job.SongFolder,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                },
                EnableRaisingEvents = true
            };

            process.StartInfo.ArgumentList.Add("-m");
            process.StartInfo.ArgumentList.Add("demucs.separate");
            process.StartInfo.ArgumentList.Add("--two-stems");
            process.StartInfo.ArgumentList.Add("vocals");
            process.StartInfo.ArgumentList.Add("--mp3");
            process.StartInfo.ArgumentList.Add("--mp3-bitrate");
            process.StartInfo.ArgumentList.Add("320");
            process.StartInfo.ArgumentList.Add("--mp3-preset");
            process.StartInfo.ArgumentList.Add("2");
            process.StartInfo.ArgumentList.Add("--device");
            process.StartInfo.ArgumentList.Add(runtime.Device);
            process.StartInfo.ArgumentList.Add("--out");
            process.StartInfo.ArgumentList.Add(tempRoot);
            process.StartInfo.ArgumentList.Add(job.AudioPath);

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

    private static async Task<DemucsRuntime> ResolveDemucsRuntimeAsync(CancellationToken cancellationToken)
    {
        var pythonPath = ResolveDemucsPythonPath();
        var device = await DetectDemucsDeviceAsync(pythonPath, cancellationToken);
        return new DemucsRuntime(pythonPath, device);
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

    private static async Task<string> DetectDemucsDeviceAsync(string pythonPath, CancellationToken cancellationToken)
    {
        const string detectionScript =
            "device = \"cpu\"\n" +
            "try:\n" +
            "    import torch\n" +
            "    if torch.cuda.is_available():\n" +
            "        device = \"cuda\"\n" +
            "    elif getattr(torch.backends, \"mps\", None) and torch.backends.mps.is_available():\n" +
            "        device = \"mps\"\n" +
            "except Exception:\n" +
            "    pass\n" +
            "print(device)\n";

        Process? process = null;

        try
        {
            process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = pythonPath,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                }
            };

            process.StartInfo.ArgumentList.Add("-c");
            process.StartInfo.ArgumentList.Add(detectionScript);

            if (!process.Start())
            {
                return "cpu";
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            await process.WaitForExitAsync(cancellationToken);

            var stdout = (await stdoutTask).Trim();
            _ = await stderrTask;

            return stdout is "cuda" or "mps" or "cpu" ? stdout : "cpu";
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
                    // Best effort cleanup after detection failure.
                }
            }

            return "cpu";
        }
        finally
        {
            process?.Dispose();
        }
    }

    private static void MoveSeparatedOutputs(string tempRoot, string finalRoot)
    {
        var stemFiles = Directory
            .EnumerateFiles(tempRoot, "*.*", SearchOption.AllDirectories)
            .Where(path => StemOutputExtensionsByPreference.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
            .Select(path => new
            {
                Path = path,
                StemName = Path.GetFileNameWithoutExtension(path),
                Extension = Path.GetExtension(path)
            })
            .Where(file => RequiredStemBaseNames.Contains(file.StemName, StringComparer.OrdinalIgnoreCase))
            .GroupBy(file => file.StemName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group
                    .OrderBy(file => Array.FindIndex(
                        StemOutputExtensionsByPreference,
                        extension => string.Equals(extension, file.Extension, StringComparison.OrdinalIgnoreCase)))
                    .First()
                    .Path,
                StringComparer.OrdinalIgnoreCase);

        if (stemFiles.Count == 0)
        {
            throw new InvalidOperationException("Demucs did not produce any stem files.");
        }

        foreach (var stemName in RequiredStemBaseNames)
        {
            if (!stemFiles.TryGetValue(stemName, out var sourcePath))
            {
                throw new InvalidOperationException($"Demucs did not produce the expected '{stemName}' stem.");
            }
        }

        ClearExistingStemOutputs(finalRoot);

        foreach (var sourcePath in stemFiles.Values)
        {
            var targetPath = Path.Combine(finalRoot, Path.GetFileName(sourcePath));
            File.Copy(sourcePath, targetPath, overwrite: true);
        }
    }

    private static void ClearExistingStemOutputs(string finalRoot)
    {
        foreach (var stemName in RequiredStemBaseNames)
        {
            foreach (var extension in StemOutputExtensionsByPreference)
            {
                var path = Path.Combine(finalRoot, $"{stemName}{extension}");
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
        }
    }

    private static string? TryFindStemPath(string demucsFolder, string stemName)
    {
        if (!Directory.Exists(demucsFolder))
        {
            return null;
        }

        foreach (var extension in StemOutputExtensionsByPreference)
        {
            var path = Path.Combine(demucsFolder, $"{stemName}{extension}");
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    private static string? TryFindStemPath(string directory, IReadOnlyList<string> candidates)
    {
        if (!Directory.Exists(directory))
        {
            return null;
        }

        foreach (var candidate in candidates)
        {
            var path = Path.Combine(directory, candidate);
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    private sealed record DemucsSongJob(Song Song, string AudioPath, string SongFolder);
    private sealed record DemucsRuntime(string PythonPath, string Device);
    private sealed record SeparatedStemSet(string AccompanimentPath, string? VocalsPath);
}
