using EnviousWispr.Core.Settings;

namespace EnviousWispr.Core.History;

/// <summary>
/// The hidden form of a saved dictation: the pre-AI text with each snippet replaced by the sentinel the
/// live take used, and what each sentinel stands for. Polish again sends <see cref="Text"/>, so the snippet
/// text is not sent.
/// </summary>
/// <remarks>
/// It repeats what the entry's saved text already holds and stays in the same row: never logged, never
/// searched, never exported. A null mask on an entry means it was saved before this was kept.
/// </remarks>
public sealed record HistorySnippetMask(string Text, IReadOnlyList<SnippetExpansionRecord> Slots)
{
    /// <summary>No snippet fired: there is nothing to hide.</summary>
    public static HistorySnippetMask None { get; } = new(string.Empty, []);

    /// <summary>A stored mask that cannot be read. It restores to nothing, so nothing is sent for it.</summary>
    public static HistorySnippetMask Unreadable { get; } = new(string.Empty, [new SnippetExpansionRecord("?", string.Empty)]);

    /// <summary>By value: the history store compares a freshly read entry with the one a caller holds.</summary>
    public bool Equals(HistorySnippetMask? other) =>
        other is not null && string.Equals(Text, other.Text, StringComparison.Ordinal) && Slots.SequenceEqual(other.Slots);

    public override int GetHashCode() => HashCode.Combine(Text, Slots.Count);
}
