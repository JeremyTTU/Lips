namespace LipsClone.Game.Models;

public sealed class PerformanceState
{
    public int Score { get; private set; }

    public int CurrentStreak { get; private set; }

    public int BestStreak { get; private set; }

    public void ApplyJudgement(NoteJudgement judgement)
    {
        Score += judgement.AwardedPoints;

        if (judgement.Rating == NoteRating.Miss)
        {
            CurrentStreak = 0;
            return;
        }

        CurrentStreak++;
        BestStreak = Math.Max(BestStreak, CurrentStreak);
    }
}
