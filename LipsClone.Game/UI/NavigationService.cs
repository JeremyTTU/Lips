namespace LipsClone.Game.UI;

public sealed class NavigationService
{
    public event EventHandler<AppScreen>? ScreenChanged;

    public AppScreen CurrentScreen { get; private set; } = AppScreen.Start;

    public void Navigate(AppScreen screen)
    {
        if (CurrentScreen == screen)
        {
            return;
        }

        CurrentScreen = screen;
        ScreenChanged?.Invoke(this, screen);
    }
}
