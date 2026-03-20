namespace LipsClone.Game.Models;

public sealed class SessionResult
{
    public SessionResult(Player player, Song song, int finalScore, int bestStreak, IReadOnlyList<NoteJudgement> judgements)
    {
        Player = player;
        Song = song;
        FinalScore = finalScore;
        BestStreak = bestStreak;
        Judgements = judgements;
    }

    public Player Player { get; }

    public Song Song { get; }

    public int FinalScore { get; }

    public int BestStreak { get; }

    public IReadOnlyList<NoteJudgement> Judgements { get; }
}
