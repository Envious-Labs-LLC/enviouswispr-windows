namespace EnviousWispr.Core.Reliability;

/// <summary>Whether to give back the memory the transcription model is holding.</summary>
public enum ModelUnloadDecision
{
    /// <summary>Keep it loaded. The next dictation starts immediately.</summary>
    Keep,

    /// <summary>Unload it. The next dictation pays to load it again.</summary>
    Unload,
}

/// <summary>
/// Decides when a loaded transcription model is costing more than it is saving.
/// </summary>
/// <remarks>
/// Keeping the model loaded costs memory and nothing else. Unloading it costs the next dictation a load, which a press
/// now starts beside the recording (#512) but cannot always hide. So the question is never "could we free memory" but
/// "is this memory worth more to the rest of the machine than the next dictation's speed".
///
/// Memory pressure frees it quickly. A long idle frees it only where holding it costs something: graphics memory, which
/// games and other apps want and this policy cannot read, or a machine without much memory to spare. A model on the
/// processor with plenty free stays loaded, as on macOS by default.
///
/// IT NEVER UNLOADS DURING A RECORDING, and that guard is first. Unloading the model out from under a running dictation
/// is the one outcome that loses a user's words rather than merely delaying them.
/// </remarks>
public static class ModelUnloadPolicy
{
    /// <summary>How long a model that holds graphics memory, or sits on a machine short of room, is kept while idle.</summary>
    /// <remarks>Long enough that ordinary gaps between dictations never reach it.</remarks>
    public static readonly TimeSpan IdleBeforeUnload = TimeSpan.FromMinutes(10);

    /// <summary>How long an idle machine UNDER MEMORY PRESSURE keeps the model.</summary>
    /// <remarks>
    /// Much shorter, because here the memory is wanted by something else right now. Still not zero:
    /// a momentary spike while the user is mid-thought between two dictations should not cost them
    /// a cold start on the second one.
    /// </remarks>
    public static readonly TimeSpan IdleBeforeUnloadUnderPressure = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Below this much free memory, the machine is treated as under pressure.
    /// </summary>
    /// <remarks>
    /// Deliberately well above the floor at which a dictation is refused to start. This policy is
    /// meant to act BEFORE the machine reaches the point where the user is turned away, not to be a
    /// second opinion about the same emergency.
    /// </remarks>
    public const ulong MemoryPressureBytes = 1_536UL * 1024 * 1024;

    /// <summary>
    /// With at least this much free memory, a model on the processor is never unloaded for being idle.
    /// </summary>
    /// <remarks>
    /// Room for the model itself twice over and the rest of a working desktop: well above
    /// <see cref="MemoryPressureBytes"/>, so keeping has an end long before the machine is short.
    /// </remarks>
    public const ulong KeepLoadedMemoryBytes = 4UL * 1024 * 1024 * 1024;

    /// <summary>
    /// Whether to unload the model now.
    /// </summary>
    /// <param name="isRecording">True while a dictation is in flight.</param>
    /// <param name="idle">How long since the last dictation ended.</param>
    /// <param name="snapshot">The machine's memory, or null when it could not be read.</param>
    /// <param name="holdsGraphicsMemory">True when the model sits on a graphics card.</param>
    /// <remarks>
    /// A snapshot that could not be read is neither pressure nor plenty: the ordinary long idle applies, because
    /// keeping has no end and a missing reading must not grant it.
    /// </remarks>
    public static ModelUnloadDecision Decide(
        bool isRecording,
        TimeSpan idle,
        SystemResourceSnapshot? snapshot,
        bool holdsGraphicsMemory)
    {
        if (isRecording)
        {
            return ModelUnloadDecision.Keep;
        }

        var free = snapshot is { IsAvailable: true } ? snapshot.AvailablePhysicalMemoryBytes : (ulong?)null;
        if (free < MemoryPressureBytes)
        {
            return idle >= IdleBeforeUnloadUnderPressure ? ModelUnloadDecision.Unload : ModelUnloadDecision.Keep;
        }

        if (!holdsGraphicsMemory && free >= KeepLoadedMemoryBytes)
        {
            return ModelUnloadDecision.Keep;
        }

        return idle >= IdleBeforeUnload ? ModelUnloadDecision.Unload : ModelUnloadDecision.Keep;
    }
}
