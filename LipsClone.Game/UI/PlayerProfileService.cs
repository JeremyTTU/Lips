namespace LipsClone.Game.UI;

public sealed class PlayerProfileService
{
    public event EventHandler? PlayersChanged;

    public int PlayerCount { get; private set; } = 1;

    public string PlayerOneName { get; private set; } = string.Empty;

    public string PlayerTwoName { get; private set; } = string.Empty;

    public void SetPlayerCount(int playerCount)
    {
        PlayerCount = Math.Clamp(playerCount, 1, 2);
        PlayersChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SaveNames(string playerOneName, string? playerTwoName)
    {
        PlayerOneName = playerOneName.Trim();
        PlayerTwoName = PlayerCount == 2 ? (playerTwoName ?? string.Empty).Trim() : string.Empty;
        PlayersChanged?.Invoke(this, EventArgs.Empty);
    }

    public string Summary => PlayerCount == 2
        ? $"{PlayerOneName} and {PlayerTwoName}"
        : PlayerOneName;
}
