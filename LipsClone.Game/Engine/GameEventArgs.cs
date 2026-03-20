using LipsClone.Game.Models;

namespace LipsClone.Game.Engine;

public sealed class SongSelectedEventArgs : EventArgs
{
    public SongSelectedEventArgs(Song song)
    {
        Song = song;
    }

    public Song Song { get; }
}

public sealed class SessionStartedEventArgs : EventArgs
{
    public SessionStartedEventArgs(Player player, Song song)
    {
        Player = player;
        Song = song;
    }

    public Player Player { get; }

    public Song Song { get; }
}

public sealed class PhraseStartedEventArgs : EventArgs
{
    public PhraseStartedEventArgs(Song song, PitchWindow phrase)
    {
        Song = song;
        Phrase = phrase;
    }

    public Song Song { get; }

    public PitchWindow Phrase { get; }
}

public sealed class NoteJudgedEventArgs : EventArgs
{
    public NoteJudgedEventArgs(NoteJudgement judgement)
    {
        Judgement = judgement;
    }

    public NoteJudgement Judgement { get; }
}

public sealed class ScoreChangedEventArgs : EventArgs
{
    public ScoreChangedEventArgs(Player player, int score, int currentStreak, int bestStreak)
    {
        Player = player;
        Score = score;
        CurrentStreak = currentStreak;
        BestStreak = bestStreak;
    }

    public Player Player { get; }

    public int Score { get; }

    public int CurrentStreak { get; }

    public int BestStreak { get; }
}

public sealed class SessionEndedEventArgs : EventArgs
{
    public SessionEndedEventArgs(SessionResult result)
    {
        Result = result;
    }

    public SessionResult Result { get; }
}
