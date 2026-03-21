using SDL2;

namespace LipsClone.Game.Services;

public sealed class MicrophoneLevelMonitor : IDisposable
{
    private readonly uint _audioDeviceId;
    private readonly string _deviceName;
    private double _gainMultiplier;

    private MicrophoneLevelMonitor(uint audioDeviceId, string deviceName, double gainPercent)
    {
        _audioDeviceId = audioDeviceId;
        _deviceName = deviceName;
        _gainMultiplier = Math.Max(0d, gainPercent) / 100d;
    }

    public double LevelPercent { get; private set; }

    public static MicrophoneLevelMonitor? TryCreate(int preferredCaptureIndex, string label, double gainPercent)
    {
        MicrophoneDeviceCatalog.EnsureAudioSubsystem();

        var devices = MicrophoneDeviceCatalog.GetCaptureDevices();
        if (devices.Count == 0)
        {
            DiagnosticConsole.Warn($"No capture microphones were detected for {label} settings meter.");
            return null;
        }

        var resolved = devices.FirstOrDefault(device => device.Index == preferredCaptureIndex) ?? devices[0];
        var desired = new SDL.SDL_AudioSpec
        {
            freq = 48000,
            format = SDL.AUDIO_F32SYS,
            channels = 1,
            samples = 1024,
            callback = null,
            userdata = IntPtr.Zero
        };

        var audioDeviceId = SDL.SDL_OpenAudioDevice(resolved.Name, 1, ref desired, out var obtained, 0);
        if (audioDeviceId == 0)
        {
            DiagnosticConsole.Warn($"SDL_OpenAudioDevice failed for {label} settings meter '{resolved.Name}': {SDL.SDL_GetError()}");
            return null;
        }

        SDL.SDL_PauseAudioDevice(audioDeviceId, 0);
        DiagnosticConsole.Info($"Monitoring microphone for {label}: '{resolved.Name}' ({obtained.freq} Hz, {obtained.channels} channel(s), format=0x{obtained.format:X}).");
        return new MicrophoneLevelMonitor(audioDeviceId, resolved.Name, gainPercent);
    }

    public void UpdateGain(double gainPercent)
    {
        _gainMultiplier = Math.Max(0d, gainPercent) / 100d;
    }

    public void Update()
    {
        if (_audioDeviceId == 0)
        {
            LevelPercent = 0d;
            return;
        }

        var queuedBytes = (int)SDL.SDL_GetQueuedAudioSize(_audioDeviceId);
        if (queuedBytes <= 0)
        {
            LevelPercent *= 0.92d;
            return;
        }

        var rawBytes = new byte[queuedBytes];
        var dequeuedBytes = (int)SDL.SDL_DequeueAudio(_audioDeviceId, rawBytes, (uint)rawBytes.Length);
        if (dequeuedBytes <= 0)
        {
            LevelPercent *= 0.92d;
            return;
        }

        var floatCount = dequeuedBytes / sizeof(float);
        if (floatCount <= 0)
        {
            LevelPercent *= 0.92d;
            return;
        }

        var samples = new float[floatCount];
        Buffer.BlockCopy(rawBytes, 0, samples, 0, floatCount * sizeof(float));

        double energy = 0d;
        for (var index = 0; index < samples.Length; index++)
        {
            var sample = samples[index] * _gainMultiplier;
            energy += sample * sample;
        }

        var rms = Math.Sqrt(energy / samples.Length);
        var targetLevel = Math.Clamp(rms * 280d, 0d, 100d);
        LevelPercent = Math.Max(targetLevel, LevelPercent * 0.84d);
    }

    public void Dispose()
    {
        if (_audioDeviceId == 0)
        {
            return;
        }

        SDL.SDL_ClearQueuedAudio(_audioDeviceId);
        SDL.SDL_CloseAudioDevice(_audioDeviceId);
        DiagnosticConsole.Info($"Stopped settings monitor for microphone '{_deviceName}'.");
    }
}
