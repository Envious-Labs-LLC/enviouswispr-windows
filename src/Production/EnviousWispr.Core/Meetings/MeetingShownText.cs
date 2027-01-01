using System.Text.RegularExpressions;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Settings;
using EnviousWispr.Core.Speakers;

namespace EnviousWispr.Core.Meetings;

/// <summary>
/// What the app itself writes about a meeting, its line labels, the sentence in place of a missing transcript and the
/// name it gave a call, as a person reads it in the app's language. What is stored, and what a summary is written from, stays English.
/// </summary>
public static partial class MeetingShownText
{
    /// <summary>What a line is headed with on screen and in a copy, note or export. A typed name stays as typed.</summary>
    public static string Speaker(MeetingTrackKind track, int? voice, IReadOnlyDictionary<int, string>? names)
    {
        var key = voice ?? (track == MeetingTrackKind.Microphone ? MeetingSpeakerLabel.You : (int?)null);
        if (key is { } number && number != SpeakerTurn.Both &&
            names is not null && names.TryGetValue(number, out var typed) && !string.IsNullOrWhiteSpace(typed))
        {
            return typed;
        }

        return voice switch
        {
            null => track == MeetingTrackKind.Microphone ? Loc.T("You") : Loc.T("Call audio"),
            SpeakerTurn.Both => Loc.T("Both"),
            { } heard => Loc.Format("Speaker {0}", heard),
        };
    }

    /// <summary>
    /// The name a meeting is shown by. One the app gave a detected call reads in the app's language; one a person
    /// typed reads as typed, even in the same words.
    /// </summary>
    public static string? Title(MeetingRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var title = record.Title;
        if (record.HasCustomTitle || title is null || !IsInTheAppsWords(record))
        {
            return title;
        }

        return MeetingCallerFormatter.IsAutoPartyTitle(record)
            ? Loc.Format("Call with {0}", title.Trim()[MeetingCallerFormatter.DefaultCallWithPrefix.Length..])
            : Loc.Format("{0} call", title[..^CallAppCatalog.DetectedCallTitle(string.Empty).Length]);
    }

    /// <summary>
    /// Whether a History search asks for words of a call's name as another language words it. A search has no record,
    /// so a typed name worded as the app words a call is found by both of its wordings.
    /// </summary>
    public static bool ShownNameContains(string? storedTitle, string query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (storedTitle is null || Loc.Language == LocCatalog.English.Language)
        {
            return false;
        }

        var shown = CallAppCatalog.IsDetectedCallTitle(storedTitle) || storedTitle == MeetingCallerFormatter.DefaultGoogleVoiceTitle
            ? Loc.Format("{0} call", storedTitle[..^CallAppCatalog.DetectedCallTitle(string.Empty).Length])
            : storedTitle.StartsWith(MeetingCallerFormatter.DefaultCallWithPrefix, StringComparison.Ordinal)
                ? Loc.Format("Call with {0}", storedTitle[MeetingCallerFormatter.DefaultCallWithPrefix.Length..])
                : null;
        return shown is not null && HistorySearch.Finds(shown, query);
    }

    /// <summary>True when the title is worded as the app words a call, whoever wrote it.</summary>
    public static bool IsInTheAppsWords(MeetingRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return CallAppCatalog.IsDetectedCallTitle(record.Title) ||
            record.Title == MeetingCallerFormatter.DefaultGoogleVoiceTitle ||
            MeetingCallerFormatter.IsAutoPartyTitle(record);
    }

    /// <summary>One of the app's own sentences stored where a transcript would be; other words come back unchanged.</summary>
    public static string Sentence(string stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        return stored switch
        {
            "The audio was deleted before it was transcribed." =>
                Loc.T("The audio was deleted before it was transcribed."),
            "No speech engine was downloaded. Download one in Settings, then use Transcribe again." =>
                Loc.T("No speech engine was downloaded. Download one in Settings, then use Transcribe again."),
            "No audio could be read from this recording." => Loc.T("No audio could be read from this recording."),
            "The transcript could not be made. Transcribe again to try once more." =>
                Loc.T("The transcript could not be made. Transcribe again to try once more."),
            "Transcribing meeting..." => Loc.T("Transcribing meeting..."),
            "No speech captured during meeting." => Loc.T("No speech captured during meeting."),
            _ => stored,
        };
    }

    /// <summary>
    /// The stored note about which engine transcribed a meeting (see <see cref="MeetingTranscriptEngineCatalog"/>);
    /// other words come back unchanged.
    /// </summary>
    public static string FallbackNote(string stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        if (FallbackSentence().Match(stored) is not { Success: true } note)
        {
            return stored;
        }

        var used = note.Groups["used"].Value;
        var asked = note.Groups["asked"].Value;
        if (note.Groups["language"] is { Success: true, Value: var english })
        {
            var code = LanguageCatalog.All.FirstOrDefault(entry => entry.EnglishName == english)?.Code;
            return Loc.Format("Used {0} because {1} does not support {2}.", used, asked, LanguageScreenNames.InSentence(code, english));
        }

        return note.Groups["missing"].Success
            ? Loc.Format("Used {0} because {1} is not installed on this PC.", used, asked)
            : Loc.Format("Used {0} because {1} was unavailable.", used, asked);
    }

    [GeneratedRegex(
        @"^Used (?<used>.+?) because (?<asked>.+?) (?:(?<missing>is not installed on this PC)|was unavailable|does not support (?<language>.+))\.$",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex FallbackSentence();
}
