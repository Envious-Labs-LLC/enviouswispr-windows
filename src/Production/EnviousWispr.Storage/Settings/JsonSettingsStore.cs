using System.Security;
using System.Text.Json;
using System.Text.Json.Serialization;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.IO;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Reliability;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Services.Settings;

public sealed class JsonSettingsStore : ISettingsStore
{
    private const int LastDictationShortcutsSchema = 17;
    private const int SmartInsertionDefaultSchema = 31;
    private const int OtherAudioBehaviorDefaultSchema = 32;
    private const int EnglishPeriodWordDefaultSchema = 33;
    private const int PowerShortcutsDefaultSchema = 34;
    private const int OpenAiAuthModeDefaultSchema = 35;
    private const int Wave5ADefaultsSchema = 36;
    private const int Wave6ABluetoothTipsSchema = 38;
    private const int Wave6BMeetingsDefaultsSchema = 39;
    private const int Wave7AAutoUpdatesSchema = 40;
    private const int Wave7BFollowCallMuteSchema = 41;
    private const int Wave9AMeetingTranscriptEngineSchema = 42;
    private const int RecordingNoticeWithoutBoxSchema = 53;
    private const int FileAttempts = 5;
    private static readonly TimeSpan FileRetryWait = TimeSpan.FromMilliseconds(200);
    private const int DamagedCopiesKept = 3;

    internal static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters =
        {
            new FinalAsrEngineJsonConverter(),
            new JsonStringEnumConverter(),
        },
    };

    internal static readonly JsonSerializerOptions CompactSerializerOptions = new(SerializerOptions)
    {
        WriteIndented = false,
    };

    private readonly string _settingsPath;
    private readonly string? _userDataPath;
    private readonly string? _splitMarkerPath;
    private readonly object _stateLock = new();
    private AppSettings? _lastSavedHeader;
    private ReusableUserData? _lastSavedUserData;
    private bool _needsSplitMigration;
    private readonly Func<TimeSpan, CancellationToken, Task> _wait;
    private volatile bool _writesRefused;

    public JsonSettingsStore(string settingsPath)
        : this(settingsPath, userDataPath: null)
    {
    }

    public JsonSettingsStore(string settingsPath, string? userDataPath)
        : this(settingsPath, userDataPath, Task.Delay)
    {
    }

    internal JsonSettingsStore(string settingsPath, string? userDataPath, Func<TimeSpan, CancellationToken, Task> wait)
    {
        _wait = wait;
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsPath);
        _settingsPath = Path.GetFullPath(settingsPath);
        _userDataPath = string.IsNullOrWhiteSpace(userDataPath) ? null : Path.GetFullPath(userDataPath);
        _splitMarkerPath = _userDataPath is null ? null : _userDataPath + ".split";
    }

    public Task<SettingsLoadResult> LoadAsync(CancellationToken cancellationToken = default) =>
        Task.Run(
            async () =>
            {
                var result = await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
                // FILES THAT COULD NOT BE READ ARE NOT WRITTEN OVER, by anyone, until a later load reads them (#647).
                _writesRefused = result.Status is SettingsLoadStatus.NewerVersion or SettingsLoadStatus.Unavailable;
                return result;
            },
            cancellationToken);

    private async Task<SettingsLoadResult> LoadCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (!File.Exists(_settingsPath))
            {
                if (_userDataPath is not null && File.Exists(_userDataPath))
                {
                    // NOT A NEW PERSON: their words are here, so what they chose is unknown, not a new install's defaults.
                    var careful = KeepingEverything(AppSettings.Default);
                    var recoveredUserData = await ReadUserDataFileAsync(_userDataPath, cancellationToken).ConfigureAwait(false);
                    var recovered = ApplyUserDataPostLoadNormalization(careful with { UserData = recoveredUserData ?? ReusableUserData.Empty });
                    if (recoveredUserData is null ||
                        AppSettingsValidator.Validate(recovered, AppErrorStage.SettingsLoad) is not null)
                    {
                        var copy = SetAside(_userDataPath);
                        UpdateSavedSnapshots(null, null, needsSplitMigration: false);
                        return Damaged(careful with { UserData = ReusableUserData.Empty }, wordsCopy: copy);
                    }

                    UpdateSavedSnapshots(CreateSlimSettings(recovered), recovered.UserData, needsSplitMigration: true);
                    return new SettingsLoadResult(recovered, SettingsLoadStatus.Missing);
                }

                UpdateSavedSnapshots(null, null, needsSplitMigration: false);
                // THE ONE PLACE A FRESH INSTALL IS KNOWN: no file has ever been written here. It gets the example
                // snippets and automatic updates; every other status below starts from the plain defaults (SnippetStarters).
                // The marker is written with every save, so where it is left both files were here and are gone: what that
                // person chose about updates is unknown, and an update must not start to install unasked.
                var hadProfile = _splitMarkerPath is not null && File.Exists(_splitMarkerPath);
                return new SettingsLoadResult(
                    hadProfile
                        ? AppSettings.FreshInstall with { InstallWebsiteUpdatesAutomatically = false }
                        : AppSettings.FreshInstall,
                    SettingsLoadStatus.Missing);
            }

            var json = await ReadSavedFileAsync(_settingsPath, cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("schemaVersion", out var versionElement) ||
                !versionElement.TryGetInt32(out var schemaVersion) ||
                schemaVersion < 1)
            {
                return await DamagedSettingsAsync(cancellationToken).ConfigureAwait(false);
            }

            if (schemaVersion > AppSettings.CurrentSchemaVersion)
            {
                return new SettingsLoadResult(
                    KeepingEverything(AppSettings.Default) with { HasCompletedOnboarding = true },
                    SettingsLoadStatus.NewerVersion,
                    new AppError(AppErrorCode.NewerSchema, AppErrorStage.SettingsLoad, CanRetry: false),
                    schemaVersion);
            }

            var settings = DeserializeWithMigration(json, schemaVersion);
            if (settings is null)
            {
                return await DamagedSettingsAsync(cancellationToken, schemaVersion).ConfigureAwait(false);
            }

            if (schemaVersion < AppSettings.CurrentSchemaVersion)
            {
                settings = SeedEgOneModelIdIfMissing(settings);
            }

            var userDataFileExisted = _userDataPath is not null && File.Exists(_userDataPath);
            // The profile was already split into slim settings.json + user-data.json, and user-data.json is now
            // missing. The empty lists in slim settings.json are not a legacy profile: the start says the words are gone.
            var wordsFileMissing = _userDataPath is not null && !userDataFileExisted &&
                _splitMarkerPath is not null && File.Exists(_splitMarkerPath);
            var wordsDamaged = false;
            if (userDataFileExisted)
            {
                var splitUserData = await ReadUserDataFileAsync(_userDataPath!, cancellationToken).ConfigureAwait(false);
                wordsDamaged = splitUserData is null;
                settings = settings with { UserData = splitUserData ?? ReusableUserData.Empty };
            }

            // A FILE WRITTEN BEFORE SEPARATE USAGE METRICS AND CRASH REPORTS EXISTED stored a single
            // shareAnonymousTelemetry boolean. When sendCrashReports was not yet present in the file,
            // carry that prior remote-sharing choice into SendCrashReports so an existing user who
            // had opted out of remote telemetry stays opted out of crash reports on upgrade (#40).
            if (settings.Observability is not null &&
                schemaVersion < AppSettings.CurrentSchemaVersion &&
                document.RootElement.TryGetProperty("observability", out var observabilityElement) &&
                observabilityElement.ValueKind == JsonValueKind.Object &&
                !observabilityElement.TryGetProperty("sendCrashReports", out _))
            {
                settings = settings with
                {
                    Observability = settings.Observability with
                    {
                        SendCrashReports = settings.Observability.ShareAnonymousTelemetry,
                    },
                };
            }

            // A FILE FROM BEFORE THE LAST-DICTATION SHORTCUTS gains their defaults on load; one that already gave
            // Alt+Shift+Z to another key keeps its own binding rather than being refused and reset. Ref: #206.
            if (settings.Preferences.Dictation is not null && schemaVersion < LastDictationShortcutsSchema)
            {
                settings = settings with
                {
                    Preferences = SettingsSchemaMigration.ResolveClashingLastDictationShortcuts(settings.Preferences)!,
                };
            }

            if (settings.Preferences is not null &&
                schemaVersion < SmartInsertionDefaultSchema &&
                (!document.RootElement.TryGetProperty("preferences", out var preferencesElement) ||
                 preferencesElement.ValueKind != JsonValueKind.Object ||
                 !preferencesElement.TryGetProperty("smartInsertionEnabled", out _)))
            {
                settings = settings with
                {
                    Preferences = SettingsSchemaMigration.ApplySmartInsertionDefault(settings.Preferences),
                };
            }

            if (settings.Preferences is not null &&
                schemaVersion < OtherAudioBehaviorDefaultSchema &&
                (!document.RootElement.TryGetProperty("preferences", out var otherAudioPreferencesElement) ||
                 otherAudioPreferencesElement.ValueKind != JsonValueKind.Object ||
                 !otherAudioPreferencesElement.TryGetProperty("otherAudioBehavior", out _)))
            {
                settings = settings with
                {
                    Preferences = SettingsSchemaMigration.ApplyOtherAudioBehaviorDefault(settings.Preferences),
                };
            }

            if (settings.Preferences?.Dictation is not null &&
                schemaVersion < EnglishPeriodWordDefaultSchema &&
                (!document.RootElement.TryGetProperty("preferences", out var englishPeriodPreferencesElement) ||
                 englishPeriodPreferencesElement.ValueKind != JsonValueKind.Object ||
                 !englishPeriodPreferencesElement.TryGetProperty("dictation", out var englishPeriodDictationElement) ||
                 englishPeriodDictationElement.ValueKind != JsonValueKind.Object ||
                 !englishPeriodDictationElement.TryGetProperty("englishPeriodWordEnabled", out _)))
            {
                settings = settings with
                {
                    Preferences = SettingsSchemaMigration.ApplyEnglishPeriodWordDefault(settings.Preferences),
                };
            }

            if (settings.Preferences?.Dictation is not null && schemaVersion < PowerShortcutsDefaultSchema)
            {
                JsonElement dictationElement = default;
                var hasDictation =
                    document.RootElement.TryGetProperty("preferences", out var powerPrefsElement) &&
                    powerPrefsElement.ValueKind == JsonValueKind.Object &&
                    powerPrefsElement.TryGetProperty("dictation", out dictationElement) &&
                    dictationElement.ValueKind == JsonValueKind.Object;
                var setRecordUnpolished = !hasDictation || !dictationElement.TryGetProperty("recordUnpolishedGesture", out _);
                var setRecordTranslate = !hasDictation || !dictationElement.TryGetProperty("recordTranslateGesture", out _);
                var setTranslationTarget = !hasDictation || !dictationElement.TryGetProperty("translationTargetLanguage", out _);
                if (setRecordUnpolished || setRecordTranslate || setTranslationTarget)
                {
                    settings = settings with
                    {
                        Preferences = SettingsSchemaMigration.ApplyPowerShortcutDefaults(
                            settings.Preferences,
                            setRecordUnpolished,
                            setRecordTranslate,
                            setTranslationTarget),
                    };
                }
            }

            if (settings.Preferences?.Polish is not null &&
                schemaVersion < OpenAiAuthModeDefaultSchema &&
                (!document.RootElement.TryGetProperty("preferences", out var openAiPrefsElement) ||
                 openAiPrefsElement.ValueKind != JsonValueKind.Object ||
                 !openAiPrefsElement.TryGetProperty("polish", out var openAiPolishElement) ||
                 openAiPolishElement.ValueKind != JsonValueKind.Object ||
                 !openAiPolishElement.TryGetProperty("openAiAuthMode", out _)))
            {
                settings = settings with
                {
                    Preferences = SettingsSchemaMigration.ApplyOpenAiAuthModeLegacyDefault(settings.Preferences),
                };
            }

            if (settings.Preferences is not null && schemaVersion < Wave5ADefaultsSchema)
            {
                var hasWave5APrefs =
                    document.RootElement.TryGetProperty("preferences", out var wave5APrefsElement) &&
                    wave5APrefsElement.ValueKind == JsonValueKind.Object;
                var setExcludeClipboardHistory = !hasWave5APrefs ||
                    !wave5APrefsElement.TryGetProperty("excludeDictationsFromClipboardHistory", out _);
                var setShowTrayUpdateAlert = !hasWave5APrefs ||
                    !wave5APrefsElement.TryGetProperty("showTrayUpdateAlert", out _);
                if (setExcludeClipboardHistory || setShowTrayUpdateAlert)
                {
                    settings = settings with
                    {
                        Preferences = SettingsSchemaMigration.ApplyWave5AClipboardAndTrayDefaults(
                            settings.Preferences,
                            setExcludeClipboardHistory,
                            setShowTrayUpdateAlert),
                    };
                }
            }

            if (settings.Preferences is not null && schemaVersion < Wave6ABluetoothTipsSchema)
            {
                var hasWave6APrefs =
                    document.RootElement.TryGetProperty("preferences", out var wave6APrefsElement) &&
                    wave6APrefsElement.ValueKind == JsonValueKind.Object;
                if (!hasWave6APrefs || !wave6APrefsElement.TryGetProperty("showBluetoothTips", out _))
                {
                    settings = settings with
                    {
                        Preferences = SettingsSchemaMigration.ApplyWave6ABluetoothTipsDefault(settings.Preferences),
                    };
                }
            }

            if (settings.Preferences?.Meetings is not null && schemaVersion < Wave6BMeetingsDefaultsSchema)
            {
                JsonElement meetingsEl = default;
                var hasMeetings =
                    document.RootElement.TryGetProperty("preferences", out var prefsEl) &&
                    prefsEl.ValueKind == JsonValueKind.Object &&
                    prefsEl.TryGetProperty("meetings", out meetingsEl) &&
                    meetingsEl.ValueKind == JsonValueKind.Object;
                if (hasMeetings && !meetingsEl.TryGetProperty("liveWordsEnabled", out _))
                {
                    settings = settings with
                    {
                        Preferences = SettingsSchemaMigration.ApplyWave6BMeetingDefaults(settings.Preferences),
                    };
                }
            }

            if (settings.Preferences is not null && schemaVersion < Wave7AAutoUpdatesSchema)
            {
                var hasWave7APrefs =
                    document.RootElement.TryGetProperty("preferences", out var wave7APrefsElement) &&
                    wave7APrefsElement.ValueKind == JsonValueKind.Object;
                if (!hasWave7APrefs || !wave7APrefsElement.TryGetProperty("installUpdatesAutomatically", out _))
                {
                    settings = settings with
                    {
                        Preferences = SettingsSchemaMigration.ApplyWave7AAutoUpdatesDefault(settings.Preferences),
                    };
                }
            }

            if (settings.Preferences?.Meetings is not null && schemaVersion < Wave7BFollowCallMuteSchema)
            {
                JsonElement meetingsEl = default;
                var hasMeetings =
                    document.RootElement.TryGetProperty("preferences", out var prefsEl) &&
                    prefsEl.ValueKind == JsonValueKind.Object &&
                    prefsEl.TryGetProperty("meetings", out meetingsEl) &&
                    meetingsEl.ValueKind == JsonValueKind.Object;
                if (hasMeetings && !meetingsEl.TryGetProperty("followCallMuteInMeetings", out _))
                {
                    settings = settings with
                    {
                        Preferences = SettingsSchemaMigration.ApplyWave7BMuteFollowDefault(settings.Preferences),
                    };
                }
            }

            if (settings.Preferences is not null && schemaVersion < RecordingNoticeWithoutBoxSchema)
            {
                settings = settings with
                {
                    Preferences = SettingsSchemaMigration.ApplyBlockedAutoStartToAsk(settings.Preferences),
                };
            }

            if (settings.Preferences?.Meetings is not null && schemaVersion < Wave9AMeetingTranscriptEngineSchema)
            {
                JsonElement meetingsEl = default;
                var hasMeetings =
                    document.RootElement.TryGetProperty("preferences", out var prefsEl) &&
                    prefsEl.ValueKind == JsonValueKind.Object &&
                    prefsEl.TryGetProperty("meetings", out meetingsEl) &&
                    meetingsEl.ValueKind == JsonValueKind.Object;
                var setEngineDefault = hasMeetings && !meetingsEl.TryGetProperty("transcriptEngineId", out _);
                var setLanguageDefault = hasMeetings && !meetingsEl.TryGetProperty("transcriptLanguageCode", out _);
                if (hasMeetings)
                {
                    settings = settings with
                    {
                        Preferences = SettingsSchemaMigration.ApplyWave9AMeetingTranscriptEngineDefaults(
                            settings.Preferences,
                            setEngineDefault,
                            setLanguageDefault),
                    };
                }
            }

            settings = ApplyUserDataPostLoadNormalization(settings);

            // THE SETTINGS ARE JUDGED WITHOUT THE WORDS, so a bad word list never takes good settings with it.
            var settingsError = AppSettingsValidator.Validate(
                settings with { UserData = ReusableUserData.Empty }, AppErrorStage.SettingsLoad);
            if (settingsError is not null)
            {
                return await DamagedSettingsAsync(cancellationToken, schemaVersion, settingsError).ConfigureAwait(false);
            }

            wordsDamaged |= AppSettingsValidator.Validate(settings, AppErrorStage.SettingsLoad) is not null;
            if (wordsDamaged || wordsFileMissing)
            {
                var copy = wordsDamaged && userDataFileExisted ? SetAside(_userDataPath!) : null;
                // Words held inside a settings file from before the split are set aside with that file.
                var settingsCopy = wordsDamaged && !userDataFileExisted ? SetAside(_settingsPath) : null;
                UpdateSavedSnapshots(null, null, needsSplitMigration: false);
                return Damaged(
                    settings with { UserData = ReusableUserData.Empty },
                    wordsCopy: copy ?? settingsCopy,
                    wordsFileMissing: wordsFileMissing,
                    schemaVersion: schemaVersion);
            }

            if (_userDataPath is not null)
            {
                if (userDataFileExisted)
                {
                    UpdateSavedSnapshots(CreateSlimSettings(settings), settings.UserData, needsSplitMigration: false);
                }
                else
                {
                    UpdateSavedSnapshots(null, null, needsSplitMigration: true);
                }
            }

            var status = schemaVersion == AppSettings.CurrentSchemaVersion
                ? SettingsLoadStatus.Loaded
                : SettingsLoadStatus.Migrated;
            return new SettingsLoadResult(settings, status, SourceSchemaVersion: schemaVersion);
        }
        catch (JsonException)
        {
            try
            {
                return await DamagedSettingsAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
            {
                return Unavailable(AppErrorCode.StorageUnavailable);
            }
        }
        catch (IOException)
        {
            return Unavailable(AppErrorCode.StorageUnavailable);
        }
        catch (UnauthorizedAccessException)
        {
            return Unavailable(AppErrorCode.AccessDenied);
        }
        catch (SecurityException)
        {
            return Unavailable(AppErrorCode.AccessDenied);
        }
    }

    public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return Task.Run(() => SaveCoreAsync(settings, cancellationToken), cancellationToken);
    }

    private async Task SaveCoreAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        if (AppSettingsValidator.Validate(settings, AppErrorStage.SettingsSave) is not null)
        {
            throw new ArgumentException("Settings must use the current schema and contain valid values.", nameof(settings));
        }

        ThrowIfWritesRefused();

        if (_userDataPath is null)
        {
            await WriteSavedFileAsync(settings, _settingsPath, cancellationToken).ConfigureAwait(false);
            return;
        }

        var slimSettings = CreateSlimSettings(settings);
        AppSettings? lastHeader;
        ReusableUserData? lastUserData;
        bool needsSplitMigration;
        lock (_stateLock)
        {
            lastHeader = _lastSavedHeader;
            lastUserData = _lastSavedUserData;
            needsSplitMigration = _needsSplitMigration;
        }

        var writeUserData = needsSplitMigration ||
            !File.Exists(_userDataPath) ||
            lastUserData is null ||
            (!ReferenceEquals(settings.UserData, lastUserData) && !Equals(settings.UserData, lastUserData));
        var writeSettings = needsSplitMigration ||
            !File.Exists(_settingsPath) ||
            lastHeader is null ||
            !Equals(slimSettings, lastHeader);

        // Write dedicated user-data store FIRST so an interrupted legacy migration leaves complete
        // words and snippets on disk rather than an emptied monolithic settings.json. If both files
        // are updated in the same commit and writing settings.json fails or is cancelled, roll back
        // user-data.json so the next launch never sees a partially applied profile.
        byte[]? previousUserDataBytes = null;
        var trackRollback = writeUserData && writeSettings;
        var userDataExistedBefore = File.Exists(_userDataPath);
        if (trackRollback && userDataExistedBefore)
        {
            await AgainWhileHeldAsync(
                async () => previousUserDataBytes =
                    await File.ReadAllBytesAsync(_userDataPath, cancellationToken).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
        }

        if (writeUserData)
        {
            await WriteSavedFileAsync(
                settings.UserData, _userDataPath, cancellationToken, CompactSerializerOptions).ConfigureAwait(false);
        }

        if (writeSettings)
        {
            try
            {
                await WriteSavedFileAsync(slimSettings, _settingsPath, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                if (trackRollback)
                {
                    await RestoreOrDeleteUserDataAsync(_userDataPath, previousUserDataBytes).ConfigureAwait(false);
                }

                throw;
            }
        }

        EnsureSplitMarker();
        UpdateSavedSnapshots(slimSettings, settings.UserData, needsSplitMigration: false);
    }

    public Task<SettingsResetResult> ResetAsync(
        AppSettings replacement,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        return Task.Run(() => ResetCoreAsync(replacement, cancellationToken), cancellationToken);
    }

    private async Task<SettingsResetResult> ResetCoreAsync(
        AppSettings replacement,
        CancellationToken cancellationToken)
    {
        if (AppSettingsValidator.Validate(replacement, AppErrorStage.SettingsReset) is not null)
        {
            throw new ArgumentException("Replacement settings must use the current schema and contain valid values.", nameof(replacement));
        }

        ThrowIfWritesRefused();

        var directory = GetParentDirectory(_settingsPath);
        Directory.CreateDirectory(directory);
        var backupPath = _settingsPath + ".previous";
        var preservedSettingsData = File.Exists(_settingsPath);
        var userDataBackupPath = _userDataPath is null ? null : _userDataPath + ".previous";
        var preservedUserData = _userDataPath is not null && File.Exists(_userDataPath);
        var preservedPreviousData = preservedSettingsData || preservedUserData;

        if (preservedSettingsData)
        {
            File.Copy(_settingsPath, backupPath, overwrite: true);
        }

        if (preservedUserData && userDataBackupPath is not null)
        {
            File.Copy(_userDataPath!, userDataBackupPath, overwrite: true);
        }

        try
        {
            if (_userDataPath is null)
            {
                await WriteSavedFileAsync(replacement, _settingsPath, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var slimReplacement = CreateSlimSettings(replacement);
                await WriteSavedFileAsync(
                    replacement.UserData, _userDataPath, cancellationToken, CompactSerializerOptions).ConfigureAwait(false);
                await WriteSavedFileAsync(slimReplacement, _settingsPath, cancellationToken).ConfigureAwait(false);
                EnsureSplitMarker();
                UpdateSavedSnapshots(slimReplacement, replacement.UserData, needsSplitMigration: false);
            }
        }
        catch
        {
            if (preservedSettingsData && File.Exists(backupPath))
            {
                File.Copy(backupPath, _settingsPath, overwrite: true);
            }

            if (_userDataPath is not null)
            {
                if (preservedUserData && userDataBackupPath is not null && File.Exists(userDataBackupPath))
                {
                    File.Copy(userDataBackupPath, _userDataPath, overwrite: true);
                }
                else if (!preservedUserData)
                {
                    TryDeleteTemporaryFile(_userDataPath);
                    if (_splitMarkerPath is not null)
                    {
                        TryDeleteTemporaryFile(_splitMarkerPath);
                    }
                }
            }

            throw;
        }

        return new SettingsResetResult(preservedPreviousData);
    }

    /// <summary>The words file, or null when what it holds is damaged. Throws when it cannot be read.</summary>
    private async Task<ReusableUserData?> ReadUserDataFileAsync(string userDataPath, CancellationToken cancellationToken)
    {
        var json = await ReadSavedFileAsync(userDataPath, cancellationToken).ConfigureAwait(false);
        try
        {
            return JsonSerializer.Deserialize<ReusableUserData>(json, SerializerOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // A virus scanner or a backup can hold a file for a moment, so a read is tried again before it is given up.
    private async Task<string> ReadSavedFileAsync(string path, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException) when (attempt < FileAttempts)
            {
                await _wait(FileRetryWait, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The settings file is damaged: it is put aside, and the words file is judged on its own.</summary>
    private async Task<SettingsLoadResult> DamagedSettingsAsync(
        CancellationToken cancellationToken,
        int? schemaVersion = null,
        AppError? error = null)
    {
        var settings = KeepingEverything(AppSettings.Default) with { HasCompletedOnboarding = true };
        var hasWordsFile = _userDataPath is not null && File.Exists(_userDataPath);
        // Read before anything is copied: a start that cannot read the words file gives up having changed nothing.
        var words = hasWordsFile
            ? await ReadUserDataFileAsync(_userDataPath!, cancellationToken).ConfigureAwait(false)
            : null;
        var settingsCopy = SetAside(_settingsPath);
        string? wordsCopy = null;
        var wordsFileMissing = false;
        if (hasWordsFile)
        {
            var both = settings with { UserData = words ?? ReusableUserData.Empty };
            both = ApplyUserDataPostLoadNormalization(both);
            if (words is null || AppSettingsValidator.Validate(both, AppErrorStage.SettingsLoad) is not null)
            {
                wordsCopy = SetAside(_userDataPath!);
            }
            else
            {
                settings = both;
            }
        }
        else
        {
            wordsFileMissing = _splitMarkerPath is not null && File.Exists(_splitMarkerPath);
        }

        UpdateSavedSnapshots(null, null, needsSplitMigration: false);
        return Damaged(settings, settingsCopy, wordsCopy, wordsFileMissing, schemaVersion, error);
    }

    // WHAT A PERSON CHOSE IS UNKNOWN WHEN THEIR SETTINGS ARE NOT READ, so nothing is cleared by age and
    // nothing is sent (#647). History is read with this keep time, and a read deletes what is older.
    private static AppSettings KeepingEverything(AppSettings settings) => settings with
    {
        Preferences = settings.Preferences with
        {
            History = settings.Preferences.History with { RetentionDays = RetentionDays.HistoryMinimum },
        },
        Observability = ObservabilityPreferences.Default with
        {
            DiagnosticRetentionDays = RetentionDays.DiagnosticMaximum,
            ShareAnonymousTelemetry = false,
            SendCrashReports = false,
        },
    };

    /// <summary>
    /// Copies a file that cannot be used to a name of its own, before anything writes over it, and keeps
    /// the newest few such copies. Throws when the copy cannot be made, and the file is then left as it is.
    /// </summary>
    private static string SetAside(string path)
    {
        var directory = GetParentDirectory(path);
        var name = Path.GetFileNameWithoutExtension(path);
        var copy = Path.Combine(directory, $"{name}.damaged-{DateTime.Now:yyyyMMdd-HHmmss-fff}.json");
        File.Copy(path, copy, overwrite: true);
        foreach (var older in Directory.GetFiles(directory, $"{name}.damaged-*.json")
            .OrderByDescending(file => file, StringComparer.OrdinalIgnoreCase)
            .Skip(DamagedCopiesKept))
        {
            TryDeleteTemporaryFile(older);
        }

        return copy;
    }

    private void ThrowIfWritesRefused()
    {
        if (_writesRefused)
        {
            throw new IOException("The saved files were not read at this start, so they are not written over.");
        }
    }

    private static AppSettings ApplyUserDataPostLoadNormalization(AppSettings settings)
    {
        if (SettingsSchemaMigration.NormalizeLegacyCustomWords(settings.UserData) is { } normalized &&
            !ReferenceEquals(normalized, settings.UserData))
        {
            settings = settings with { UserData = normalized };
        }

        if (settings.UserData is { HasSeededStarterSnippets: false } unseededUserData)
        {
            var seededUserData = unseededUserData.Snippets.Count == 0
                ? unseededUserData.WithSnippets(SnippetStarters.All).WithHasSeededStarterSnippets(true)
                : unseededUserData.WithHasSeededStarterSnippets(true);
            settings = settings with { UserData = seededUserData };
        }

        return settings;
    }

    private static AppSettings CreateSlimSettings(AppSettings settings) =>
        settings with
        {
            UserData = ReusableUserData.Empty.WithHasSeededStarterSnippets(settings.UserData.HasSeededStarterSnippets),
        };

    private void UpdateSavedSnapshots(AppSettings? slimHeader, ReusableUserData? userData, bool needsSplitMigration)
    {
        lock (_stateLock)
        {
            _lastSavedHeader = slimHeader;
            _lastSavedUserData = userData;
            _needsSplitMigration = needsSplitMigration;
        }
    }

    private void EnsureSplitMarker()
    {
        if (_splitMarkerPath is null || File.Exists(_splitMarkerPath))
        {
            return;
        }

        var markerDirectory = GetParentDirectory(_splitMarkerPath);
        Directory.CreateDirectory(markerDirectory);
        File.WriteAllText(_splitMarkerPath, "v1");
    }

    private async Task RestoreOrDeleteUserDataAsync(string userDataPath, byte[]? previousBytes)
    {
        try
        {
            if (previousBytes is null)
            {
                if (File.Exists(userDataPath))
                {
                    File.Delete(userDataPath);
                }

                return;
            }

            await AgainWhileHeldAsync(
                () => AtomicFileWriter.WriteBytesAsync(
                    userDataPath,
                    previousBytes,
                    flushToDisk: true,
                    cancellationToken: CancellationToken.None),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        catch (SecurityException)
        {
        }
    }

    // The person's own files reach the disk before they replace the old ones, so a power cut cannot leave one empty.
    private Task WriteSavedFileAsync<T>(
        T value,
        string destinationPath,
        CancellationToken cancellationToken,
        JsonSerializerOptions? serializerOptions = null) =>
        AgainWhileHeldAsync(
            () => AtomicFileWriter.WriteJsonAsync(
                destinationPath,
                value,
                serializerOptions ?? SerializerOptions,
                flushToDisk: true,
                cancellationToken: cancellationToken),
            cancellationToken);

    // Windows answers "access denied" when another program holds the file being replaced, so a save is tried again
    // like a read is.
    private async Task AgainWhileHeldAsync(Func<Task> step, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await step().ConfigureAwait(false);
                return;
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException && attempt < FileAttempts)
            {
                await _wait(FileRetryWait, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    internal static Task WriteAtomicallyAsync<T>(
        T value,
        string destinationPath,
        CancellationToken cancellationToken) =>
        WriteAtomicallyAsync(value, destinationPath, fence: null, serializerOptions: null, cancellationToken);

    /// <summary>
    /// Writes the value to a temporary file and makes it the record in one move - under the fence
    /// when one is given, so a record the exit has abandoned is never replaced. False when the fence
    /// refused; the temporary file is deleted either way.
    /// </summary>
    internal static Task<bool> WriteAtomicallyAsync<T>(
        T value,
        string destinationPath,
        PublicationFence? fence,
        CancellationToken cancellationToken) =>
        WriteAtomicallyAsync(value, destinationPath, fence, serializerOptions: null, cancellationToken);

    internal static Task<bool> WriteAtomicallyAsync<T>(
        T value,
        string destinationPath,
        PublicationFence? fence,
        JsonSerializerOptions? serializerOptions,
        CancellationToken cancellationToken) =>
        AtomicFileWriter.WriteJsonAsync(
            destinationPath,
            value,
            serializerOptions ?? SerializerOptions,
            commitMove: fence is null ? null : fence.TryCommit,
            cancellationToken: cancellationToken);

    internal static Task WriteLinesAtomicallyAsync(
        IEnumerable<string> lines,
        string destinationPath,
        CancellationToken cancellationToken) =>
        AtomicFileWriter.WriteLinesAsync(destinationPath, lines, cancellationToken: cancellationToken);

    private static AppSettings? DeserializeWithMigration(string json, int schemaVersion)
    {
        if (schemaVersion == 1)
        {
            var v1 = JsonSerializer.Deserialize<LegacySettingsV1>(json, SerializerOptions);
            return v1 is null
                ? null
                : AppSettings.Default with
                {
                    LaunchCount = v1.LaunchCount,
                    HasCompletedOnboarding = v1.HasCompletedOnboarding,
                    // A SCHEMA-1 FILE IS AN EXISTING USER, and it stored no recording key because every install then
                    // recorded on F8. The upgrade keeps them on F8 rather than the Ctrl+Win a fresh install starts on (#66).
                    Preferences = UserPreferences.Default with
                    {
                        Dictation = DictationPreferences.Default with
                        {
                            PushToTalkGesture = "F8",
                            // An existing user too: Escape keeps discarding until they turn the switch on (#635).
                            EscapeRecoveryEnabled = false,
                        },
                    },
                };
        }

        if (schemaVersion == 2)
        {
            var v2 = JsonSerializer.Deserialize<LegacySettingsV2>(json, SerializerOptions);
            return v2 is null
                ? null
                : new AppSettings(
                    AppSettings.CurrentSchemaVersion,
                    v2.LaunchCount,
                    v2.HasCompletedOnboarding,
                    SettingsSchemaMigration.ConvertLegacyPreferences(v2.Preferences),
                    v2.UserData,
                    PreferredMicrophoneId: null,
                    Observability: ObservabilityPreferences.Default);
        }

        var legacy = JsonSerializer.Deserialize<AppSettings>(json, SerializerOptions);
        if (legacy is null)
        {
            return null;
        }

        return schemaVersion switch
        {
            AppSettings.CurrentSchemaVersion => legacy,
            3 => legacy with
            {
                SchemaVersion = AppSettings.CurrentSchemaVersion,
                Observability = ObservabilityPreferences.Default,
            },
            4 => legacy with
            {
                SchemaVersion = AppSettings.CurrentSchemaVersion,
                PreferredMicrophoneId = null,
                Observability = ObservabilityPreferences.Default,
            },
            5 => legacy with
            {
                SchemaVersion = AppSettings.CurrentSchemaVersion,
                Observability = ObservabilityPreferences.Default,
                Preferences = SettingsSchemaMigration.ApplyWhisperLanguageAutomatic(legacy.Preferences),
            },
            6 => legacy with
            {
                SchemaVersion = AppSettings.CurrentSchemaVersion,
                Observability = ObservabilityPreferences.Default,
            },
            7 => legacy with
            {
                SchemaVersion = AppSettings.CurrentSchemaVersion,
                Preferences = SettingsSchemaMigration.ApplyLivePreviewAndOverlayDefaults(legacy.Preferences),
            },
            8 => legacy with
            {
                SchemaVersion = AppSettings.CurrentSchemaVersion,
                Preferences = SettingsSchemaMigration.ApplyPillAndSoundDefaults(legacy.Preferences),
            },
            9 => legacy with
            {
                SchemaVersion = AppSettings.CurrentSchemaVersion,
                Preferences = SettingsSchemaMigration.ApplyRecordingControlsDefaults(legacy.Preferences),
            },
            10 => legacy with
            {
                SchemaVersion = AppSettings.CurrentSchemaVersion,
                Preferences = SettingsSchemaMigration.ApplyAutoStopDefaults(legacy.Preferences),
            },
            11 => legacy with
            {
                SchemaVersion = AppSettings.CurrentSchemaVersion,
                LastSeenReleaseNotes = null,
            },
            20 or 22 => SeedEgOneModelIdIfMissing(legacy) with { SchemaVersion = AppSettings.CurrentSchemaVersion },
            25 or 26 => legacy with
            {
                SchemaVersion = AppSettings.CurrentSchemaVersion,
                Preferences = SettingsSchemaMigration.ApplyLearnAndFixDefaults(legacy.Preferences),
            },
            27 => legacy with
            {
                SchemaVersion = AppSettings.CurrentSchemaVersion,
                Preferences = SettingsSchemaMigration.ApplyFixLearnedWordsDefault(legacy.Preferences),
            },
            >= 12 and < AppSettings.CurrentSchemaVersion => legacy with { SchemaVersion = AppSettings.CurrentSchemaVersion },
            _ => null,
        };
    }

    private static AppSettings SeedEgOneModelIdIfMissing(AppSettings settings) =>
        SeedEgOneModelIdIfMissing(settings.Preferences) is { } updatedPreferences &&
        !ReferenceEquals(updatedPreferences, settings.Preferences)
            ? settings with { Preferences = updatedPreferences }
            : settings;

    internal static UserPreferences? SeedEgOneModelIdIfMissing(UserPreferences? preferences) =>
        SettingsSchemaMigration.SeedEgOneModelIdIfMissing(preferences);

    private static SettingsLoadResult Damaged(
        AppSettings settings,
        string? settingsCopy = null,
        string? wordsCopy = null,
        bool wordsFileMissing = false,
        int? schemaVersion = null,
        AppError? error = null) => new(
            settings,
            SettingsLoadStatus.Invalid,
            error ?? new AppError(AppErrorCode.InvalidData, AppErrorStage.SettingsLoad, CanRetry: false),
            schemaVersion,
            settingsCopy,
            wordsCopy,
            wordsFileMissing);

    private static SettingsLoadResult Unavailable(AppErrorCode code) => new(
        KeepingEverything(AppSettings.Default) with { HasCompletedOnboarding = true },
        SettingsLoadStatus.Unavailable,
        new AppError(code, AppErrorStage.SettingsLoad, CanRetry: true));

    private static string GetParentDirectory(string path) =>
        Path.GetDirectoryName(path)
        ?? throw new InvalidOperationException("The storage path must have a parent directory.");

    private static void TryDeleteTemporaryFile(string temporaryPath)
    {
        try
        {
            File.Delete(temporaryPath);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        catch (SecurityException)
        {
        }
    }

    private sealed record LegacySettingsV1(
        int SchemaVersion,
        int LaunchCount,
        bool HasCompletedOnboarding);

    private sealed record LegacySettingsV2(
        int SchemaVersion,
        int LaunchCount,
        bool HasCompletedOnboarding,
        SettingsSchemaMigration.LegacyUserPreferences Preferences,
        ReusableUserData UserData);
}
