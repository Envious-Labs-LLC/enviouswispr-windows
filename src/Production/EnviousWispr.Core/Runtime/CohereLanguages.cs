namespace EnviousWispr.Core.Runtime;

/// <summary>The 14 languages both Cohere Transcribe 2 sizes were trained on, as on macOS. Ref: #519.</summary>
public static class CohereLanguages
{
    public static IReadOnlyList<string> Codes { get; } =
        ["ar", "de", "el", "en", "es", "fr", "it", "ja", "ko", "nl", "pl", "pt", "vi", "zh"];

    /// <summary>
    /// The code to send with a take, or null to send none: nothing chosen, automatic, or a language
    /// the model does not know.
    /// </summary>
    public static string? HintFor(string? language)
    {
        var code = language?.Trim().ToLowerInvariant();
        return code is not null && Codes.Contains(code) ? code : null;
    }
}
