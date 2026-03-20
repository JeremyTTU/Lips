namespace LipsClone.Game.Models;

public sealed class NoteJudgement
{
    public NoteJudgement(PitchWindow pitchWindow, SingingSample sample, NoteRating rating, int awardedPoints, int pitchDelta)
    {
        PitchWindow = pitchWindow;
        Sample = sample;
        Rating = rating;
        AwardedPoints = awardedPoints;
        PitchDelta = pitchDelta;
    }

    public PitchWindow PitchWindow { get; }

    public SingingSample Sample { get; }

    public NoteRating Rating { get; }

    public int AwardedPoints { get; }

    public int PitchDelta { get; }
}
