using EnviousWispr.Core.Errors;

namespace EnviousWispr.Core.Settings;

/// <param name="DamagedSettingsCopy">Where a damaged settings file was put aside, or null.</param>
/// <param name="DamagedWordsCopy">Where a damaged words and snippets file was put aside, or null.</param>
/// <param name="WordsFileMissing">The words and snippets file was expected and is not there.</param>
public sealed record SettingsLoadResult(
    AppSettings Settings,
    SettingsLoadStatus Status,
    AppError? Error = null,
    int? SourceSchemaVersion = null,
    string? DamagedSettingsCopy = null,
    string? DamagedWordsCopy = null,
    bool WordsFileMissing = false);
