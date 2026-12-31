using EnviousWispr.Core.Polish;

namespace EnviousWispr.LLM;

/// <summary>The request S1-mini was trained on. Ref: #841.</summary>
/// <remarks>
/// WORD FOR WORD from its model card, which warns that a different instruction, a control value outside the
/// listed set, or anything else wrapped round the transcript makes it drop words or make them up. So there are no
/// transcript tags, no vocabulary and no language name here, unlike <see cref="EgOnePrompt"/>.
/// </remarks>
public static class S1MiniPrompt
{
    public const string TemplateId = "s1-mini-control-line-v1";

    public const string SystemPrompt =
        "You are a text normalizer for speech-to-text transcripts. The input begins with a control line " +
        "specifying the styling, structure, and context settings; clean the transcript to match those " +
        "settings and output only the cleaned text.";

    public static string BuildUserMessage(S1ControlSettings? control, string transcript)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        return $"{(control ?? S1ControlSettings.Default).ControlLine}\n{transcript}";
    }
}
