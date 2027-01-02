using System.Globalization;
using System.Text;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Speakers;

namespace EnviousWispr.Core.NoteApps;

/// <summary>Somebody else in a meeting, as far as it is known. Neither: a voice was heard and nothing says whose.</summary>
public sealed record NotePerson(string? Name, string? Number = null);

public enum NoteClientMatchKind
{
    /// <summary>No saved client was in the meeting, or nothing says who was.</summary>
    NoClient,
    OneClient,

    /// <summary>One client, and somebody who is not known to belong to them.</summary>
    ClientAndOthers,
    SeveralClients,
}

/// <summary>Which saved client a meeting was with. Pure: it reads only what it is given. Ref: #842.</summary>
/// <param name="Client">The one client that was found, also when others were there.</param>
/// <param name="OfferName">
/// The full name of the only other person, when they are not a client yet: the one the person can be offered to save.
/// </param>
/// <param name="OfferNumber">Their phone number, when it is known.</param>
public sealed record NoteClientMatch(
    NoteClientMatchKind Kind, NoteClient? Client = null, string? OfferName = null, string? OfferNumber = null)
{
    private static readonly HashSet<string> InterviewWords = new(
        new[] { "Interview", "Vorstellungsgespräch", "Bewerbungsgespräch", "Entretien", "Entrevista" }.Select(Folded),
        StringComparer.Ordinal);

    /// <summary>
    /// Everybody but the user that the meeting names: its callers, the call page, and the names typed for its voices.
    /// One caller known by a number and one name typed for a voice are the same person.
    /// </summary>
    /// <param name="ownNames">What the user is called; the call page can show them too.</param>
    public static IReadOnlyList<NotePerson> People(
        MeetingRecord record, IReadOnlyList<string>? callPageNames, IReadOnlyList<string> ownNames)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(ownNames);
        var typed = record.SpeakerNames ?? new Dictionary<int, string>();
        var others = typed.Where(name => name.Key != MeetingSpeakerLabel.You).Select(name => name.Value).ToArray();
        var own = ownNames.Append(typed.GetValueOrDefault(MeetingSpeakerLabel.You)).Select(Plain).ToArray();
        var people = (record.CallParties ?? []).Select(party => new NotePerson(party.Name, party.Number))
            .Concat((callPageNames ?? [])
                .Concat(others)
                .Concat(record.UnplacedSpeakerNames ?? [])
                .Select(name => new NotePerson(name)));
        var found = new List<NotePerson>();
        foreach (var person in people)
        {
            var name = Plain(person.Name);
            var number = Digits(person.Number);
            if (MeetingCallerFormatter.LooksLikePhoneNumber(name))
            {
                (name, number) = (string.Empty, number.Length > 0 ? number : Digits(name));
            }

            var isNew = name.Length > 0
                ? !own.Contains(name, StringComparer.OrdinalIgnoreCase) &&
                    !found.Any(known => string.Equals(known.Name, name, StringComparison.OrdinalIgnoreCase) &&
                        (number.Length == 0 || known.Number == number))
                : number.Length > 0 && !found.Any(known => known.Number == number);
            if (isNew)
            {
                found.Add(new(name.Length > 0 ? name : null, number.Length > 0 ? number : null));
            }
        }

        // A caller with a full name of their own can be somebody else than the one typed. So can a name that the call
        // itself lists as another caller: then two people were on the call.
        var known = found is [{ Number: { } callerNumber } caller, { Name: { } voice, Number: null }] &&
            (caller.Name is null || !IsFullName(caller.Name)) &&
            others.Select(Plain).Contains(voice, StringComparer.OrdinalIgnoreCase) &&
            !(record.CallParties ?? []).Select(party => Plain(party.Name)).Contains(voice, StringComparer.OrdinalIgnoreCase)
                ? [new(voice, callerNumber)]
                : found;
        return HasUnknownVoice(record, callPageNames, own) ? [.. known, new(null)] : known;
    }

    // Only the names typed for the voices say who was there, and one voice has none. The side that was told apart can
    // be the microphone's: then one of its voices is the user's own.
    private static bool HasUnknownVoice(MeetingRecord record, IReadOnlyList<string>? callPageNames, string[] own)
    {
        if (callPageNames is { Count: > 0 } || record.CallParties is { Count: > 0 })
        {
            return false;
        }

        var heard = record.Turns.Where(turn => turn.Voice is > SpeakerTurn.Both).ToArray();
        string TypedFor(int voice) => Plain(record.SpeakerNames?.GetValueOrDefault(voice));
        var unnamed = heard.Select(turn => turn.Voice!.Value).Distinct().Count(voice => TypedFor(voice).Length == 0);
        var userIsUnnamed = heard.Any(turn => turn.Track == MeetingTrackKind.Microphone) &&
            !heard.Any(turn => own.Contains(TypedFor(turn.Voice!.Value), StringComparer.OrdinalIgnoreCase) &&
                TypedFor(turn.Voice!.Value).Length > 0);
        return unnamed > (userIsUnnamed ? 1 : 0);
    }

    /// <summary>
    /// A phone number is matched before a name, and a name only when it has two words or more. Everybody else has to
    /// belong to the same client.
    /// </summary>
    public static NoteClientMatch Of(IReadOnlyList<NotePerson> people, IReadOnlyList<NoteClient> clients)
    {
        ArgumentNullException.ThrowIfNull(people);
        ArgumentNullException.ThrowIfNull(clients);
        var matched = people.SelectMany(person => ClientsOf(person, clients)).DistinctBy(client => client.Id).ToArray();
        if (matched.Length > 1)
        {
            return new(NoteClientMatchKind.SeveralClients);
        }

        if (matched is [var client])
        {
            return new(
                people.All(person => Belongs(person, client)) ? NoteClientMatchKind.OneClient : NoteClientMatchKind.ClientAndOthers,
                client);
        }

        return people.Where(person => person != new NotePerson(null)).ToArray() is [{ Name: { } name } only] && IsFullName(name)
            ? new(NoteClientMatchKind.NoClient, OfferName: name, OfferNumber: only.Number)
            : new(NoteClientMatchKind.NoClient);
    }

    /// <summary>The title has one of the words for a job interview, as a whole word, in a language the app has.</summary>
    public static bool IsInterview(string? title)
    {
        var folded = Folded(title ?? string.Empty);
        return folded.Split(folded.Where(character => !char.IsLetterOrDigit(character)).Distinct().ToArray())
            .Any(InterviewWords.Contains);
    }

    /// <summary>A number as it is compared: its digits, without the 1 in front of a North American one.</summary>
    public static string Digits(string? number)
    {
        var digits = MeetingCallerFormatter.ExtractDigits(number);
        return digits.Length == 11 && digits[0] == '1' ? digits[1..] : digits;
    }

    /// <summary>A name as it is compared and kept: no hidden marks, one space between words.</summary>
    public static string Plain(string? name) => MeetingCallerFormatter.CleanLabel(name) ?? string.Empty;

    public static bool IsFullName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return name.Split(' ').Count(word => word.Any(char.IsLetter)) >= 2;
    }

    private static IEnumerable<NoteClient> ClientsOf(NotePerson person, IReadOnlyList<NoteClient> clients)
    {
        var byNumber = clients.Where(client => HasNumber(client, person)).ToArray();
        return byNumber.Length > 0 ? byNumber
            : person.Name is { } name && IsFullName(name) ? clients.Where(client => HasName(client, name))
            : [];
    }

    private static bool Belongs(NotePerson person, NoteClient client) =>
        HasNumber(client, person) || (person.Name is { } name && HasName(client, name));

    private static bool HasNumber(NoteClient client, NotePerson person) =>
        person.Number is { Length: > 0 } number && client.Numbers.Any(saved => Digits(saved) == number);

    private static bool HasName(NoteClient client, string name) =>
        client.Names.Any(saved => string.Equals(Plain(saved), name, StringComparison.OrdinalIgnoreCase));

    private static string Folded(string text) => string.Concat(text.Normalize(NormalizationForm.FormD)
        .Where(character => CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark))
        .ToUpperInvariant();
}
