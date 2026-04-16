using System.Globalization;
using LipsClone.Game.Models;

namespace LipsClone.Game.Services;

internal static class GameplayTimingHarness
{
    private const double DefaultHarnessStepMilliseconds = 1000d / 120d;
    private const double LanePixelsPerSecond = 198.4d;
    private const int HitLineX = 410;

    public static void Run(GameplayTimingHarnessOptions options)
    {
        var song = options.Song;
        var step = options.Step > TimeSpan.Zero ? options.Step : TimeSpan.FromMilliseconds(DefaultHarnessStepMilliseconds);
        var duration = options.Duration > TimeSpan.Zero ? Min(options.Duration, song.Duration + TimeSpan.FromSeconds(2)) : song.Duration + TimeSpan.FromSeconds(2);
        var chartOffset = options.ChartOffset;

        DiagnosticConsole.Info("Gameplay sync harness starting.");
        DiagnosticConsole.Info($"Song: {song.Title} - {song.Artist}");
        DiagnosticConsole.Info($"BPM={song.Bpm:0.###}, Gap={song.Gap.TotalMilliseconds:0.###}ms, VideoGap={song.VideoGap.TotalMilliseconds:0.###}ms, ChartDelay={chartOffset.TotalMilliseconds:0.###}ms");
        DiagnosticConsole.Info($"Notes={song.PitchWindows.Count}, ChartDuration={song.Duration.TotalSeconds:0.###}s, HarnessDuration={duration.TotalSeconds:0.###}s, Step={step.TotalMilliseconds:0.###}ms");

        var issues = ValidateChart(song);
        if (issues.Count == 0)
        {
            DiagnosticConsole.Info("Chart validation: OK");
        }
        else
        {
            foreach (var issue in issues)
            {
                DiagnosticConsole.Warn(issue);
            }
        }

        ReportNoteSyncSamples(song, chartOffset);
        ReportTimelineSamples(song, chartOffset, duration, step);
        DiagnosticConsole.Info("Gameplay sync harness finished.");
    }

    private static IReadOnlyList<string> ValidateChart(Song song)
    {
        var issues = new List<string>();
        PitchWindow? previous = null;
        foreach (var note in song.PitchWindows)
        {
            if (note.Duration <= TimeSpan.Zero)
            {
                issues.Add($"Note '{NormalizeLyric(note.Lyric)}' at {note.StartTime.TotalSeconds:0.###}s has non-positive duration.");
            }

            if (note.StartTime < TimeSpan.Zero)
            {
                issues.Add($"Note '{NormalizeLyric(note.Lyric)}' starts before chart zero at {note.StartTime.TotalSeconds:0.###}s.");
            }

            if (previous is not null && note.StartTime < previous.StartTime)
            {
                issues.Add($"Chart ordering regressed at '{NormalizeLyric(note.Lyric)}': {note.StartTime.TotalSeconds:0.###}s after {previous.StartTime.TotalSeconds:0.###}s.");
            }

            previous = note;
        }

        foreach (var group in song.PitchWindows.GroupBy(note => song.IsDuet ? note.Part : VocalPart.Shared))
        {
            var ordered = group.OrderBy(note => note.StartTime).ToArray();
            for (var index = 1; index < ordered.Length; index++)
            {
                var previousEnd = ordered[index - 1].StartTime + ordered[index - 1].Duration;
                if (ordered[index].StartTime < previousEnd)
                {
                    issues.Add($"Overlapping {group.Key} notes: '{NormalizeLyric(ordered[index - 1].Lyric)}' ends at {previousEnd.TotalSeconds:0.###}s, '{NormalizeLyric(ordered[index].Lyric)}' starts at {ordered[index].StartTime.TotalSeconds:0.###}s.");
                }
            }
        }

        return issues;
    }

    private static void ReportNoteSyncSamples(Song song, TimeSpan chartOffset)
    {
        var samples = song.PitchWindows
            .Where(note => !string.IsNullOrWhiteSpace(NormalizeLyric(note.Lyric)))
            .Take(12)
            .ToArray();

        if (samples.Length == 0)
        {
            DiagnosticConsole.Warn("No lyric note samples were available for sync reporting.");
            return;
        }

        DiagnosticConsole.Info("First note hit-line samples:");
        foreach (var note in samples)
        {
            var mediaStart = note.StartTime + chartOffset;
            var videoStart = mediaStart - song.VideoGap;
            var xAtStart = ResolveTimelineX(note.StartTime, note.StartTime);
            var text = string.Format(
                CultureInfo.InvariantCulture,
                "  {0,-16} chart={1,7:0.000}s media={2,7:0.000}s video={3,7:0.000}s xAtHit={4}",
                NormalizeLyric(note.Lyric),
                note.StartTime.TotalSeconds,
                mediaStart.TotalSeconds,
                videoStart.TotalSeconds,
                xAtStart);
            DiagnosticConsole.Info(text);
        }
    }

    private static void ReportTimelineSamples(Song song, TimeSpan chartOffset, TimeSpan duration, TimeSpan step)
    {
        var frameCount = 0;
        var activeFrames = 0;
        var maxChartStepErrorMilliseconds = 0d;
        var previousChartTime = TimeSpan.Zero - chartOffset;

        for (var mediaTime = TimeSpan.Zero; mediaTime <= duration; mediaTime += step)
        {
            var chartTime = mediaTime - chartOffset;
            if (frameCount > 0)
            {
                var chartStep = chartTime - previousChartTime;
                maxChartStepErrorMilliseconds = Math.Max(
                    maxChartStepErrorMilliseconds,
                    Math.Abs(chartStep.TotalMilliseconds - step.TotalMilliseconds));
            }

            if (song.PitchWindows.Any(note => chartTime >= note.StartTime && chartTime <= note.StartTime + note.Duration))
            {
                activeFrames++;
            }

            previousChartTime = chartTime;
            frameCount++;
        }

        DiagnosticConsole.Info($"Timeline samples: frames={frameCount}, activeNoteFrames={activeFrames}, maxChartStepError={maxChartStepErrorMilliseconds:0.000000}ms");
    }

    private static int ResolveTimelineX(TimeSpan timelineTime, TimeSpan currentTime)
    {
        return HitLineX + (int)Math.Round((timelineTime - currentTime).TotalSeconds * LanePixelsPerSecond);
    }

    private static TimeSpan Min(TimeSpan left, TimeSpan right) => left <= right ? left : right;

    private static string NormalizeLyric(string lyric)
    {
        return lyric.Replace("~", string.Empty).Trim();
    }
}

internal readonly record struct GameplayTimingHarnessOptions(
    Song Song,
    TimeSpan ChartOffset,
    TimeSpan Step,
    TimeSpan Duration);
