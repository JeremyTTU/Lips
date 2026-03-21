using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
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
            var loadingViewModel = new LoadingWindowViewModel();
            var loadingWindow = new LoadingWindow
            {
                DataContext = loadingViewModel
            };

            desktop.MainWindow = loadingWindow;

            loadingWindow.Opened += async (_, _) =>
            {
                var assetRoot = Path.Combine(AppContext.BaseDirectory, "Assets", "Songs");
                var progress = new Progress<SongPreloadProgress>(loadingViewModel.ApplyProgress);

                try
                {
                    var preloader = new SongPreloader(new SongAssetLoader(new UltraStarSongParser()));
                    var songLibrary = await preloader.LoadIntoMemoryAsync(assetRoot, progress);

                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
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
                        mainWindow.Show();
                        loadingWindow.Close();
                    });
                }
                catch (Exception exception)
                {
                    loadingViewModel.ApplyProgress(new SongPreloadProgress(0, 0, "Load failed", exception.Message));
                }
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
