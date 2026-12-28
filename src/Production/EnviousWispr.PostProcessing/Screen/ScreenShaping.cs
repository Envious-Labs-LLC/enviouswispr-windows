using EnviousWispr.Core.Screen;

namespace EnviousWispr.PostProcessing.Screen;

/// <summary>The words a take writes, after what the screen changed in them.</summary>
/// <param name="SpellingChanged">A name is now spelled as the screen shows it.</param>
/// <param name="LaidOut">The greeting or the sign-off of an email got its own lines.</param>
public sealed record ScreenShape(string Text, bool SpellingChanged, bool LaidOut)
{
    public bool Changed => SpellingChanged || LaidOut;
}

public static class ScreenShaping
{
    /// <summary>The file names that the window writes otherwise than they were said.</summary>
    /// <param name="before">The words before the AI polish.</param>
    /// <param name="saved">The words the user added, which a screen name never replaces.</param>
    public static IReadOnlyList<ScreenNameEdit> FileNames(
        string text, ScreenTake take, string? before, IReadOnlyCollection<string>? saved)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(take);
        return take.Texts.Count == 0
            ? []
            : [.. new ScreenFileNames(take.Texts).Edits(text, before, saved)
                .Select(edit => new ScreenNameEdit(edit.Span, text[edit.Span.Start..edit.Span.End], edit.Shown))];
    }

    /// <summary>
    /// The names first, then the email layout on top, as on macOS. Never drops or reorders a word outside a changed
    /// name.
    /// </summary>
    /// <param name="text">The text that would be written without the screen.</param>
    /// <param name="edits">The file names and other names to write, at places of <paramref name="text"/> that do not overlap.</param>
    /// <param name="isMailBody">The box is the body of an email.</param>
    /// <param name="layout">The language of an email that can be laid out, or null.</param>
    public static ScreenShape Apply(
        string text,
        IReadOnlyList<ScreenNameEdit> edits,
        bool isMailBody,
        EmailLanguage? layout,
        bool startsLine,
        bool endsLine)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(edits);
        var shaped = text;
        // From right to left, so that the places still to change stay where they were found.
        foreach (var edit in edits.OrderByDescending(edit => edit.Span.Start))
        {
            shaped = string.Concat(shaped.AsSpan(0, edit.Span.Start), edit.Shown, shaped.AsSpan(edit.Span.End));
        }

        var spelled = !string.Equals(shaped, text, StringComparison.Ordinal);
        if (isMailBody && layout is { } language &&
            EmailEnvelope.Layout(shaped, language, startsLine, endsLine) is { } email)
        {
            return new ScreenShape(email.Text, spelled, !string.Equals(email.Text, shaped, StringComparison.Ordinal));
        }

        return new ScreenShape(shaped, spelled, LaidOut: false);
    }
}
