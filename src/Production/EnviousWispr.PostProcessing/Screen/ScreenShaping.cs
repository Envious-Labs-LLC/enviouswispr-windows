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
    /// <summary>
    /// File names first, then the email layout on top, as on macOS. Never drops or reorders a word outside a
    /// file name.
    /// </summary>
    /// <param name="text">The text that would be written without the screen.</param>
    /// <param name="take">What was read from the box's window.</param>
    /// <param name="before">The words before the AI polish.</param>
    /// <param name="saved">The words the user added, which a screen name never replaces.</param>
    /// <param name="spellNames">The words are English.</param>
    /// <param name="layout">The language of an email that can be laid out, or null.</param>
    public static ScreenShape Apply(
        string text,
        ScreenTake take,
        string? before,
        IReadOnlyCollection<string>? saved,
        bool spellNames,
        EmailLanguage? layout,
        bool startsLine,
        bool endsLine)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(take);
        var shaped = text;
        if (spellNames && take.Texts.Count > 0)
        {
            // From right to left, so that the places still to change stay where they were found.
            foreach (var edit in new ScreenFileNames(take.Texts).Edits(text, before, saved).OrderByDescending(edit => edit.Span.Start))
            {
                shaped = string.Concat(shaped.AsSpan(0, edit.Span.Start), edit.Shown, shaped.AsSpan(edit.Span.End));
            }
        }

        var spelled = !string.Equals(shaped, text, StringComparison.Ordinal);
        if (take.IsMailBody && layout is { } language &&
            EmailEnvelope.Layout(shaped, language, startsLine, endsLine) is { } email)
        {
            return new ScreenShape(email.Text, spelled, !string.Equals(email.Text, shaped, StringComparison.Ordinal));
        }

        return new ScreenShape(shaped, spelled, LaidOut: false);
    }
}
