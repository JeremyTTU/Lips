using LipsClone.Game.Models;

namespace LipsClone.Game.UI;

public sealed class GameplaySceneState
{
    public static GameplaySceneState Empty { get; } = new(
        null,
        TimeSpan.Zero,
        TimeSpan.Zero,
        false,
        false,
        "PLAYER 1",
        "PLAYER 2",
        false,
        "0000000",
        "0000000");

    public GameplaySceneState(
        Song? song,
        TimeSpan songTime,
        TimeSpan prerollRemaining,
        bool isPreroll,
        bool isFinished,
        string playerOneName,
        string playerTwoName,
        bool showPlayerTwo,
        string playerOneScore,
        string playerTwoScore)
    {
        Song = song;
        SongTime = songTime;
        PrerollRemaining = prerollRemaining;
        IsPreroll = isPreroll;
        IsFinished = isFinished;
        PlayerOneName = playerOneName;
        PlayerTwoName = playerTwoName;
        ShowPlayerTwo = showPlayerTwo;
        PlayerOneScore = playerOneScore;
        PlayerTwoScore = playerTwoScore;
    }

    public Song? Song { get; }

    public TimeSpan SongTime { get; }

    public TimeSpan PrerollRemaining { get; }

    public bool IsPreroll { get; }

    public bool IsFinished { get; }

    public string PlayerOneName { get; }

    public string PlayerTwoName { get; }

    public bool ShowPlayerTwo { get; }

    public string PlayerOneScore { get; }

    public string PlayerTwoScore { get; }
}
