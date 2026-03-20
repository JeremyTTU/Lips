using LipsClone.Game.Models;

namespace LipsClone.Game.Services;

public sealed class ScoringService
{
    public NoteJudgement Judge(PitchWindow pitchWindow, SingingSample sample, int currentStreak)
    {
        if (!sample.IsVocalizing || sample.Confidence < 0.45)
        {
            return new NoteJudgement(pitchWindow, sample, NoteRating.Miss, 0, int.MaxValue);
        }

        var pitchDelta = Math.Abs(pitchWindow.TargetMidiNote - sample.DetectedMidiNote);
        var rating = GetRating(pitchDelta);
        var points = GetPoints(rating, currentStreak);

        return new NoteJudgement(pitchWindow, sample, rating, points, pitchDelta);
    }

    private static NoteRating GetRating(int pitchDelta)
    {
        if (pitchDelta == 0)
        {
            return NoteRating.Perfect;
        }

        if (pitchDelta <= 1)
        {
            return NoteRating.Good;
        }

        if (pitchDelta <= 2)
        {
            return NoteRating.Ok;
        }

        return NoteRating.Miss;
    }

    private static int GetPoints(NoteRating rating, int currentStreak)
    {
        var streakBonus = Math.Min(currentStreak * 10, 100);

        return rating switch
        {
            NoteRating.Perfect => 150 + streakBonus,
            NoteRating.Good => 100 + streakBonus,
            NoteRating.Ok => 60 + (streakBonus / 2),
            _ => 0
        };
    }
}
