using SDL2;

namespace LipsClone.Game.Services;

public static class MicrophoneDeviceCatalog
{
    public static IReadOnlyList<MicrophoneDeviceOption> GetCaptureDevices()
    {
        EnsureAudioSubsystem();

        var deviceCount = SDL.SDL_GetNumAudioDevices(1);
        if (deviceCount <= 0)
        {
            return Array.Empty<MicrophoneDeviceOption>();
        }

        var devices = new List<MicrophoneDeviceOption>(deviceCount);
        for (var index = 0; index < deviceCount; index++)
        {
            var name = SDL.SDL_GetAudioDeviceName(index, 1);
            devices.Add(new MicrophoneDeviceOption(index, string.IsNullOrWhiteSpace(name) ? $"Microphone {index + 1}" : name));
        }

        return devices;
    }

    internal static void EnsureAudioSubsystem()
    {
        if (SDL.SDL_WasInit(SDL.SDL_INIT_AUDIO) != 0)
        {
            return;
        }

        if (SDL.SDL_InitSubSystem(SDL.SDL_INIT_AUDIO) < 0)
        {
            throw new InvalidOperationException("SDL_InitSubSystem(SDL_INIT_AUDIO) failed: " + SDL.SDL_GetError());
        }
    }
}
