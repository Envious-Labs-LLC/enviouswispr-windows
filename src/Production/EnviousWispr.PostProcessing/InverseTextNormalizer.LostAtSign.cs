using System.Text.RegularExpressions;

namespace EnviousWispr.PostProcessing;

/// <summary>
/// Puts back the "@" that the recogniser wrote as a dot or a hyphen ("juliemartin.gmail.com"), as in the macOS app
/// (`lostAtSignAddresses`). Runs after the rules that read an at-word, on every route. No at-word is left to say this
/// is an address, so something else must: a personal mail service, or an email cue right before it. Without one the
/// text stays: `mail.google.com` and `info.wiara.pl` are websites. Ref: #734.
/// </summary>
public static partial class InverseTextNormalizer
{
    // Host names of a mail service's own machines and pages, never a mailbox there.
    private static readonly HashSet<string> ServiceHostWords = WordSet("""
        www web webmail mail email mx smtp imap pop pop3 ftp api app login signin signup account accounts auth
        sso autodiscover autoconfig caldav carddav protection cdn static
        """);

    // Pages of a mail service, as a whole name only: "status.icloud.com" is a page, "jane.test" a mailbox.
    private static readonly HashSet<string> ServicePageNames = WordSet(
        "status account mobile outlook test staging dev-test");

    // The everyday mailbox names in the languages of the email cue, beside the English ones.
    private const string NeutralMailboxWordList = """
        contacto contato contatto contatti kontakt ventas vendas vendite ventes verkauf verkoop
        sprzedaż sprzedaz soporte suporte supporto atendimento atención atencion reservas reservations
        réservations prenotazioni reservierung reserveringen rezerwacje büro buero bureau oficina
        escritorio escritório ufficio biuro kantoor service accueil recepción recepcion receção
        rezeption receptie recepcja réception reception administración administracion amministrazione
        administration sekretariat secretaría secretaria segreteria secrétariat secretariat facturación
        facturacion facturation rechnung fatture facturen pedidos commandes ordini bestellung
        bestellingen zamówienia zamowienia hola bonjour hallo ciao empleo bewerbung
        """;

    // "Write to", or an email word with or without "is", right before the address, in Spanish, Portuguese, French,
    // Italian, German, Dutch and Polish. "The address is" is no cue: it names a website as often.
    private const string CueGap = @"(?:\s+[^\s.!?;:]+)";

    private const string NeutralEmailCuePattern =
        @"(?<![\p{L}\p{N}-])(?:" +
        @"(?:escr[ií]b|escrev|escrit|scriv|[ée]cri|mand|env[ií](?!ron)|envo[iy]|invi[ao])\p{L}*(?:-\p{L}+)*" +
        CueGap + @"{0,5}?\s+(?:a|al|ao|para|à|ad)" +
        @"|(?:schreib|schick|send|mail)\p{L}*" + CueGap + @"{0,5}?\s+an" +
        @"|(?:mail|schrij[fv]|stuur|stur)\p{L}*" + CueGap + @"{0,5}?\s+(?:naar|aan)" +
        @"|(?:(?:na|od)?pis|wyśl|wysł|wysył|prześl)\p{L}*" + CueGap + @"{0,5}?\s+(?:na|do)(?:\s+adres)?" +
        @"|[\p{L}'’-]*(?:mail|correo|courriel|mejl)[\p{L}-]*(?:" + CueGap + @"{0,4}?\s+(?:es|é|è|est|ist|is|to|jest|lautet))?" +
        @")\s*:?\s*\z";

    // "An ... schreiben": the verb stands after the address.
    private const string VerbAfterAddressPattern =
        @"\A(?:\s+[^\s.!?;:]+){0,3}?\s+(?:schreib|schick|send|mail|schrijv|stur)\p{L}*";

    // A word that makes the cue one for a website ("el correo dice que la web es").
    private const string WebsiteWordPattern =
        @"(?<!\p{L})(?:sit(?:e|es|io|o)|web\p{L}*|p[áa]gin\p{L}*|\p{L}*seite|page|stron\p{L}*|url|liens?|enlace|link)(?!\p{L})";

    // In bytes (RFC 5321). It also bounds the work: a token has one reading per dot and hyphen.
    private const int LongestAddress = 254;

    private enum MailService
    {
        None,

        // Every name before the host is a mailbox, except the service's own.
        MailOnly,

        // The host has news and shop pages too.
        Portal,
    }

    // One dot or hyphen of a host read as the sign.
    private readonly record struct LostAtReading(string Name, string Host, bool IsDot)
    {
        public bool IsOneWord => Name.IndexOfAny(['.', '-', '_']) < 0;
    }

    private static HashSet<string>? neutralMailboxWords;
    private static string[]? longAtWords;
    private static string? lostAtPattern;
    private static string? spokenLinkBeforePattern;

    private static HashSet<string> NeutralMailboxWords =>
        neutralMailboxWords ??= WordSet(NeutralMailboxWordList, MailboxNames);

    // At-words long enough to be seen inside another word, or inside a website name.
    private static string[] LongAtWords =>
        longAtWords ??= NeutralAddressWordPairs.Keys.Where(static word => word.Length > 2).ToArray();

    private static string LostAtPattern => lostAtPattern ??=
        $@"(?<![\p{{L}}\p{{M}}\p{{N}}_.@+/:'’\\=&?#%~-]){ULabel}(?:\.{ULabel}){{0,4}}\.(?:" +
        NeutralDottedTldAlt +
        @")(?![\p{L}\p{M}\p{N}_@-]|\.[\p{L}\p{N}])";

    private static string SpokenLinkBeforePattern => spokenLinkBeforePattern ??=
        $@"(?<![\p{{L}}\p{{N}}])(?:https?|slash|{NeutralSlashAllAlt}),?\s+\z";

    /// <param name="input">The text, after the rules that read an at-word.</param>
    /// <param name="english">The take is on the English route.</param>
    /// <param name="german">The take is on the German route, so "ü" in a mailbox is "ue".</param>
    /// <param name="words">The ordinary-word list. Without it a one-word name needs a cue or a first name.</param>
    internal static string LostAtSignAddresses(
        string input, bool english, bool german, Lazy<HashSet<string>?> words, IReadOnlySet<string> saved)
    {
        input = WriteSignGoneAddresses(input, english, saved);

        // A lost sign needs a website of at least two parts after it: most dictations have none.
        if (!Compiled(@"[\p{L}\p{M}\p{N}_][.-][\p{L}\p{M}\p{N}_-]*\.\p{L}", ignoreCase: false).IsMatch(input))
        {
            return input;
        }

        return Compiled(LostAtPattern, ignoreCase: true).Replace(
            input, match => ReadLostSign(input, match, english, german, words, saved) ?? match.Value);
    }

    internal static bool IsWebEnding(string label) => JoinedAddressEndings.Contains(label);

    /// <summary>Whether <paramref name="spelling"/>, whole, is <paramref name="address"/> in a form this file reads.</summary>
    internal static bool CanReadLostSign(string spelling, string address) =>
        IsWhole(spelling, SignGonePattern(address)) ||
        // A dot or hyphen is read only where the sign was: a spelling that differs elsewhere is not rewritten here.
        ((spelling.Equals(address.Replace('@', '.'), StringComparison.OrdinalIgnoreCase) ||
          spelling.Equals(address.Replace('@', '-'), StringComparison.OrdinalIgnoreCase)) &&
         IsWhole(spelling, LostAtPattern) &&
         !LongAtWords.Any(word => spelling.Contains(word, StringComparison.OrdinalIgnoreCase)));

    private static bool IsWhole(string spelling, string pattern) =>
        Compiled(pattern, ignoreCase: true).Match(spelling) is { Success: true, Index: 0 } match &&
        match.Length == spelling.Length;

    // The sign gone altogether ("luciaexample.com", "lucia example.com", "john smith example.com"). That reads as a
    // website or as plain words, so only a mail cue makes it the saved address. Ref: #748.
    private static string SignGonePattern(string address)
    {
        var at = address.IndexOf('@');
        var mailbox = string.Join("[ ._-]?", address[..at].Where(char.IsLetterOrDigit));
        return $@"(?<![\p{{L}}\p{{M}}\p{{N}}_.@+/:'’\\=&?#%~-]){mailbox} ?{Regex.Escape(address[(at + 1)..])}" +
            @"(?![\p{L}\p{M}\p{N}_@-]|\.[\p{L}\p{N}])";
    }

    private static string LettersOf(string value) => string.Concat(value.Where(char.IsLetterOrDigit));

    private static string WriteSignGoneAddresses(string input, bool english, IReadOnlySet<string> saved)
    {
        var written = saved.Count > 0 ? LettersOf(input) : string.Empty;
        foreach (var address in saved)
        {
            // Only an address whose letters are here gets a pattern: a large Dictionary must not build thousands.
            var text = input;
            if (!written.Contains(LettersOf(address), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            input = Compiled(SignGonePattern(address), ignoreCase: true).Replace(text, match =>
            {
                var end = match.Index + match.Length;
                var isCued = english
                    ? AddressCueStands(text, match.Index) && !FollowsWebsiteWord(text, match.Index)
                    : EmailCueStands(text, match.Index, end);
                var letters = LettersOf(match.Value);
                // Two saved addresses that both fit say nothing about which was meant.
                return isCued && !RefusesAroundHost(match.Value, text, end) &&
                    saved.Count(other => letters.Equals(LettersOf(other), StringComparison.OrdinalIgnoreCase) &&
                        IsWhole(match.Value, SignGonePattern(other))) == 1
                        ? address
                        : match.Value;
            });
        }

        return input;
    }

    // "The website address is ..." names a website. The other languages' cue reads this itself.
    private static bool FollowsWebsiteWord(string text, int start) =>
        Compiled(WebsiteWordPattern + @"(?:\s+address)?(?:\s+is)?\s*[:,-]?\s*\z", ignoreCase: true)
            .IsMatch(text[Math.Max(0, start - 40)..start]);

    private static string? ReadLostSign(
        string text, Match match, bool english, bool german, Lazy<HashSet<string>?> words, IReadOnlySet<string> saved)
    {
        var token = match.Value.ToLowerInvariant();
        if (System.Text.Encoding.UTF8.GetByteCount(token) > LongestAddress)
        {
            return null;
        }

        var readings = Enumerable.Range(0, token.Length)
            .Where(index => token[index] is '.' or '-')
            .Select(index => new LostAtReading(token[..index], token[(index + 1)..], token[index] == '.'))
            // A mail host holds no underscore.
            .Where(static reading => reading.Host.Contains('.') && !reading.Host.Contains('_'))
            .ToArray();
        var start = match.Index;
        if (readings.Length == 0 || RefusesAroundHost(token, text, start + match.Length) ||
            StartsAfterSpokenDot(text, start) || StartsAfterSpokenDash(text, start) || StartsInsideSpokenLink(text, start) ||
            FollowsLongAtWord(text, start) || LongAtWords.Any(word => token.Contains(word, StringComparison.Ordinal)))
        {
            return null;
        }

        var isSurname = FollowsFirstName(text, start);
        var isCued = english ? AddressCueStands(text, start) : EmailCueStands(text, start, start + match.Length);
        // Two saved addresses that both fit say nothing about which was meant, so the words stay.
        var known = saved.Count > 0 ? SavedReadings(readings, saved, isSurname, isCued, german) : [];
        if (known.Length > 0)
        {
            return known.Length == 1 ? known[0] : null;
        }

        var (reading, service) = readings
            .Select(static candidate => (candidate, MailServiceOf(candidate.Host)))
            .FirstOrDefault(static pair => pair.Item2 != MailService.None);

        var found = service != MailService.None
            ? (IsMailbox(reading, service, isCued, words) ? reading : (LostAtReading?)null)
            : isCued && !english ? CompanyReading(readings) : null;

        // The surname alone would be someone else's mailbox.
        return found is { } address && !(isSurname && address.IsOneWord)
            ? PlainLetters(address.Name, german) + "@" + address.Host
            : null;
    }

    // A saved address at any host, unless its mailbox is an everyday word with no cue: `support.example.com` is a
    // website too.
    private static string[] SavedReadings(
        LostAtReading[] readings, IReadOnlySet<string> saved, bool isSurname, bool isCued, bool german)
    {
        var fitting = new List<string>();
        foreach (var reading in readings.Where(reading => !(isSurname && reading.IsOneWord)))
        {
            string[] spellings =
            [
                reading.Name + "@" + reading.Host,
                PlainLetters(reading.Name, german) + "@" + reading.Host,
                PlainLetters(reading.Name, german: false) + "@" + PlainLetters(reading.Host, german: false),
            ];
            var isEverydayWord = NeutralMailboxWords.Contains(reading.Name) || ServiceHostWords.Contains(reading.Name) ||
                (ServicePageNames.Contains(reading.Name) && MailServiceOf(reading.Host) != MailService.None);
            if (isCued || !isEverydayWord)
            {
                fitting.AddRange(spellings.Where(saved.Contains));
            }
        }

        return fitting.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static MailService MailServiceOf(string host)
    {
        var labels = host.Split('.');
        var isNational = labels.Length == 2 || (labels.Length == 3 && labels[1] is "co" or "com");
        return labels[0] switch
        {
            "gmail" or "googlemail" or "icloud" or "ymail" or "protonmail" =>
                host == labels[0] + ".com" ? MailService.MailOnly : MailService.None,
            "hotmail" or "outlook" => isNational ? MailService.MailOnly : MailService.None,
            "yahoo" or "live" or "gmx" => isNational ? MailService.Portal : MailService.None,
            // Recognisers write another service's name as `mail.com` when they lose the sign, so a name before it is
            // not proof.
            "mail" => MailService.None,
            _ => PersonalMailHosts.Contains(host) ? MailService.Portal : MailService.None,
        };
    }

    private static bool IsMailbox(LostAtReading reading, MailService service, bool isCued, Lazy<HashSet<string>?> words)
    {
        if (reading.Name.Split(['.', '-', '_'], StringSplitOptions.RemoveEmptyEntries).Any(ServiceHostWords.Contains) ||
            ServicePageNames.Contains(reading.Name) ||
            IsFileOrVersionName(reading.Name))
        {
            return false;
        }

        if (isCued || StartsWithFirstName(reading.Name))
        {
            return true;
        }

        // `calendar.` and `es.` are pages of the service.
        return service == MailService.MailOnly &&
            (!reading.IsOneWord ||
             (reading.Name.Length > 2 && !NeutralMailboxWords.Contains(reading.Name) &&
              words.Value is { } list && !OrdinaryEnglishWords.Contains(list, reading.Name)));
    }

    // Any other host, after a cue: an everyday mailbox, a name of two words, or a first name with a hyphen, before
    // the shortest host.
    private static LostAtReading? CompanyReading(LostAtReading[] readings)
    {
        var shortest = readings
            .Where(static reading =>
            {
                var labels = reading.Host.Split('.');
                return labels.Length == (TwoLabelEndings.Contains(string.Join('.', labels.TakeLast(2))) ? 3 : 2);
            })
            .ToArray();
        if (shortest.Length == 0)
        {
            return null;
        }

        // A dot before the host wins over a hyphen inside it.
        var reading = shortest.Any(static candidate => candidate.IsDot)
            ? shortest.First(static candidate => candidate.IsDot)
            : shortest[0];
        if (reading.Host == "mail.com")
        {
            return null;
        }

        if (NeutralMailboxWords.Contains(reading.Name))
        {
            return reading;
        }

        var nameWords = reading.Name.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (!StartsWithFirstName(reading.Name) || nameWords.Any(ServiceHostWords.Contains))
        {
            return null;
        }

        if (reading.IsDot)
        {
            return nameWords.Length == 2 ? reading : null;
        }

        // `marie-claire.fr` is one name.
        var next = reading.Host[..reading.Host.IndexOfAny(['.', '-'])];
        return reading.IsOneWord && !FirstNames.Contains(next) ? reading : null;
    }

    private static bool StartsWithFirstName(string name)
    {
        var first = string.Concat(name.TakeWhile(char.IsLetter));
        return FirstNames.Contains(first) || FirstNames.Contains(PlainLetters(first, german: false));
    }

    private static bool FollowsFirstName(string text, int start) =>
        WordBeforeStart(text, start) is { IsAfterPunctuation: false } word && char.IsUpper(word.Text[0]) &&
        FirstNames.Contains(word.Text);

    // The sign was heard, and an earlier rule refused it.
    private static bool FollowsLongAtWord(string text, int start) =>
        WordBeforeStart(text, start) is { } word && LongAtWords.Contains(word.Text, StringComparer.OrdinalIgnoreCase);

    // The website part of a spoken link that the link rules left as said.
    private static bool StartsInsideSpokenLink(string text, int start)
    {
        var lead = Math.Min(start, 24);
        return Compiled(SpokenLinkBeforePattern, ignoreCase: true).IsMatch(text.AsSpan(start - lead, lead));
    }

    private static bool EmailCueStands(string text, int start, int end)
    {
        var lead = Math.Min(start, 90);
        var before = text.Substring(start - lead, lead);
        if (Compiled(NeutralEmailCuePattern, ignoreCase: true).Match(before) is { Success: true } cue)
        {
            return !Compiled(WebsiteWordPattern, ignoreCase: true).IsMatch(cue.Value);
        }

        return Compiled(@"(?<!\p{L})(?:an|naar|aan)\s+\z", ignoreCase: true).IsMatch(before) &&
            Compiled(VerbAfterAddressPattern, ignoreCase: true)
                .IsMatch(text.AsSpan(end, Math.Min(60, text.Length - end)));
    }
}
