using System.Text.Json;
using LipsClone.Game.Services;

namespace LipsClone.Game.UI;

public sealed class SettingsService
{
    public event EventHandler? SettingsChanged;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true
    };

    private ResolutionOption _selectedResolution = new(1320, 820);
    private readonly string _settingsFilePath;

    public IReadOnlyList<ResolutionOption> ResolutionOptions { get; } =
    [
        new ResolutionOption(1280, 720),
        new ResolutionOption(1600, 900),
        new ResolutionOption(1920, 1080)
    ];

    public double MasterVolume { get; private set; } = 78;

    public double VoicesVolume { get; private set; } = 68;

    public double PlaybackVolume { get; private set; } = 74;

    public bool IsFullscreen { get; private set; } = true;

    public bool IsVSyncEnabled { get; private set; } = true;

    public double ChartOffsetMilliseconds { get; private set; }

    public ResolutionOption SelectedResolution => _selectedResolution;

    public SettingsService()
    {
        _settingsFilePath = Path.Combine(AppContext.BaseDirectory, "settings.json");
        LoadFromDisk();
    }

    public void UpdateResolution(ResolutionOption? resolution)
    {
        if (resolution is null)
        {
            return;
        }

        _selectedResolution = resolution;
        SaveAndNotify();
    }

    public void UpdateFullscreen(bool value)
    {
        IsFullscreen = value;
        SaveAndNotify();
    }

    public void UpdateVSync(bool value)
    {
        IsVSyncEnabled = value;
        SaveAndNotify();
    }

    public void UpdateMasterVolume(double value)
    {
        MasterVolume = Math.Clamp(value, 0, 100);
        SaveAndNotify();
    }

    public void UpdateVoicesVolume(double value)
    {
        VoicesVolume = Math.Clamp(value, 0, 100);
        SaveAndNotify();
    }

    public void UpdatePlaybackVolume(double value)
    {
        PlaybackVolume = Math.Clamp(value, 0, 100);
        SaveAndNotify();
    }

    public void UpdateChartOffsetMilliseconds(double value)
    {
        ChartOffsetMilliseconds = Math.Clamp(Math.Round(value), -1000, 1000);
        SaveAndNotify();
    }

    private void SaveAndNotify()
    {
        SaveToDisk();
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void LoadFromDisk()
    {
        if (!File.Exists(_settingsFilePath))
        {
            return;
        }

        try
        {
            var json = File.ReadAllText(_settingsFilePath);
            var document = JsonSerializer.Deserialize<SettingsDocument>(json, SerializerOptions);
            if (document is null)
            {
                return;
            }

            var matchingResolution = ResolutionOptions.FirstOrDefault(option =>
                option.Width == document.ResolutionWidth &&
                option.Height == document.ResolutionHeight);

            if (matchingResolution is not null)
            {
                _selectedResolution = matchingResolution;
            }

            IsFullscreen = document.IsFullscreen;
            IsVSyncEnabled = document.IsVSyncEnabled;
            MasterVolume = Math.Clamp(document.MasterVolume, 0, 100);
            VoicesVolume = Math.Clamp(document.VoicesVolume, 0, 100);
            PlaybackVolume = Math.Clamp(document.PlaybackVolume, 0, 100);
            ChartOffsetMilliseconds = Math.Clamp(Math.Round(document.ChartOffsetMilliseconds), -1000, 1000);
            DiagnosticConsole.Info($"Loaded settings from '{_settingsFilePath}'.");
        }
        catch (Exception exception)
        {
            DiagnosticConsole.Warn($"Settings load failed: {exception.Message}");
        }
    }

    private void SaveToDisk()
    {
        try
        {
            var document = new SettingsDocument
            {
                ResolutionWidth = _selectedResolution.Width,
                ResolutionHeight = _selectedResolution.Height,
                IsFullscreen = IsFullscreen,
                IsVSyncEnabled = IsVSyncEnabled,
                MasterVolume = MasterVolume,
                VoicesVolume = VoicesVolume,
                PlaybackVolume = PlaybackVolume,
                ChartOffsetMilliseconds = ChartOffsetMilliseconds
            };

            var json = JsonSerializer.Serialize(document, SerializerOptions);
            File.WriteAllText(_settingsFilePath, json);
        }
        catch (Exception exception)
        {
            DiagnosticConsole.Warn($"Settings save failed: {exception.Message}");
        }
    }

    private sealed class SettingsDocument
    {
        public int ResolutionWidth { get; set; }

        public int ResolutionHeight { get; set; }

        public bool IsFullscreen { get; set; } = true;

        public bool IsVSyncEnabled { get; set; } = true;

        public double MasterVolume { get; set; } = 78;

        public double VoicesVolume { get; set; } = 68;

        public double PlaybackVolume { get; set; } = 74;

        public double ChartOffsetMilliseconds { get; set; }
    }
}
