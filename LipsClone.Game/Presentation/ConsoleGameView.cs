using LipsClone.Game.Engine;
using LipsClone.Game.Models;

namespace LipsClone.Game.Presentation;

public sealed class ConsoleGameView
{
    public ConsoleGameView(KaraokeGame game)
    {
        game.SongSelected += OnSongSelected;
        game.SessionStarted += OnSessionStarted;
        game.PhraseStarted += OnPhraseStarted;
        game.NoteJudged += OnNoteJudged;
        game.ScoreChanged += OnScoreChanged;
        game.SessionEnded += OnSessionEnded;
    }

    private static void OnSongSelected(object? sender, SongSelectedEventArgs eventArgs)
    {
        Console.WriteLine($"Loaded song: {eventArgs.Song.Title} by {eventArgs.Song.Artist}");

        if (!string.IsNullOrWhiteSpace(eventArgs.Song.MediaAssets.BackgroundVideoPath))
        {
            Console.WriteLine($"Background MP4: {eventArgs.Song.MediaAssets.BackgroundVideoPath}");
        }

        if (!string.IsNullOrWhiteSpace(eventArgs.Song.MediaAssets.AudioFilePath))
        {
            Console.WriteLine($"Audio track:    {eventArgs.Song.MediaAssets.AudioFilePath}");
        }

        if (!string.IsNullOrWhiteSpace(eventArgs.Song.MediaAssets.UltraStarFilePath))
        {
            Console.WriteLine($"UltraStar file: {eventArgs.Song.MediaAssets.UltraStarFilePath}");
        }
    }

    private static void OnSessionStarted(object? sender, SessionStartedEventArgs eventArgs)
    {
        Console.WriteLine($"Player: {eventArgs.Player.Name}");
        Console.WriteLine($"Song length: {eventArgs.Song.Duration.TotalSeconds:0}s");
        Console.WriteLine();
    }

    private static void OnPhraseStarted(object? sender, PhraseStartedEventArgs eventArgs)
    {
        Console.WriteLine(
            $"[{eventArgs.Phrase.StartTime:mm\\:ss}] Lyric: {eventArgs.Phrase.Lyric,-10} Target Note: {eventArgs.Phrase.TargetPitch}");
    }

    private static void OnNoteJudged(object? sender, NoteJudgedEventArgs eventArgs)
    {
        var judgement = eventArgs.Judgement;
        var pitchText = judgement.PitchDelta == int.MaxValue ? "No voice" : $"{judgement.PitchDelta} semitone(s) off";

        Console.WriteLine(
            $"  -> {judgement.Rating,-7} | Detected: {judgement.Sample.DetectedPitch,-3} | {pitchText,-18} | +{judgement.AwardedPoints}");
    }

    private static void OnScoreChanged(object? sender, ScoreChangedEventArgs eventArgs)
    {
        Console.WriteLine(
            $"     Score: {eventArgs.Score,-4} Current Streak: {eventArgs.CurrentStreak,-2} Best: {eventArgs.BestStreak}");
        Console.WriteLine();
    }

    private static void OnSessionEnded(object? sender, SessionEndedEventArgs eventArgs)
    {
        var result = eventArgs.Result;
        var perfectCount = result.Judgements.Count(static judgement => judgement.Rating == NoteRating.Perfect);
        var hitCount = result.Judgements.Count(static judgement => judgement.Rating != NoteRating.Miss);

        Console.WriteLine("Performance complete");
        Console.WriteLine($"Final Score: {result.FinalScore}");
        Console.WriteLine($"Best Streak: {result.BestStreak}");
        Console.WriteLine($"Notes Hit:   {hitCount}/{result.Judgements.Count}");
        Console.WriteLine($"Perfects:    {perfectCount}");
    }
}
