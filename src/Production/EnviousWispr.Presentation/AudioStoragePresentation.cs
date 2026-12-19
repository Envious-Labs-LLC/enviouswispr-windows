using System.Globalization;
using EnviousWispr.Core.History;

namespace EnviousWispr.Presentation;

/// <summary>Presentation model for local dictation audio storage usage and the "Free up space" dialog.</summary>
public sealed record AudioStorageUsagePresentation(
    string SummaryText,
    double UsagePercent,
    bool HasRecordings,
    string DeleteDialogTitle,
    string DeleteDialogMessage,
    string DeleteConfirmButtonText,
    string DeleteCancelButtonText);

/// <summary>Pure formatting and capacity math for the App Settings dictation audio storage section.</summary>
public static class AudioStoragePresentation
{
    public const string DeleteTitle = "Delete all dictation recordings?";
    public const string DeleteConfirmText = "Delete all recordings";
    public const string DeleteCancelText = "Keep recordings";

    public static AudioStorageUsagePresentation Present(
        DictationAudioStorageSnapshot snapshot,
        CultureInfo? culture = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var effectiveCulture = culture ?? CultureInfo.InvariantCulture;
        var count = Math.Max(0, snapshot.RecordingCount);
        var bytes = Math.Max(0L, snapshot.TotalBytes);
        var budget = Math.Max(1L, snapshot.BudgetBytes);
        var hasRecordings = count > 0 || bytes > 0;

        string summaryText;
        if (!hasRecordings)
        {
            summaryText = "No saved dictation recordings on this PC.";
        }
        else
        {
            var countLabel = count == 1 ? "1 recording" : $"{count.ToString(effectiveCulture)} recordings";
            var usedText = FormatByteCount(bytes, effectiveCulture);
            var budgetText = FormatByteCount(budget, effectiveCulture);
            summaryText = $"{countLabel} \u00B7 {usedText} of {budgetText} limit";
        }

        var fraction = Math.Clamp((double)bytes / budget, 0d, 1d);
        var percent = Math.Clamp(fraction * 100d, 0d, 100d);
        var formattedTotal = FormatByteCount(bytes, effectiveCulture);
        var dialogMessage = hasRecordings
            ? $"Every saved dictation audio recording ({formattedTotal}) is permanently deleted from this PC. Your saved transcript text stays. This can't be undone."
            : "Every saved dictation audio recording is permanently deleted from this PC. Your saved transcript text stays. This can't be undone.";

        return new AudioStorageUsagePresentation(
            SummaryText: summaryText,
            UsagePercent: percent,
            HasRecordings: hasRecordings,
            DeleteDialogTitle: DeleteTitle,
            DeleteDialogMessage: dialogMessage,
            DeleteConfirmButtonText: DeleteConfirmText,
            DeleteCancelButtonText: DeleteCancelText);
    }

    public static string FormatByteCount(long bytes, CultureInfo? culture = null)
    {
        var effectiveCulture = culture ?? CultureInfo.InvariantCulture;
        var safeBytes = Math.Max(0L, bytes);
        if (safeBytes == 0)
        {
            return "0 KB";
        }

        const double kib = 1024d;
        const double mib = kib * 1024d;
        const double gib = mib * 1024d;

        if (safeBytes < (long)kib)
        {
            return "< 1 KB";
        }

        if (safeBytes < (long)mib)
        {
            var kb = Math.Max(1, (int)Math.Round(safeBytes / kib, MidpointRounding.AwayFromZero));
            return $"{kb.ToString(effectiveCulture)} KB";
        }

        if (safeBytes < (long)gib)
        {
            var mb = safeBytes / mib;
            return mb >= 100d
                ? $"{Math.Round(mb, MidpointRounding.AwayFromZero).ToString("F0", effectiveCulture)} MB"
                : $"{mb.ToString("F1", effectiveCulture)} MB";
        }

        var gb = safeBytes / gib;
        return $"{gb.ToString("F1", effectiveCulture)} GB";
    }
}
