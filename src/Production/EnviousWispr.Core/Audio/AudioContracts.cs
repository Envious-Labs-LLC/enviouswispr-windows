using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Core.Audio;

public readonly record struct AudioDeviceId(string Value);

public enum AudioDeviceTransport
{
    Unknown,
    Usb,
    Bluetooth,
    BuiltIn,
    DockOrLine,
    Virtual,
}

public sealed record AudioDeviceInfo(
    AudioDeviceId Id,
    string DisplayName,
    bool IsDefault,
    bool IsActive,
    AudioDeviceTransport Transport = AudioDeviceTransport.Unknown,
    bool IsMuted = false,
    int Channels = 1)
{
    public bool IsVirtualOrLoopback => Transport == AudioDeviceTransport.Virtual;
}

public enum AudioDeviceChangeKind
{
    Added,
    Removed,
    StateChanged,
    DefaultChanged,
}

public sealed record AudioDeviceChange(
    AudioDeviceId Id,
    AudioDeviceChangeKind Kind,
    bool AffectsCapture);

public sealed record AudioCaptureRequest(
    DictationSessionId SessionId,
    AudioDeviceId? DeviceId = null,
    bool IsBluetooth = false,
    int SelectedChannelIndex = 0);

public sealed record AudioCaptureStopped(
    DictationSessionId SessionId,
    AppError Error);

public readonly record struct AudioLevel(float Peak, float RootMeanSquare)
{
    public static AudioLevel Silent { get; } = new(0, 0);
}

public sealed record AudioOperationResult(bool Succeeded, AppError? Error = null);

public sealed record AudioSnapshot(
    DictationSessionId SessionId,
    ReadOnlyMemory<float> Samples,
    int SampleRate,
    int Channels);

public sealed record IncrementalAudioSnapshot(
    DictationSessionId SessionId,
    int SampleRate,
    int StartSample,
    int TotalCapturedSamples,
    ReadOnlyMemory<float> Samples);

public interface IAudioIncrementalSnapshotSource : IAudioSnapshotSource
{
    IncrementalAudioSnapshot? GetSnapshotFrom(int startSample);
}

/// <summary>
/// Reports how long the last start spent opening the device versus starting the stream.
/// </summary>
/// <remarks>
/// EXISTED TO DECIDE WHETHER WARMING IS WORTH BUILDING AT ALL, AND IT HAS NOW DECIDED IT. Holding a
/// microphone open between dictations only helps if OPENING is the slow half. Measured on the
/// Windows development machine against a Logitech BRIO on 2026-08-30, ten consecutive starts:
///
///   device open   median 0 ms, mean 1.5 ms, worst 15 ms
///   stream start  median 13 ms, mean 13.4 ms, worst 20 ms
///
/// ON THIS EVIDENCE OPENING IS FREE, SO WARMING BUYS ALMOST NOTHING. The half a warm device would
/// remove is the one already costing about a millisecond and a half. Fifteen milliseconds in total
/// is a fraction of a syllable, so holding a microphone open permanently would trade a
/// microphone-in-use light that never goes out for a saving nobody can perceive.
///
/// WHAT THE EVIDENCE IS NOT, STATED BECAUSE A NUMBER READS AS SETTLED AND THIS ONE IS NOT. It is one
/// USB microphone on one machine, ten starts in a row with the device warm from the run before, and
/// the second number stops when the stream START RETURNS rather than when the first audio buffer
/// arrives. A continuously warm stream could in principle remove both calls, and none of this says
/// anything about a Bluetooth headset, a laptop's built-in microphone, or a device left idle for an
/// hour. Treat it as reason not to build warming NEXT, not as a closed question: the measurement
/// that would close it is key press to first buffer, cold and after an idle, across those devices.
///
/// IT DOES NOT SETTLE PRE-ROLL, which is a different question. People begin speaking slightly before
/// they press, and a ring buffer would help with that however fast the device opens. What this rules
/// out is warming as the reason to build one.
///
/// A SPLIT, NOT A TOTAL. The total was already known and was never the question. Two numbers that
/// add up to it is the only shape that answers "which half would warming remove".
/// </remarks>
public interface ICaptureStartTimings
{
    /// <summary>Milliseconds spent opening the device on the last start, or null if none has run.</summary>
    long? LastDeviceOpenMilliseconds { get; }

    /// <summary>Milliseconds spent starting the stream on the last start, or null if none has run.</summary>
    long? LastStreamStartMilliseconds { get; }
}

/// <summary>A capture that can also say what it received, which is what a microphone test is for.</summary>
public interface IMicrophoneTestCapture : IAudioCapture, ICaptureDiagnostics
{
}

/// <summary>Counts what the microphone actually delivered, so silence can be told from failure.</summary>
/// <remarks>
/// AN ALL-SILENT RECORDING LOOKS EXACTLY LIKE A GOOD ONE FROM OUTSIDE. It starts, it runs for the
/// right duration, it produces the right sample rate and the right number of samples, and every one
/// of them is zero. The audio check shipped for months asserting all of that and never once asking
/// whether anything was HEARD, so a capture path handing the app digital silence passed it.
///
/// THE FLAG IS THE HALF THAT SAYS WHY. Windows marks a packet AUDCLNT_BUFFERFLAGS_SILENT when it is
/// handing over zeroes on purpose, and the capture honours that by writing zeroes. Silence WITH the
/// flag is Windows saying there is nothing to hear; silence WITHOUT it is a microphone that is on
/// and delivering nothing, which is a different fault with a different cause. Counting both is what
/// makes the difference visible in one run instead of a day of guessing.
/// </remarks>
public interface ICaptureDiagnostics
{
    /// <summary>Audio packets delivered during the last capture.</summary>
    int LastPacketCount { get; }

    /// <summary>How many of those Windows marked as deliberately silent.</summary>
    int LastSilentPacketCount { get; }

    /// <summary>The loudest single sample seen during the last capture.</summary>
    float LastPeak { get; }

    /// <summary>The loudest root-mean-square seen during the last capture.</summary>
    /// <remarks>
    /// BOTH NUMBERS, BECAUSE A CHECK THAT READS ONE CANNOT SPEAK FOR THE OTHER. The meter is driven
    /// from the root-mean-square and the audio check reads the peak, so a fault that moved one and
    /// not the other would leave the check green while the meter sat flat. They come from the same
    /// converted buffer and should agree; reporting both is what makes a disagreement visible
    /// instead of a puzzle.
    /// </remarks>
    float LastRootMeanSquare { get; }
}

public interface IAudioSnapshotSource
{
    /// <summary>The most recent <paramref name="maximumDuration"/> of the take so far.</summary>
    /// <param name="maximumDuration">
    /// A ceiling, never a requirement. A duration longer than what has been captured returns
    /// everything captured, so `TimeSpan.MaxValue` is the supported way to ask for the whole
    /// recording rather than a rolling window.
    /// </param>
    /// <remarks>
    /// THAT LAST SENTENCE IS WRITTEN DOWN BECAUSE BOTH IMPLEMENTATIONS USED TO CRASH ON IT. Each
    /// converted the duration to a sample count with a `checked` cast, so a caller asking for
    /// everything got an `OverflowException` instead of everything. The streaming head start asks
    /// for exactly that, and was abandoned 511 ms into every recording ever made. A contract that
    /// only one value can break is a contract that needs stating. Ref: #96.
    /// </remarks>
    AudioSnapshot? GetSnapshot(TimeSpan maximumDuration);
}

public interface IAudioCapture : IAsyncDisposable
{
    event EventHandler<AudioLevel>? LevelChanged;

    event EventHandler<AudioCaptureStopped>? UnexpectedStop
    {
        add { }
        remove { }
    }

    bool IsCapturing { get; }

    Task<AudioOperationResult> StartAsync(
        AudioCaptureRequest request,
        CancellationToken cancellationToken = default);

    Task<CapturedAudio> StopAsync(CancellationToken cancellationToken = default);

    Task<AudioOperationResult> CancelAsync(CancellationToken cancellationToken = default);
}

public interface IAudioDeviceCatalog : IDisposable
{
    event EventHandler<AudioDeviceChange>? DevicesChanged;

    Task<IReadOnlyList<AudioDeviceInfo>> GetCaptureDevicesAsync(
        CancellationToken cancellationToken = default);
}

public readonly record struct ExactZeroRun(
    int SampleCount,
    bool SinceTakeStart,
    bool IsEndpointMuted = false);

public enum MicSilenceLevel
{
    None = 0,
    Calm = 1,
    Strong = 2,
}

public interface ISilentMicSampleSource
{
    ExactZeroRun? CurrentExactZeroRun { get; }

    bool LastCaptureWasWholeZero { get; }

    bool IsEndpointMuted => false;

    bool LastCaptureWasEndpointMuted => false;
}

public interface IWarmAudioCapture
{
    MicrophoneWarmPolicy WarmPolicy { get; }

    Task SetWarmPolicyAsync(MicrophoneWarmPolicy policy, CancellationToken cancellationToken = default);

    Task TearDownWarmAsync(CancellationToken cancellationToken = default);

    Task RefreshWarmAsync(AudioDeviceId? deviceId, bool isBluetooth = false, CancellationToken cancellationToken = default) =>
        TearDownWarmAsync(cancellationToken);

    /// <summary>
    /// The headsets with Fast Bluetooth Mode on. After a dictation on one of them its microphone stays open
    /// for <see cref="HeadsetHold.Duration"/>, whatever Microphone readiness says, until another program
    /// plays through that headset. Taking a headset off the list closes it at once. Ref: #840.
    /// </summary>
    Task SetHeldHeadsetsAsync(IReadOnlyCollection<AudioDeviceId> headsets, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    /// <summary>The Fast Bluetooth Mode headset kept ready right now, between dictations.</summary>
    AudioDeviceId? HeldHeadset => null;

    /// <summary><see cref="HeldHeadset"/> may have changed. Raised on a background thread.</summary>
    event EventHandler? HeldHeadsetChanged
    {
        add { }
        remove { }
    }
}

/// <summary>The times of Fast Bluetooth Mode. Ref: #840.</summary>
public static class HeadsetHold
{
    /// <summary>How long the headset stays ready after a dictation (macOS: the idle release on an ordinary headset).</summary>
    public static readonly TimeSpan Duration = TimeSpan.FromSeconds(120);

    /// <summary>How often, while it is held, the app asks whether something else plays through it.</summary>
    public static readonly TimeSpan PlaybackCheckInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>How long one such question may take before the headset is let go without an answer. The slowest seen took 136 ms, on a busy PC.</summary>
    public static readonly TimeSpan PlaybackCheckDeadline = TimeSpan.FromSeconds(2);
}
