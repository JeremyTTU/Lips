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
        DiagnosticConsole.Info("App initialization started.");
        MpvRuntimeState.Initialize();
        AvaloniaXamlLoader.Load(this);
        DiagnosticConsole.Info("Avalonia XAML loaded.");
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            DiagnosticConsole.Info("Classic desktop lifetime detected. Preparing loading window.");
            var assetRoot = Path.Combine(AppContext.BaseDirectory, "Assets", "Songs");
            var songMemoryStore = new SongMemoryStore(new SongPreloader(new SongAssetLoader(new UltraStarSongParser())), assetRoot);
            var loadingViewModel = new LoadingWindowViewModel();
            var loadingWindow = new LoadingWindow
            {
                DataContext = loadingViewModel
            };

            desktop.MainWindow = loadingWindow;

            loadingWindow.Opened += async (_, _) =>
            {
                loadingWindow.Activate();
                DiagnosticConsole.Info($"Loading window opened. Preloading songs from '{assetRoot}'.");

                var progress = new Progress<SongPreloadProgress>(loadingViewModel.ApplyProgress);

                try
                {
                    await songMemoryStore.InitializeAsync(progress);
                    DiagnosticConsole.Info($"Song preload finished. Loaded {songMemoryStore.CurrentLibrary.Songs.Count} songs into memory.");
                    loadingViewModel.ApplyProgress(new SongPreloadProgress(
                        songMemoryStore.CurrentLibrary.Songs.Count,
                        songMemoryStore.CurrentLibrary.Songs.Count,
                        "Showtime",
                        "Song cache complete. Opening the main stage..."));
                    await Task.Delay(TimeSpan.FromSeconds(3));

                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        DiagnosticConsole.Info("Constructing main window services and view models.");
                        var navigationService = new NavigationService();
                        var settingsService = new SettingsService();
                        var playerProfileService = new PlayerProfileService();
                        var notificationService = new NotificationService();
                        var performanceSessionService = new PerformanceSessionService(songMemoryStore);
                        var jukeboxService = new JukeboxService(songMemoryStore, notificationService);

                        var viewModel = new MainWindowViewModel(
                            navigationService,
                            settingsService,
                            playerProfileService,
                            performanceSessionService,
                            jukeboxService,
                            notificationService);
                        var mainWindow = new MainWindow
                        {
                            DataContext = viewModel
                        };
                        settingsService.AttachWindow(mainWindow);

                        viewModel.CloseRequested += static (_, _) =>
                        {
                            if (Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime)
                            {
                                lifetime.Shutdown();
                            }
                        };

                        desktop.MainWindow = mainWindow;
                        mainWindow.Show();
                        DiagnosticConsole.Info("Main window shown. Closing loading window.");
                        loadingWindow.Close();
                    });
                }
                catch (Exception exception)
                {
                    DiagnosticConsole.Error("Startup preload failed.", exception);
                    loadingViewModel.ApplyProgress(new SongPreloadProgress(0, 0, "Load failed", exception.Message));
                }
            };

            loadingWindow.Show();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
