using System.Diagnostics;
using SDL2;

namespace LipsClone.Game.Services;

public sealed class ChartCalibrationSession : IDisposable
{
    private const int OutputSampleRate = 48000;
    private const int OutputChannels = 2;
    private const int BytesPerSample = 2;
    private const int BytesPerFrame = OutputChannels * BytesPerSample;
    private const int BeatsPerLoop = 16;
    private const int WarmupBeats = 4;
    private const int MinimumSampleCount = 6;
    private static readonly TimeSpan BeatInterval = TimeSpan.FromMilliseconds(700);
    private static readonly TimeSpan BeepDuration = TimeSpan.FromMilliseconds(75);
    private static readonly TimeSpan MaxTapDistance = TimeSpan.FromMilliseconds(280);

    private readonly uint _audioDeviceId;
    private readonly byte[] _loopPcmBytes;
    private readonly int _targetQueuedBytes;
    private readonly TimeSpan _estimatedOutputLatency;
    private readonly Stopwatch _stopwatch = new();
    private readonly List<double> _tapOffsetsMilliseconds = [];
    private int _lastCapturedBeatIndex = -1;

    private ChartCalibrationSession(uint audioDeviceId, byte[] loopPcmBytes, int targetQueuedBytes, TimeSpan estimatedOutputLatency)
    {
        _audioDeviceId = audioDeviceId;
        _loopPcmBytes = loopPcmBytes;
        _targetQueuedBytes = targetQueuedBytes;
        _estimatedOutputLatency = estimatedOutputLatency;
        Reset();
    }

    public int SampleCount => _tapOffsetsMilliseconds.Count;

    public IReadOnlyList<double> TapOffsetsMilliseconds => _tapOffsetsMilliseconds;

    public double? AverageTapOffsetMilliseconds => _tapOffsetsMilliseconds.Count == 0
        ? null
        : _tapOffsetsMilliseconds.Average();

    public double? RecommendedChartOffsetMilliseconds => _tapOffsetsMilliseconds.Count < MinimumSampleCount
        ? null
        : Math.Clamp(_tapOffsetsMilliseconds.Average() - _estimatedOutputLatency.TotalMilliseconds, -1000d, 1000d);

    public int BeatIndex => Math.Max(0, (int)Math.Floor(_stopwatch.Elapsed.TotalMilliseconds / BeatInterval.TotalMilliseconds));

    public double PulseStrength
    {
        get
        {
            var beatProgress = GetBeatProgress();
            var distanceToBeat = Math.Min(beatProgress, 1d - beatProgress);
            return 1d - Math.Clamp(distanceToBeat / 0.18d, 0d, 1d);
        }
    }

    public TimeSpan TimeToNextBeat
    {
        get
        {
            var beatProgress = GetBeatProgress();
            var remainingFraction = beatProgress <= 0d ? 0d : 1d - beatProgress;
            return TimeSpan.FromMilliseconds(remainingFraction * BeatInterval.TotalMilliseconds);
        }
    }

    public static ChartCalibrationSession? TryCreate()
    {
        EnsureAudioSubsystem();

        var desired = new SDL.SDL_AudioSpec
        {
            freq = OutputSampleRate,
            format = SDL.AUDIO_S16SYS,
            channels = OutputChannels,
            samples = 2048,
            callback = null,
            userdata = IntPtr.Zero
        };

        var audioDeviceId = SDL.SDL_OpenAudioDevice(null, 0, ref desired, out var obtained, 0);
        if (audioDeviceId == 0)
        {
            DiagnosticConsole.Warn("SDL_OpenAudioDevice failed for chart calibration: " + SDL.SDL_GetError());
            return null;
        }

        var loopPcmBytes = BuildLoopPcm();
        var bytesPerSecond = obtained.freq * obtained.channels * BytesPerSample;
        var targetQueuedBytes = Math.Max(loopPcmBytes.Length * 2, bytesPerSecond / 2);
        var estimatedOutputLatency = obtained.freq > 0 && obtained.samples > 0
            ? TimeSpan.FromSeconds(obtained.samples / (double)obtained.freq)
            : TimeSpan.Zero;
        DiagnosticConsole.Info($"Chart calibration audio ready. device={audioDeviceId}, freq={obtained.freq}, channels={obtained.channels}, samples={obtained.samples}, outputLatency={estimatedOutputLatency.TotalMilliseconds:0.#}ms.");
        return new ChartCalibrationSession(audioDeviceId, loopPcmBytes, targetQueuedBytes, estimatedOutputLatency);
    }

    public void Reset()
    {
        if (_audioDeviceId == 0)
        {
            return;
        }

        _tapOffsetsMilliseconds.Clear();
        _lastCapturedBeatIndex = -1;
        SDL.SDL_ClearQueuedAudio(_audioDeviceId);
        SDL.SDL_PauseAudioDevice(_audioDeviceId, 1);
        Update();
        SDL.SDL_PauseAudioDevice(_audioDeviceId, 0);
        _stopwatch.Restart();
    }

    public void Update()
    {
        if (_audioDeviceId == 0)
        {
            return;
        }

        while (SDL.SDL_GetQueuedAudioSize(_audioDeviceId) < _targetQueuedBytes)
        {
            if (SDL.SDL_QueueAudio(_audioDeviceId, _loopPcmBytes, (uint)_loopPcmBytes.Length) != 0)
            {
                DiagnosticConsole.Warn("SDL_QueueAudio failed for chart calibration: " + SDL.SDL_GetError());
                break;
            }
        }
    }

    public bool TryRegisterTap(out double tapOffsetMilliseconds)
    {
        tapOffsetMilliseconds = 0d;
        if (_audioDeviceId == 0)
        {
            return false;
        }

        Update();

        var elapsed = _stopwatch.Elapsed;
        var nearestBeatIndex = (int)Math.Round(elapsed.TotalMilliseconds / BeatInterval.TotalMilliseconds, MidpointRounding.AwayFromZero);
        if (nearestBeatIndex < WarmupBeats || nearestBeatIndex == _lastCapturedBeatIndex)
        {
            return false;
        }

        var nearestBeatTime = TimeSpan.FromMilliseconds(nearestBeatIndex * BeatInterval.TotalMilliseconds);
        tapOffsetMilliseconds = (elapsed - nearestBeatTime).TotalMilliseconds;
        if (Math.Abs(tapOffsetMilliseconds) > MaxTapDistance.TotalMilliseconds)
        {
            return false;
        }

        _lastCapturedBeatIndex = nearestBeatIndex;
        _tapOffsetsMilliseconds.Add(tapOffsetMilliseconds);
        return true;
    }

    public void Dispose()
    {
        if (_audioDeviceId == 0)
        {
            return;
        }

        SDL.SDL_ClearQueuedAudio(_audioDeviceId);
        SDL.SDL_CloseAudioDevice(_audioDeviceId);
    }

    private double GetBeatProgress()
    {
        var beatIntervalMilliseconds = BeatInterval.TotalMilliseconds;
        if (beatIntervalMilliseconds <= 0d)
        {
            return 0d;
        }

        var progress = (_stopwatch.Elapsed.TotalMilliseconds % beatIntervalMilliseconds) / beatIntervalMilliseconds;
        return progress < 0d ? progress + 1d : progress;
    }

    private static void EnsureAudioSubsystem()
    {
        if (SDL.SDL_WasInit(SDL.SDL_INIT_AUDIO) != 0)
        {
            return;
        }

        if (SDL.SDL_InitSubSystem(SDL.SDL_INIT_AUDIO) < 0)
        {
            throw new InvalidOperationException("SDL_InitSubSystem(SDL_INIT_AUDIO) failed for chart calibration: " + SDL.SDL_GetError());
        }
    }

    private static byte[] BuildLoopPcm()
    {
        var totalDuration = TimeSpan.FromMilliseconds(BeatInterval.TotalMilliseconds * BeatsPerLoop);
        var totalSamples = Math.Max(1, (int)Math.Ceiling(totalDuration.TotalSeconds * OutputSampleRate));
        var pcmBytes = new byte[totalSamples * BytesPerFrame];
        var beepSamples = Math.Max(1, (int)Math.Ceiling(BeepDuration.TotalSeconds * OutputSampleRate));

        for (var beatIndex = 0; beatIndex < BeatsPerLoop; beatIndex++)
        {
            var beatStartSample = (int)Math.Round(beatIndex * BeatInterval.TotalSeconds * OutputSampleRate);
            for (var sampleIndex = 0; sampleIndex < beepSamples && beatStartSample + sampleIndex < totalSamples; sampleIndex++)
            {
                var progress = sampleIndex / (double)beepSamples;
                var envelope = (1d - progress) * Math.Sin(progress * Math.PI);
                var waveform = Math.Sin(2d * Math.PI * 880d * sampleIndex / OutputSampleRate);
                var amplitude = (short)Math.Clamp((int)Math.Round(waveform * envelope * short.MaxValue * 0.4d), short.MinValue, short.MaxValue);
                var writeIndex = (beatStartSample + sampleIndex) * BytesPerFrame;
                var bytes = BitConverter.GetBytes(amplitude);
                for (var channel = 0; channel < OutputChannels; channel++)
                {
                    var channelOffset = writeIndex + channel * BytesPerSample;
                    pcmBytes[channelOffset] = bytes[0];
                    pcmBytes[channelOffset + 1] = bytes[1];
                }
            }
        }

        return pcmBytes;
    }
}
