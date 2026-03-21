using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using LipsClone.Game.Services;
using LipsClone.Game.UI;
using LipsClone.Game.ViewModels;

namespace LipsClone.Game;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var assetRoot = Path.Combine(AppContext.BaseDirectory, "Assets", "Songs");
            var songLibrary = new SongLibrary(SongCatalog.CreateStarterSongs(assetRoot));

            var navigationService = new NavigationService();
            var settingsService = new SettingsService();
            var notificationService = new NotificationService();
            var jukeboxService = new JukeboxService(songLibrary, notificationService);

            var viewModel = new MainWindowViewModel(navigationService, settingsService, jukeboxService, notificationService);
            var mainWindow = new MainWindow
            {
                DataContext = viewModel
            };

            viewModel.CloseRequested += static (_, _) =>
            {
                if (Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime)
                {
                    lifetime.Shutdown();
                }
            };

            desktop.MainWindow = mainWindow;
        }

        base.OnFrameworkInitializationCompleted();
    }
}
