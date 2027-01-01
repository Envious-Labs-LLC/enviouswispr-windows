using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Meetings;

namespace EnviousWispr.Presentation;

/// <summary>The name a meeting's History card shows.</summary>
public static class HistoryMeetingTitle
{
    /// <summary>The name the meeting has, or null while it has none.</summary>
    public static string? Stored(string? historyName) =>
        string.IsNullOrWhiteSpace(historyName) || historyName == MeetingRecord.UntitledHistoryName ? null : historyName;

    public static string Shown(string? historyName, DateTimeOffset createdAt)
    {
        var local = createdAt.ToLocalTime();
        return Stored(historyName)
            ?? Loc.Format("Meeting, {0} at {1}", local.ToString(DatePattern, Loc.Dates), local.ToString("t", Loc.Dates));
    }

    // English keeps its date. Another language takes Windows' own short date, whose order is the person's.
    private static string DatePattern => Loc.Language == LocCatalog.English.Language ? "MMM d, yyyy" : "d";
}

/// <summary>A name to write. Null <see cref="Title"/> puts the default name back.</summary>
public sealed record MeetingTitleSave(Guid MeetingId, string? Title);

/// <summary>
/// The one rename field open on a History card. It belongs to a MEETING, never to a card: the list hands its cards
/// from meeting to meeting while it scrolls, so what is typed can reach the meeting it was opened for or nothing.
/// </summary>
public sealed class MeetingTitleEdit
{
    private string _opened = string.Empty;

    public Guid? MeetingId { get; private set; }

    public string Draft { get; private set; } = string.Empty;

    public bool IsSaving { get; private set; }

    public bool IsFailed { get; private set; }

    public bool IsOpenFor(Guid meetingId) => MeetingId == meetingId;

    /// <summary>Opens the field. Returns what the field that was open still has to save.</summary>
    public MeetingTitleSave? Begin(Guid meetingId, string? storedTitle)
    {
        if (IsOpenFor(meetingId))
        {
            return null;
        }

        var left = Leave();
        Close();
        MeetingId = meetingId;
        Draft = _opened = storedTitle ?? string.Empty;
        return left;
    }

    public void Typed(Guid meetingId, string text)
    {
        if (IsOpenFor(meetingId) && !IsSaving)
        {
            Draft = text;
        }
    }

    /// <summary>Return and Try again. Returns the one write to make, if any.</summary>
    public MeetingTitleSave? Commit()
    {
        if (MeetingId is not { } id || IsSaving)
        {
            return null;
        }

        // Against the name the field opened with, so a name given meanwhile is not wiped by leaving the field.
        var typed = Draft.Trim();
        if (typed == _opened.Trim())
        {
            Close();
            return null;
        }

        IsSaving = true;
        IsFailed = false;
        return new(id, typed.Length == 0 ? null : typed);
    }

    /// <summary>The person went elsewhere. As <see cref="Commit"/>, but a failed name waits for Try again.</summary>
    public MeetingTitleSave? Leave() => IsFailed ? null : Commit();

    public void Cancel()
    {
        if (!IsSaving)
        {
            Close();
        }
    }

    /// <summary>A write's answer. True when the field it came from is still the open one.</summary>
    public bool Finish(Guid meetingId, bool saved)
    {
        if (!IsOpenFor(meetingId) || !IsSaving)
        {
            return false;
        }

        IsSaving = false;
        IsFailed = !saved;
        if (saved)
        {
            Close();
        }

        return true;
    }

    private void Close()
    {
        MeetingId = null;
        Draft = _opened = string.Empty;
        IsSaving = IsFailed = false;
    }
}
