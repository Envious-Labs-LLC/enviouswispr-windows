using System.Globalization;
using System.Text;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Presentation;

public enum StartWordRejectionReason
{
    NotOneToken,
    InvalidCharacters,
    TooShort,
    TooLong,
    CollidesWithCommand,
    UnsupportedLanguage,
}

/// <summary>
/// UI-agnostic editing state behind the Spoken Punctuation Configure dialog (#4216, macOS
/// <c>SpokenPunctuationStartWordEditor</c> + <c>SpokenPunctuationCopy</c>).
/// </summary>
public sealed class SpokenPunctuationEditorPresentation
{
    public const string DialogTitle = "Spoken punctuation";
    public const string DialogSubtitle = "Choose how spoken commands turn into marks.";
    public const string DoneLabel = "Done";
    public const string StartWordTitle = "Start word";
    public const string StartWordShort = "The word you say before a mark.";
    public const string StartWordHelp =
        "Say your start word and then the mark. The start word tells a command from an ordinary word. Pick a word you would not say in a normal sentence. Leave the field blank to use command words on their own. You can set a different word for each language.";
    public const string NoStartWordPlaceholder = "No start word";
    public const string NoStartWordWarningText =
        "Leaving this blank means no start word. Command words become marks wherever you say them, even inside a normal sentence.";
    public const string LanguagePickerLabel = "Start word for";
    public const string PickerIsNotDictationLanguage =
        "This only picks which start word you edit. It does not change your dictation language.";
    public const string SaveWordLabel = "Save word";
    public const string ResetWordLabel = "Reset";
    public const string PeriodWordTitle = "English: say \"period\" for a dot";
    public const string PeriodWordDescription =
        "Turn off to keep \"period\" as a normal word. \"Full stop\" still makes a dot.";

    private readonly Dictionary<string, string> _overrides;

    public SpokenPunctuationEditorPresentation(
        IReadOnlyDictionary<string, string>? initialOverrides,
        bool englishPeriodWordEnabled,
        string? initialDictationLanguage)
    {
        _overrides = new Dictionary<string, string>(StringComparer.Ordinal);
        if (SpokenPunctuationRules.NormalizeStartWordOverrides(initialOverrides) is { } normalized)
        {
            foreach (var (key, value) in normalized)
            {
                _overrides[key] = value;
            }
        }

        EnglishPeriodWordEnabled = englishPeriodWordEnabled;
        Language = InitialLanguage(initialDictationLanguage);
        Draft = EffectiveWord;
    }

    public static IReadOnlyList<string> Languages => SpokenPunctuationRules.StartWordLanguages;

    public string Language { get; private set; }

    public string Draft { get; private set; }

    public StartWordRejectionReason? Rejection { get; private set; }

    public string? RejectionMessage => Rejection is { } reason ? FormatRejection(reason) : null;

    public bool EnglishPeriodWordEnabled { get; private set; }

    public string EffectiveWord =>
        SpokenPunctuationRules.EffectiveStartWord(Language, _overrides);

    public bool HasNoStartWord => string.IsNullOrEmpty(EffectiveWord);

    public bool ShowsNoStartWordWarning =>
        HasNoStartWord || string.IsNullOrWhiteSpace(Draft);

    public bool HasUnsavedDraft => !string.Equals(Draft, EffectiveWord, StringComparison.Ordinal);

    public bool IsCustomised => _overrides.ContainsKey(Language);

    public bool CanReset => IsCustomised || HasUnsavedDraft || Rejection is not null;

    public IReadOnlyDictionary<string, string>? CurrentOverrides =>
        SpokenPunctuationRules.NormalizeStartWordOverrides(_overrides);

    public string? ExampleCommand
    {
        get
        {
            var rules = SpokenPunctuationRules.ActiveStartWordRules(Language, EnglishPeriodWordEnabled);
            var periodRule = rules?.FirstOrDefault(static r => r.Command == SpokenPunctuationCommand.Period);
            var form = periodRule?.SpokenForms is { Count: > 0 } ? periodRule.SpokenForms[0] : null;
            if (string.IsNullOrEmpty(form))
            {
                return null;
            }

            return string.IsNullOrEmpty(EffectiveWord)
                ? form
                : $"{EffectiveWord} {form}";
        }
    }

    public string? ExampleLine =>
        ExampleCommand is { } command ? $"Say \"{command}\" to insert a period." : null;

    public string StartWordFor(string code) =>
        SpokenPunctuationRules.EffectiveStartWord(code, _overrides);

    public static string InitialLanguage(string? dictationLanguage)
    {
        if (SpokenPunctuationRules.BaseCode(dictationLanguage) is { } baseCode &&
            Languages.Contains(baseCode, StringComparer.Ordinal))
        {
            return baseCode;
        }

        return "en";
    }

    public static string DisplayLanguageName(string code)
    {
        try
        {
            var englishName = CultureInfo.GetCultureInfo(code).EnglishName;
            return string.IsNullOrWhiteSpace(englishName) ? code : englishName;
        }
        catch (CultureNotFoundException)
        {
            return code;
        }
    }

    public void UserEdited(string? text)
    {
        Draft = text ?? string.Empty;
        Rejection = null;
    }

    public void SetEnglishPeriodWordEnabled(bool enabled) =>
        EnglishPeriodWordEnabled = enabled;

    public bool CommitDraft()
    {
        if (!HasUnsavedDraft)
        {
            return Rejection is null;
        }

        var (accepted, reason) = TryStoreStartWord(Language, Draft);
        Rejection = reason;
        Draft = EffectiveWord;
        return accepted;
    }

    public void SelectLanguage(string newCode)
    {
        if (SpokenPunctuationRules.BaseCode(newCode) is not { } normalized ||
            !Languages.Contains(normalized, StringComparer.Ordinal) ||
            string.Equals(normalized, Language, StringComparison.Ordinal))
        {
            return;
        }

        CommitDraft();
        Language = normalized;
        Draft = EffectiveWord;
        Rejection = null;
    }

    public void Reset()
    {
        _overrides.Remove(Language);
        Draft = EffectiveWord;
        Rejection = null;
    }

    public bool SettleForClosing()
    {
        if (!HasUnsavedDraft)
        {
            return true;
        }

        CommitDraft();
        return Rejection is null;
    }

    public static string FormatRejection(StartWordRejectionReason reason) => reason switch
    {
        StartWordRejectionReason.NotOneToken =>
            "Use one word, with no spaces. The last start word was kept.",
        StartWordRejectionReason.InvalidCharacters =>
            "Use letters only. The last start word was kept.",
        StartWordRejectionReason.TooShort =>
            "Use at least 2 letters. The last start word was kept.",
        StartWordRejectionReason.TooLong =>
            "Use at most 20 letters. The last start word was kept.",
        StartWordRejectionReason.CollidesWithCommand =>
            "That word is already a command word. The last start word was kept.",
        _ => "This language has no start word. Nothing was changed.",
    };

    private (bool Accepted, StartWordRejectionReason? Reason) TryStoreStartWord(string languageCode, string raw)
    {
        if (SpokenPunctuationRules.BaseCode(languageCode) is not { } code ||
            SpokenPunctuationRules.StartWordFormsFor(code) is not { } spokenForms)
        {
            return (false, StartWordRejectionReason.UnsupportedLanguage);
        }

        var trimmed = raw.Trim();
        if (trimmed.Length == 0)
        {
            var defaultWord = SpokenPunctuationRules.StartWordDefaultFor(code) ?? string.Empty;
            if (string.IsNullOrEmpty(defaultWord))
            {
                _overrides.Remove(code);
            }
            else
            {
                _overrides[code] = string.Empty;
            }

            return (true, null);
        }

        var normalized = trimmed.Normalize(NormalizationForm.FormC);
        if (!SpokenPunctuationRules.TryValidateStartWord(normalized, code, spokenForms, out var validated))
        {
            return (false, DiagnoseInvalidStartWord(normalized, code, spokenForms));
        }

        var shippedDefault = SpokenPunctuationRules.StartWordDefaultFor(code) ?? string.Empty;
        if (string.Equals(validated, shippedDefault, StringComparison.Ordinal))
        {
            _overrides.Remove(code);
        }
        else
        {
            _overrides[code] = validated;
        }

        return (true, null);
    }

    private static StartWordRejectionReason DiagnoseInvalidStartWord(
        string normalized,
        string code,
        IReadOnlyList<string> spokenForms)
    {
        var runes = normalized.EnumerateRunes().ToArray();
        if (runes.Any(Rune.IsWhiteSpace))
        {
            return StartWordRejectionReason.NotOneToken;
        }

        if (runes.Length < 2)
        {
            return StartWordRejectionReason.TooShort;
        }

        if (runes.Length > 20)
        {
            return StartWordRejectionReason.TooLong;
        }

        for (var i = 0; i < runes.Length; i++)
        {
            var rune = runes[i];
            if (Rune.IsLetter(rune))
            {
                continue;
            }

            var ch = rune.Value;
            if ((ch == '\'' || ch == '-') && i > 0 && i < runes.Length - 1 && Rune.IsLetter(runes[i - 1]))
            {
                continue;
            }

            return StartWordRejectionReason.InvalidCharacters;
        }

        var culture = CultureInfo.GetCultureInfo(code);
        var folded = normalized.ToLower(culture);
        foreach (var form in spokenForms)
        {
            var normalizedForm = form.Normalize(NormalizationForm.FormC).ToLower(culture);
            var formTokens = normalizedForm.Split([' ', '\t', '\u00A0', '-'], StringSplitOptions.RemoveEmptyEntries);
            if (normalizedForm == folded ||
                (formTokens.Length > 0 && formTokens[0] == folded))
            {
                return StartWordRejectionReason.CollidesWithCommand;
            }
        }

        return StartWordRejectionReason.InvalidCharacters;
    }
}
