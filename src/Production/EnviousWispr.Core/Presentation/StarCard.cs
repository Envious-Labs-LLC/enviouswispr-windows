using System.Globalization;
using EnviousWispr.Core.Localization;

namespace EnviousWispr.Core.Presentation;

/// <summary>The words on the one-time card that asks for a GitHub star, from the Mac app. Ref: #845.</summary>
public static class StarCardCopy
{
    public static string WordsLine => Loc.T("words by voice!");
    public static string AskLine => Loc.T("Enjoying it? A star helps others find us.");
    public static string StarLabel => Loc.T("Star on GitHub");
    public static string ThanksLabel => Loc.T("Thank you!");
    public static string NoThanksLabel => Loc.T("No thanks");

    /// <summary>The Windows app's own repository; the Mac card opens the Mac's.</summary>
    public static readonly Uri Page = new("https://github.com/Envious-Labs-LLC/enviouswispr-windows");

    private const int WordsPerPage = 250;

    /// <summary>Null below half a page, where "about a page" is not true.</summary>
    public static string? PagesLine(long words)
    {
        var pages = (long)Math.Round((double)words / WordsPerPage, MidpointRounding.AwayFromZero);
        return pages <= 0
            ? null
            : pages == 1
                ? Loc.T("That's about a page you didn't type.")
                : Loc.Format("That's about {0} pages you didn't type.", pages.ToString("N0", CultureInfo.CurrentCulture));
    }

    public static string Number(long words) => words.ToString("N0", CultureInfo.CurrentCulture);

    /// <summary>The number and what it means, as one sentence for a screen reader.</summary>
    public static string Headline(long words) =>
        PagesLine(words) is { } pages
            ? $"{Number(words)} {WordsLine} {pages}"
            : $"{Number(words)} {WordsLine}";

    public static string Announcement(long words) => $"{Headline(words)} {AskLine}";
}

public enum StarCardOutcome
{
    /// <summary>The card used its one showing.</summary>
    Shown,
    Star,
    NoThanks,
}

/// <summary>How much the person has used the app, for the card's timing. Counts only, never dictated text.</summary>
/// <param name="IsCurrentUser">
/// Setup was already done when a version with the card first started. Decided once: finishing setup later does
/// not turn a new person into a current one.
/// </param>
/// <param name="Words">Words in those dictations: the card's number when History was deleted or cannot be read.</param>
public sealed record StarCardProgress(
    bool IsCurrentUser,
    int Dictations = 0,
    long Words = 0,
    int Days = 0,
    DateTimeOffset? LastCompletedAt = null);

/// <summary>What is saved about the card. A record with an outcome never asks again.</summary>
public sealed record StarCardRecord(StarCardProgress Progress, StarCardOutcome? Outcome = null);

/// <summary>The saved card state.</summary>
public interface IStarCardStore
{
    /// <summary>
    /// Null when nothing was ever saved. A file that cannot be read, or that holds anything this version does
    /// not know about the outcome, reads as already shown, so the card never comes twice.
    /// </summary>
    StarCardRecord? Read();

    /// <summary>False when it could not be saved. The outcome is written through to the disk first.</summary>
    bool Write(StarCardRecord record);
}

/// <summary>When the card may show, as on the Mac. Ref: #845.</summary>
public static class StarCardRules
{
    public const int DictationsNeeded = 10;
    public const int DaysNeeded = 4;

    /// <summary>A person who comes back after this long is not in the middle of a run of dictations.</summary>
    public static readonly TimeSpan Break = TimeSpan.FromMinutes(5);

    /// <summary>Counts one delivered dictation.</summary>
    /// <returns>The new counts, and whether the card may show after this dictation.</returns>
    public static (StarCardProgress Progress, bool MayShow) Count(
        StarCardProgress progress,
        int words,
        DateTimeOffset startedAt,
        DateTimeOffset completedAt,
        TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(progress);
        ArgumentNullException.ThrowIfNull(zone);
        var last = progress.LastCompletedAt;
        var sameDay = last is { } previous &&
            TimeZoneInfo.ConvertTime(previous, zone).Date == TimeZoneInfo.ConvertTime(completedAt, zone).Date;
        var next = progress with
        {
            Dictations = progress.Dictations + 1,
            Words = progress.Words + Math.Max(0, words),
            Days = sameDay ? progress.Days : progress.Days + 1,
            LastCompletedAt = completedAt,
        };

        if (next.Dictations < DictationsNeeded)
        {
            return (next, false);
        }

        if (next.IsCurrentUser)
        {
            return (next, true);
        }

        var hadBreak = last is not { } before || startedAt - before >= Break;
        return (next, next.Days >= DaysNeeded && hadBreak);
    }
}
