namespace EnviousWispr.Core.Dictation;

/// <summary>The two ends of a take.</summary>
[Flags]
public enum TextEdges
{
    None = 0,
    Start = 1,
    End = 2,
    Both = Start | End,
}

/// <summary>Line breaks at the start or end of a take: what "new line" said there writes. Ref: #770.</summary>
public static class EdgeLineBreaks
{
    /// <summary>The white space that opens <paramref name="text"/>, when a line break is in it.</summary>
    public static string Leading(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var run = text[..(text.Length - text.TrimStart().Length)];
        return run.AsSpan().IndexOfAny('\r', '\n') < 0 ? string.Empty : run;
    }

    /// <summary>The white space that closes <paramref name="text"/>, when a line break is in it.</summary>
    public static string Trailing(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var run = text[text.TrimEnd().Length..];
        return run.AsSpan().IndexOfAny('\r', '\n') < 0 ? string.Empty : run;
    }

    /// <summary>Whether there is nothing to write: no words and no line break.</summary>
    public static bool IsNothing(string text) => string.IsNullOrWhiteSpace(text) && Leading(text).Length == 0;

    /// <summary><paramref name="text"/> with its breaks only at the ends named by <paramref name="kept"/>.</summary>
    public static string Keep(string text, TextEdges kept)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!kept.HasFlag(TextEdges.Start))
        {
            text = text[Leading(text).Length..];
        }

        if (!kept.HasFlag(TextEdges.End))
        {
            text = text[..^Trailing(text).Length];
        }

        return text;
    }

    /// <summary>
    /// Gives a rewritten take the edge breaks of what was sent: a model's answer arrives trimmed. An answer with a
    /// break of its own at that end gets no second one.
    /// </summary>
    public static string Restore(string sent, string answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        var start = Leading(answer).Length == 0 ? Leading(sent) : string.Empty;
        var end = Trailing(answer).Length == 0 ? Trailing(sent) : string.Empty;
        return start + answer + end;
    }
}
