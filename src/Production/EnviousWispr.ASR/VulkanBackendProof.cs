namespace EnviousWispr.ASR;

/// <summary>
/// Reads whisper.cpp's log for proof that a take ran on the Vulkan card rather than quietly on the
/// processor. It names the backend it is about to use before it knows the backend started, so a failure
/// line after that takes the proof back. Ref: #521.
/// </summary>
internal sealed class VulkanBackendProof
{
    private volatile bool _named;
    private volatile bool _failed;

    public bool Ran => _named && !_failed;

    /// <summary>A failure belongs to the take it happened in; the card's name may have been said at load.</summary>
    public void BeginTake() => _failed = false;

    public void Observe(string? message)
    {
        if (message is null)
        {
            return;
        }

        if (message.Contains("using Vulkan", StringComparison.Ordinal))
        {
            _named = true;
        }
        else if (message.Contains("no GPU found", StringComparison.Ordinal) ||
            (message.Contains("failed to initialize", StringComparison.Ordinal) &&
                message.Contains("Vulkan", StringComparison.Ordinal)))
        {
            _failed = true;
        }
    }
}
