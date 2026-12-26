namespace EnviousWispr.Core.History;

/// <summary>What a History entry was made by. One rule for the list, the filter and the stored column.</summary>
public static class HistoryEntryKinds
{
    /// <summary>
    /// A file is an entry that names the file it came from. The engine id says nothing: every version
    /// that saved file transcriptions saved the path, and a speech model's id can contain "transcribe".
    /// </summary>
    public static bool IsFileTranscription(DictationHistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.MeetingId is null && !string.IsNullOrWhiteSpace(entry.SourceFilePath);
    }

    /// <summary>A dictation that was kept without being pasted: the "Held safely" mark.</summary>
    /// <remarks>A MEETING IS NEVER PASTED, so it is saved as not delivered and holds nothing back (#628).</remarks>
    public static bool IsHeld(DictationHistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return !entry.WasDelivered && entry.MeetingId is null;
    }
}
