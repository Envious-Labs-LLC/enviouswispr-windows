using System.Collections.Immutable;
using EnviousWispr.Core.Localization;

namespace EnviousWispr.Core.Audio;

/// <summary>
/// Presentation and clamping policy for per-microphone input channel selection.
/// Mirrors the macOS <c>InputChannelSettings</c> rules: offer the selector only when
/// a known capture device exposes more than one channel, use compact pills up to 6
/// channels and a dropdown beyond that, and remember choices per device ID.
/// </summary>
public static class InputChannelSelectionPolicy
{
    public const int MinimumSelectableChannelCount = 2;
    public const int MaximumSegmentedChannelCount = 6;
    public const int MaxSupportedChannelIndex = 31;

    public static string Label => Loc.T("Mic is on");
    public static string HelpDescription => Loc.T("Chooses which channel of a multi-channel audio interface EnviousWispr listens to. Remembered separately for each microphone.");

    public static bool ShouldOfferChannelSelection(string? deviceId, int channelCount) =>
        !string.IsNullOrWhiteSpace(deviceId) && channelCount >= MinimumSelectableChannelCount;

    public static bool UsesSegmentedPills(int channelCount) =>
        channelCount is >= MinimumSelectableChannelCount and <= MaximumSegmentedChannelCount;

    public static int ClampChannelIndex(int? requestedChannel, int channelCount)
    {
        if (channelCount <= 1)
        {
            return 0;
        }

        var maxIndex = Math.Min(channelCount - 1, MaxSupportedChannelIndex);
        return Math.Clamp(requestedChannel ?? 0, 0, maxIndex);
    }

    public static int ResolveSelectedChannel(
        IReadOnlyDictionary<string, int>? channelByDeviceId,
        string? deviceId,
        int channelCount)
    {
        if (!ShouldOfferChannelSelection(deviceId, channelCount) || channelByDeviceId is null || channelByDeviceId.Count == 0)
        {
            return ClampChannelIndex(0, channelCount);
        }

        var normalizedDeviceId = deviceId!.Trim();
        if (channelByDeviceId.TryGetValue(normalizedDeviceId, out var directChannel))
        {
            return ClampChannelIndex(directChannel, channelCount);
        }

        foreach (var (key, value) in channelByDeviceId)
        {
            if (string.Equals(key?.Trim(), normalizedDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                return ClampChannelIndex(value, channelCount);
            }
        }

        return ClampChannelIndex(0, channelCount);
    }

    public static IReadOnlyDictionary<string, int> WithUpdatedChannel(
        IReadOnlyDictionary<string, int>? existing,
        string deviceId,
        int channelIndex,
        int channelCount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);

        var normalizedDeviceId = deviceId.Trim();
        var clamped = ClampChannelIndex(channelIndex, channelCount);
        var builder = ImmutableDictionary.CreateBuilder<string, int>(StringComparer.OrdinalIgnoreCase);

        if (existing is not null)
        {
            foreach (var (key, value) in existing)
            {
                if (!string.IsNullOrWhiteSpace(key) && value >= 0)
                {
                    builder[key.Trim()] = Math.Clamp(value, 0, MaxSupportedChannelIndex);
                }
            }
        }

        builder[normalizedDeviceId] = clamped;
        return builder.ToImmutable();
    }

    public static string FormatChannelLabel(int channelIndex) =>
        Loc.Format("Input {0}", Math.Max(0, channelIndex) + 1);

    public static string FormatChannelCountSummary(int channelCount) =>
        channelCount >= MinimumSelectableChannelCount
            ? Loc.Format("{0} channels", channelCount)
            : string.Empty;

    public static string FormatRememberedHelper(string? deviceName) =>
        string.IsNullOrWhiteSpace(deviceName)
            ? Loc.T("Remembered for this microphone.")
            : Loc.Format("Remembered for {0}.", deviceName.Trim());
}
