using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Learning;

namespace EnviousWispr.Core.Settings;

public static class AppSettingsValidator
{
    public const int MaximumCustomWords = 10_000;
    public const int MaximumSnippets = 1_000;
    public const int MaximumLearnMemoryEntries = 12_000;
    public const int MaximumSnippetKeywordLength = 64;

    /// <summary>The longest trigger the store keeps; the page's box and snippet import refuse longer.</summary>
    public const int MaximumSnippetTriggerLength = 128;

    /// <summary>The longest snippet text the store keeps; the page's box and snippet import refuse longer.</summary>
    public const int MaximumSnippetBodyLength = 10_000;

    public static AppError? Validate(AppSettings? settings, AppErrorStage stage)
    {
        if (settings is null ||
            settings.SchemaVersion != AppSettings.CurrentSchemaVersion ||
            settings.LaunchCount is < 0 or int.MaxValue ||
            (settings.PreferredMicrophoneId is not null &&
                (string.IsNullOrWhiteSpace(settings.PreferredMicrophoneId) ||
                 settings.PreferredMicrophoneId.Length > 2_048)) ||
            settings.Observability is null ||
            settings.Observability.DiagnosticRetentionDays
                is < RetentionDays.DiagnosticMinimum or > RetentionDays.DiagnosticMaximum ||
            !IsValidRecentLanguages(settings.RecentLanguages) ||
            !IsValidHeadsets(settings.FastBluetoothHeadsets) ||
            !IsValid(settings.Preferences) ||
            !IsValid(settings.UserData))
        {
            return new AppError(AppErrorCode.InvalidData, stage, CanRetry: false);
        }

        return null;
    }

    public static AppError? Validate(PortableProfile? profile, AppErrorStage stage)
    {
        if (profile is null ||
            profile.SchemaVersion != PortableProfile.CurrentSchemaVersion ||
            !IsValid(profile.Preferences) ||
            !IsValid(profile.UserData) ||
            !IsValid(profile.LearnMemory))
        {
            return new AppError(AppErrorCode.InvalidData, stage, CanRetry: false);
        }

        return null;
    }

    private static bool IsValidHeadsets(IReadOnlyDictionary<string, string>? headsets) =>
        headsets is null ||
        (headsets.Count <= AppSettings.MaximumFastBluetoothHeadsets &&
         headsets.All(headset =>
             !string.IsNullOrWhiteSpace(headset.Key) &&
             headset.Key.Length <= 2_048 &&
             headset.Value is not null &&
             headset.Value.Length <= AppSettings.MaximumHeadsetNameLength));

    private static bool IsValid(IReadOnlyDictionary<string, LearnMemoryEntry>? learnMemory)
    {
        if (learnMemory is null)
        {
            return true;
        }

        if (learnMemory.Count > MaximumLearnMemoryEntries)
        {
            return false;
        }

        foreach (var (key, entry) in learnMemory)
        {
            if (string.IsNullOrWhiteSpace(key) ||
                key.Length > 512 ||
                entry is null ||
                entry.JudgeRefusals < 0 ||
                entry.UserNos < 0 ||
                (entry.Display is not null &&
                 (entry.Display.Count != 2 ||
                  string.IsNullOrWhiteSpace(entry.Display[0]) ||
                  string.IsNullOrWhiteSpace(entry.Display[1]) ||
                  entry.Display[0].Length > 256 ||
                  entry.Display[1].Length > 256)))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsValid(UserPreferences? preferences) =>
        preferences is not null &&
        preferences.Dictation is not null &&
        preferences.Polish is not null &&
        (preferences.ScreenSkippedApps is null ||
            (preferences.ScreenSkippedApps.Count <= UserPreferences.MaximumScreenSkippedApps &&
             preferences.ScreenSkippedApps.All(app => !string.IsNullOrWhiteSpace(app) && app.Length <= 260))) &&
        preferences.History is not null &&
        Enum.IsDefined(preferences.Dictation.FinalEngine) &&
        LanguageCatalog.IsCanonicalStoredCode(preferences.Dictation.WhisperLanguage) &&
        Enum.IsDefined(preferences.Dictation.EnglishSpelling) &&
        Enum.IsDefined(preferences.Dictation.RecordingMode) &&
        Enum.IsDefined(preferences.Dictation.WarmMicrophonePolicy) &&
        SpokenPunctuationRules.AreStartWordOverridesValid(preferences.Dictation.SpokenPunctuationStartWords) &&
        HotkeyGestureParser.Parse(preferences.Dictation.PushToTalkGesture).Succeeded &&
        IsKeyboardShortcut(preferences.Dictation.CancelGesture) &&
        IsKeyboardShortcut(preferences.Dictation.QuickAddGesture) &&
        preferences.Dictation.PasteLastGesture is not null &&
        preferences.Dictation.CopyLastGesture is not null &&
        preferences.Dictation.RecordUnpolishedGesture is not null &&
        preferences.Dictation.RecordTranslateGesture is not null &&
        HotkeyGestureParser.ParseOneShot(preferences.Dictation.PasteLastGesture).Succeeded &&
        HotkeyGestureParser.ParseOneShot(preferences.Dictation.CopyLastGesture).Succeeded &&
        HotkeyGestureParser.ParseOptional(preferences.Dictation.RecordUnpolishedGesture).Succeeded &&
        HotkeyGestureParser.ParseOptional(preferences.Dictation.RecordTranslateGesture).Succeeded &&
        Dictation.TranslationTargetCatalog.IsSupported(preferences.Dictation.TranslationTargetLanguage) &&
        HasDistinctDictationGestures(preferences.Dictation) &&
        Enum.IsDefined(preferences.Polish.Provider) &&
        preferences.Polish.Provider != PolishProvider.EgM &&
        Enum.IsDefined(preferences.Polish.UnloadPolicy) &&
        Enum.IsDefined(preferences.Polish.OpenAiAuthMode) &&
        (preferences.Polish.ModelId is null ||
            (!string.IsNullOrWhiteSpace(preferences.Polish.ModelId) && preferences.Polish.ModelId.Length <= 256)) &&
        (preferences.Polish.OllamaEndpoint is null ||
            (!string.IsNullOrWhiteSpace(preferences.Polish.OllamaEndpoint) &&
             preferences.Polish.OllamaEndpoint.Length <= 2_048)) &&
        (preferences.Polish.EgOneModelId is null ||
            (!string.IsNullOrWhiteSpace(preferences.Polish.EgOneModelId) &&
             preferences.Polish.EgOneModelId.Length <= 256 &&
             Polish.EgOneModelCatalog.IsSize(preferences.Polish.EgOneModelId))) &&
        (preferences.Polish.S1Control is null || preferences.Polish.S1Control.IsDefined) &&
        // A stored threshold below the policy floor is not invalid - the policy clamps it up, so
        // rejecting the file here would reset every setting a user has over one number. Only a
        // value that cannot be a duration at all is rejected.
        double.IsFinite(preferences.Dictation.AutoStopSilenceSeconds) &&
        preferences.Dictation.AutoStopSilenceSeconds >= 0 &&
        preferences.History.RetentionDays
            is >= RetentionDays.HistoryMinimum and <= RetentionDays.HistoryMaximum &&
        Enum.IsDefined(preferences.Theme) &&
        Enum.IsDefined(preferences.OverlayPosition) &&
        Enum.IsDefined(preferences.PillDesignWithoutWords) &&
        preferences.PillDesignWithoutWords is not RecordingPillDesign.ReadingWell &&
        preferences.PillDesignWithWords is RecordingPillDesign.ReadingWell &&
        Enum.IsDefined(preferences.RecordingSoundPairing) &&
        Enum.IsDefined(preferences.LivePreviewEngine) &&
        Enum.IsDefined(preferences.PasteTargetMode) &&
        Enum.IsDefined(preferences.OtherAudioBehavior) &&
        Enum.IsDefined(preferences.RemoteDesktopPasteMode) &&
        IsValidMeetings(preferences.Meetings);

    private static bool IsValidMeetings(MeetingPreferences? meetings) =>
        meetings is null ||
        (Enum.IsDefined(meetings.SummaryProvider) &&
         Enum.IsDefined(meetings.CallDetectionMode) &&
         Enum.IsDefined(meetings.RecordingOverlayMode) &&
         (meetings.SummaryModelId is null ||
             (!string.IsNullOrWhiteSpace(meetings.SummaryModelId) && meetings.SummaryModelId.Length <= 256)) &&
         (meetings.SummaryOllamaEndpoint is null ||
             (!string.IsNullOrWhiteSpace(meetings.SummaryOllamaEndpoint) && meetings.SummaryOllamaEndpoint.Length <= 2_048)) &&
         (meetings.SummaryUserName is null || meetings.SummaryUserName.Length <= 128) &&
         (meetings.SummaryUserContext is null || meetings.SummaryUserContext.Length <= 256) &&
         MeetingTranscriptEngineCatalog.IsValidPreferenceEngineId(meetings.TranscriptEngineId) &&
         MeetingTranscriptEngineCatalog.IsValidPreferenceLanguageCode(meetings.TranscriptLanguageCode) &&
         (meetings.LiveWordsEngine is null || Enum.IsDefined(meetings.LiveWordsEngine.Value)) &&
         MeetingTranscriptEngineCatalog.IsValidPreferenceLanguageCode(meetings.LiveWordsLanguageCode) &&
         (meetings.CallAppsOff is null ||
             (meetings.CallAppsOff.Count <= CallAppCatalog.Switches.Count &&
              meetings.CallAppsOff.All(id => CallAppCatalog.Switches.Any(app => app.Id == id)))) &&
         (meetings.AddedCallApps is null ||
             (meetings.AddedCallApps.Count <= AddedCallApp.MaximumCount &&
              meetings.AddedCallApps.All(app => app is not null &&
                  !string.IsNullOrWhiteSpace(app.Name) && app.Name.Length <= AddedCallApp.MaximumNameLength &&
                  !string.IsNullOrWhiteSpace(app.FileName) &&
                  !string.IsNullOrWhiteSpace(app.AppId ?? app.Folder) &&
                  app.Identity.Length <= AddedCallApp.MaximumIdentityLength))));

    private static bool IsValidRecentLanguages(IReadOnlyList<string>? recentLanguages)
    {
        if (recentLanguages is null)
        {
            return true;
        }

        if (recentLanguages.Count > LanguageCatalog.MaxRecentLanguages)
        {
            return false;
        }

        var seen = new HashSet<string>(recentLanguages.Count, StringComparer.Ordinal);
        foreach (var code in recentLanguages)
        {
            if (!LanguageCatalog.IsCanonicalPickerCode(code) || !seen.Add(code))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>A shortcut the keyboard alone presses: the cancel and Add-a-word keys never take a mouse button.</summary>
    private static bool IsKeyboardShortcut(string value)
    {
        var parsed = HotkeyGestureParser.Parse(value);
        return parsed.Succeeded && !HotkeyGestureParser.IsMouseButton(parsed.Gesture?.Key);
    }

    private static bool HasDistinctDictationGestures(DictationPreferences preferences)
    {
        var record = HotkeyGestureParser.Parse(preferences.PushToTalkGesture).Gesture;
        var cancel = HotkeyGestureParser.Parse(preferences.CancelGesture).Gesture;
        var quickAdd = HotkeyGestureParser.Parse(preferences.QuickAddGesture).Gesture;
        if (record is null || cancel is null || quickAdd is null)
        {
            return false;
        }

        // Every BOUND gesture differs from every other; an unset last-dictation shortcut clashes with nothing.
        var bound = new List<HotkeyGesture> { record.Value, cancel.Value, quickAdd.Value };
        foreach (var optional in new[]
                 {
                     preferences.PasteLastGesture,
                     preferences.CopyLastGesture,
                     preferences.RecordUnpolishedGesture,
                     preferences.RecordTranslateGesture,
                 })
        {
            if (HotkeyGestureParser.ParseOptional(optional).Gesture is { } gesture)
            {
                bound.Add(gesture);
            }
        }

        return bound.Distinct().Count() == bound.Count;
    }

    private static bool IsValid(ReusableUserData? userData) =>
        userData is not null &&
        userData.CustomWords is not null &&
        userData.Snippets is not null &&
        userData.EnabledVocabularyPackIds is not null &&
        userData.DeletedBuiltinWordIds is not null &&
        userData.CustomWords.Count <= MaximumCustomWords &&
        userData.Snippets.Count <= MaximumSnippets &&
        userData.EnabledVocabularyPackIds.Count <= 32 &&
        userData.EnabledVocabularyPackIds.All(id => !string.IsNullOrWhiteSpace(id) && id.Length <= 64) &&
        userData.DeletedBuiltinWordIds.Count <= BuiltinWords.MaximumDeletedBuiltinIds &&
        userData.DeletedBuiltinWordIds.All(id => !string.IsNullOrWhiteSpace(id) && id.Length <= 128) &&
        IsValidPackOverrides(userData.VocabularyPackOverrides) &&
        userData.CustomWords.All(entry =>
            entry is not null &&
            !string.IsNullOrWhiteSpace(entry.Id) &&
            entry.Id.Length <= 128 &&
            entry.Aliases is not null &&
            entry.Aliases.Count <= CustomWordEntry.MaximumAliasesPerEntry &&
            entry.Aliases.All(alias => !string.IsNullOrWhiteSpace(alias) && alias.Length <= 256) &&
            entry.LearnedAliases is not null &&
            entry.LearnedAliases.Count <= CustomWordEntry.MaximumAliasesPerEntry &&
            entry.LearnedAliases.All(alias => !string.IsNullOrWhiteSpace(alias) && alias.Length <= 256) &&
            !string.IsNullOrWhiteSpace(entry.SpokenForm) &&
            entry.SpokenForm.Length <= 256 &&
            !string.IsNullOrWhiteSpace(entry.Replacement) &&
            entry.Replacement.Length <= 256 &&
            // A NUMBER NOBODY DEFINED IS NOT A CHOICE. An enum will hold any integer the file
            // contains, so "strictness": 99 loads, behaves as the ordinary rule and is exported as
            // "default" - a file that changed meaning on the way through and said nothing. Refusing
            // it makes the file visibly wrong instead.
            Enum.IsDefined(entry.Strictness) &&
            Enum.IsDefined(entry.Category)) &&
        // THE KEYWORD IS NOT HELD TO ITS SAVE-TIME RULE HERE. A keyword of two words cannot fire, and
        // the page refuses one, but refusing it at load would reset every setting a person has over
        // one word; it is bounded only so a file cannot carry an arbitrary string.
        userData.SnippetKeyword is not null &&
        userData.SnippetKeyword.Length <= MaximumSnippetKeywordLength &&
        userData.Snippets.All(entry =>
            entry is not null &&
            !string.IsNullOrWhiteSpace(entry.Name) &&
            entry.Name.Length <= MaximumSnippetTriggerLength &&
            entry.Body is not null &&
            entry.Body.Length <= MaximumSnippetBodyLength);

    public const int MaximumVocabularyPackOverridePacks = 32;
    public const int MaximumVocabularyPackOverridesPerPack = 2_000;

    private static bool IsValidPackOverrides(
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, VocabularyPackWordOverride>>? overrides)
    {
        if (overrides is null || overrides.Count > MaximumVocabularyPackOverridePacks)
        {
            return false;
        }

        foreach (var (packId, wordMap) in overrides)
        {
            if (string.IsNullOrWhiteSpace(packId) ||
                packId.Length > 64 ||
                wordMap is null ||
                wordMap.Count > MaximumVocabularyPackOverridesPerPack)
            {
                return false;
            }

            foreach (var (wordKey, wordOverride) in wordMap)
            {
                if (string.IsNullOrWhiteSpace(wordKey) ||
                    wordKey.Length > 256 ||
                    wordOverride is null)
                {
                    return false;
                }

                if (wordOverride.Aliases is { } aliases)
                {
                    if (aliases.Count > CustomWordEntry.MaximumAliasesPerEntry ||
                        aliases.Any(alias => string.IsNullOrWhiteSpace(alias) || alias.Length > 256))
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }
}
