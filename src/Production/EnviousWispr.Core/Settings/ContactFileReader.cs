using EnviousWispr.Core.Localization;
using System.Text;

namespace EnviousWispr.Core.Settings;

/// <summary>The two name parts one contact card or row carries. Nothing else of the contact is kept.</summary>
public sealed record ContactName(string Given, string Family);

/// <summary>Why a contacts file could not be read.</summary>
public enum ContactFileFailure
{
    Unreadable,
    TooLarge,
}

/// <summary>Why a contacts file could not be read; the message is the sentence the person reads.</summary>
public sealed class ContactFileException : Exception
{
    public ContactFileException(ContactFileFailure failure)
        : base(failure == ContactFileFailure.TooLarge ? ContactFileReader.TooLargeMessage : ContactFileReader.UnreadableMessage)
    {
        Failure = failure;
    }

    public ContactFileFailure Failure { get; }
}

/// <summary>
/// Reads the names out of a contacts file the person chose: a vCard (2.1, 3.0, 4.0) or a CSV with English
/// name headings, as Google Contacts and Outlook write them. The Mac reads the live address book
/// (CNContactStoreProvider) and takes given and family name only; this takes the same two.
/// </summary>
/// <remarks>
/// TEXT IS UTF-8 WHEN IT IS VALID UTF-8, ELSE THE PC'S OWN CODE PAGE. Classic Outlook writes CSV in the
/// PC's code page and vCard 2.1 with a CHARSET, so reading UTF-8 alone breaks "Jürgen". A vCard value
/// with a CHARSET is read in it.
/// </remarks>
public static class ContactFileReader
{
    /// <summary>A vCard export with photos inside is large; a names list past this is not a contacts file.</summary>
    public const int MaximumBytes = 64 * 1024 * 1024;

    public static string UnreadableMessage => Loc.T("This file could not be read.");

    public static string TooLargeMessage => Loc.T("This file is too big to read.");

    private static readonly string[] GivenHeadings = ["first name", "given name"];

    private static readonly string[] FamilyHeadings = ["last name", "family name"];

    static ContactFileReader() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>Every name in the file, in the file's order. Empty when the file holds no names.</summary>
    /// <param name="bytes">The whole file; the caller has bounded the read by <see cref="MaximumBytes"/>.</param>
    /// <param name="pcCodePage">The code page for text that is not UTF-8; the PC's own when null.</param>
    /// <exception cref="ContactFileException">The file is too large or cannot be read as a contacts file.</exception>
    public static IReadOnlyList<ContactName> Read(byte[] bytes, Encoding? pcCodePage = null)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length > MaximumBytes)
        {
            throw new ContactFileException(ContactFileFailure.TooLarge);
        }

        var fallback = pcCodePage ?? Encoding.GetEncoding(0);
        bytes = FromUtf16(bytes);
        var skip = bytes is [0xEF, 0xBB, 0xBF, ..] ? 3 : 0;
        if (Array.IndexOf(bytes, (byte)0, skip) >= 0)
        {
            throw new ContactFileException(ContactFileFailure.Unreadable);
        }

        // Latin-1 keeps every byte as one char, so a vCard value can be decoded by its own charset later.
        var raw = Encoding.Latin1.GetString(bytes, skip, bytes.Length - skip);
        return raw.TrimStart().StartsWith("BEGIN:VCARD", StringComparison.OrdinalIgnoreCase)
            ? ReadVCards(raw, fallback)
            : ReadCsv(Decode(bytes, skip, bytes.Length - skip, fallback));
    }

    private static byte[] FromUtf16(byte[] bytes) => bytes switch
    {
        [0xFF, 0xFE, ..] => Encoding.UTF8.GetBytes(Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2)),
        [0xFE, 0xFF, ..] => Encoding.UTF8.GetBytes(Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2)),
        _ => bytes,
    };

    private static string Decode(byte[] bytes, int index, int count, Encoding fallback)
    {
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes, index, count);
        }
        catch (DecoderFallbackException)
        {
            return fallback.GetString(bytes, index, count);
        }
    }

    private static List<ContactName> ReadCsv(string text)
    {
        var headerEnd = text.AsSpan().IndexOfAny('\r', '\n');
        var header = headerEnd < 0 ? text : text[..headerEnd];
        var delimiter = header.Count(c => c == ';') > header.Count(c => c == ',') ? ';' : header.Contains('\t') && !header.Contains(',') ? '\t' : ',';
        var names = new List<ContactName>();
        var given = -1;
        var family = -1;
        var first = true;
        try
        {
            foreach (var (fields, _) in SnippetCsvParser.Scan(text, delimiter))
            {
                if (first)
                {
                    first = false;
                    given = IndexOfHeading(fields, GivenHeadings);
                    family = IndexOfHeading(fields, FamilyHeadings);
                    if (given < 0 && family < 0)
                    {
                        return names;
                    }

                    continue;
                }

                var givenName = given >= 0 && given < fields.Count ? fields[given].Trim() : string.Empty;
                var familyName = family >= 0 && family < fields.Count ? fields[family].Trim() : string.Empty;
                if (givenName.Length > 0 || familyName.Length > 0)
                {
                    names.Add(new ContactName(givenName, familyName));
                }
            }
        }
        catch (SnippetImportException)
        {
            throw new ContactFileException(ContactFileFailure.Unreadable);
        }

        return names;
    }

    private static int IndexOfHeading(IReadOnlyList<string> fields, string[] headings)
    {
        for (var i = 0; i < fields.Count; i++)
        {
            if (headings.Contains(fields[i].Trim(), StringComparer.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private static List<ContactName> ReadVCards(string raw, Encoding fallback)
    {
        var names = new List<ContactName>();
        string? n = null;
        string? fn = null;
        string? org = null;
        var skipCard = false;
        foreach (var line in Unfold(raw))
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon < 0)
            {
                continue;
            }

            var parts = line[..colon].Split(';');
            var property = parts[0][(parts[0].IndexOf('.', StringComparison.Ordinal) + 1)..].Trim().ToUpperInvariant();
            var value = line[(colon + 1)..];
            switch (property)
            {
                case "BEGIN":
                    n = fn = org = null;
                    skipCard = false;
                    break;
                case "KIND" or "X-ADDRESSBOOKSERVER-KIND":
                    skipCard = value.Trim().Equals("org", StringComparison.OrdinalIgnoreCase) ||
                        value.Trim().Equals("group", StringComparison.OrdinalIgnoreCase);
                    break;
                case "N":
                    n = Value(parts, value, fallback);
                    break;
                case "FN":
                    fn = Value(parts, value, fallback);
                    break;
                case "ORG":
                    org = Value(parts, value, fallback);
                    break;
                case "END":
                    if (!skipCard && CardName(n, fn, org) is { } name)
                    {
                        names.Add(name);
                    }

                    n = fn = org = null;
                    break;
            }
        }

        return names;
    }

    /// <summary>Joins folded lines: a leading space or tab (3.0 and 4.0), and a quoted-printable "=" soft break (2.1).</summary>
    private static IEnumerable<string> Unfold(string raw)
    {
        var current = new StringBuilder();
        foreach (var piece in raw.Split('\n'))
        {
            var line = piece.TrimEnd('\r');
            var softBreak = current.Length > 0 && current[^1] == '=' && IsQuotedPrintable(current);
            if (softBreak)
            {
                current.Length--;
                current.Append(line);
            }
            else if (current.Length > 0 && line.Length > 0 && line[0] is ' ' or '\t')
            {
                current.Append(line, 1, line.Length - 1);
            }
            else
            {
                if (current.Length > 0)
                {
                    yield return current.ToString();
                }

                current.Clear();
                current.Append(line);
            }
        }

        if (current.Length > 0)
        {
            yield return current.ToString();
        }
    }

    private static bool IsQuotedPrintable(StringBuilder line)
    {
        var text = line.ToString();
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        return colon > 0 && text[..colon].Contains("QUOTED-PRINTABLE", StringComparison.OrdinalIgnoreCase);
    }

    private static string Value(string[] parts, string value, Encoding fallback)
    {
        var quotedPrintable = false;
        Encoding? charset = null;
        foreach (var part in parts.Skip(1))
        {
            var equals = part.IndexOf('=', StringComparison.Ordinal);
            var key = equals < 0 ? "ENCODING" : part[..equals].Trim();
            var option = part[(equals + 1)..].Trim().Trim('"');
            if (key.Equals("ENCODING", StringComparison.OrdinalIgnoreCase))
            {
                quotedPrintable |= option.Equals("QUOTED-PRINTABLE", StringComparison.OrdinalIgnoreCase);
            }
            else if (key.Equals("CHARSET", StringComparison.OrdinalIgnoreCase))
            {
                charset = CharsetNamed(option);
            }
        }

        var bytes = quotedPrintable ? FromQuotedPrintable(value) : Encoding.Latin1.GetBytes(value);
        return charset is null ? Decode(bytes, 0, bytes.Length, fallback) : charset.GetString(bytes);
    }

    private static Encoding? CharsetNamed(string name)
    {
        try
        {
            return Encoding.GetEncoding(name);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static byte[] FromQuotedPrintable(string value)
    {
        var bytes = new List<byte>(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '=' && i + 2 < value.Length && Uri.IsHexDigit(value[i + 1]) && Uri.IsHexDigit(value[i + 2]))
            {
                bytes.Add(Convert.ToByte(value.Substring(i + 1, 2), 16));
                i += 2;
            }
            else
            {
                bytes.Add((byte)value[i]);
            }
        }

        return [.. bytes];
    }

    /// <summary>The given and family name of one card: from N, else from FN unless FN is only the company's name.</summary>
    private static ContactName? CardName(string? n, string? fn, string? org)
    {
        if (n is not null)
        {
            var fields = SplitUnescaped(n);
            var family = fields.Count > 0 ? fields[0].Trim() : string.Empty;
            var given = fields.Count > 1 ? fields[1].Trim() : string.Empty;
            if (given.Length > 0 || family.Length > 0)
            {
                return new ContactName(given, family);
            }
        }

        var full = fn is null ? string.Empty : string.Join(' ', SplitUnescaped(fn)).Trim();
        var company = org is null ? string.Empty : SplitUnescaped(org).FirstOrDefault()?.Trim() ?? string.Empty;
        if (full.Length == 0 || full.Equals(company, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var space = full.IndexOf(' ', StringComparison.Ordinal);
        return space < 0
            ? new ContactName(full, string.Empty)
            : new ContactName(full[..space], full[(space + 1)..].Trim());
    }

    /// <summary>Splits on a ";" that is not escaped, and undoes the escapes.</summary>
    private static List<string> SplitUnescaped(string value)
    {
        var fields = new List<string>();
        var field = new StringBuilder();
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length)
            {
                var next = value[++i];
                field.Append(next is 'n' or 'N' ? ' ' : next);
            }
            else if (value[i] == ';')
            {
                fields.Add(field.ToString());
                field.Clear();
            }
            else
            {
                field.Append(value[i]);
            }
        }

        fields.Add(field.ToString());
        return fields;
    }
}
