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

    public int PlayerOneMicrophoneIndex { get; private set; }

    public int PlayerTwoMicrophoneIndex { get; private set; } = 1;

    public double PlayerOneMicrophoneVolume { get; private set; } = 100;

    public double PlayerTwoMicrophoneVolume { get; private set; } = 100;

    public ResolutionOption SelectedResolution => _selectedResolution;

    public SettingsService() : this(AppPaths.GetDefault().SettingsFile)
    {
    }

    internal SettingsService(string settingsFilePath)
    {
        _settingsFilePath = settingsFilePath;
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

    public void UpdatePlayerOneMicrophoneIndex(int value)
    {
        PlayerOneMicrophoneIndex = Math.Max(-1, value);
        SaveAndNotify();
    }

    public void UpdatePlayerTwoMicrophoneIndex(int value)
    {
        PlayerTwoMicrophoneIndex = Math.Max(-1, value);
        SaveAndNotify();
    }

    public void UpdatePlayerOneMicrophoneVolume(double value)
    {
        PlayerOneMicrophoneVolume = Math.Clamp(value, 0, 200);
        SaveAndNotify();
    }

    public void UpdatePlayerTwoMicrophoneVolume(double value)
    {
        PlayerTwoMicrophoneVolume = Math.Clamp(value, 0, 200);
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
            PlayerOneMicrophoneIndex = Math.Max(-1, document.PlayerOneMicrophoneIndex);
            PlayerTwoMicrophoneIndex = Math.Max(-1, document.PlayerTwoMicrophoneIndex);
            PlayerOneMicrophoneVolume = Math.Clamp(document.PlayerOneMicrophoneVolume, 0, 200);
            PlayerTwoMicrophoneVolume = Math.Clamp(document.PlayerTwoMicrophoneVolume, 0, 200);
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
                ChartOffsetMilliseconds = ChartOffsetMilliseconds,
                PlayerOneMicrophoneIndex = PlayerOneMicrophoneIndex,
                PlayerTwoMicrophoneIndex = PlayerTwoMicrophoneIndex,
                PlayerOneMicrophoneVolume = PlayerOneMicrophoneVolume,
                PlayerTwoMicrophoneVolume = PlayerTwoMicrophoneVolume
            };

            var json = JsonSerializer.Serialize(document, SerializerOptions);
            Directory.CreateDirectory(Path.GetDirectoryName(_settingsFilePath)!);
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

        public int PlayerOneMicrophoneIndex { get; set; }

        public int PlayerTwoMicrophoneIndex { get; set; } = 1;

        public double PlayerOneMicrophoneVolume { get; set; } = 100;

        public double PlayerTwoMicrophoneVolume { get; set; } = 100;
    }
}
