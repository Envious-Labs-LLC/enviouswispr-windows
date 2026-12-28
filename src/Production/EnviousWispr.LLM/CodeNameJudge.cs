using EnviousWispr.LLM.SmallModels;

namespace EnviousWispr.LLM;

/// <summary>
/// Answers "was this code name in the window meant here?". A port of the macOS <c>CodeNameCheck</c>: a yes needs 0.87,
/// because a normal word turned into code is worse than a name left as words.
/// </summary>
public sealed class CodeNameJudge : SmallJudge
{
    public const string ProviderId = "code-name-check";

    private const double ApproveFrom = 0.87;

    /// <param name="modelDirectory">Where the model files ship: <c>small-models</c> beside the app.</param>
    /// <param name="unavailable">Told once why the model cannot be used, never with any words.</param>
    public CodeNameJudge(string? modelDirectory = null, Action<string>? unavailable = null)
        : this(modelDirectory ?? Path.Combine(AppContext.BaseDirectory, DictionaryModelPin.FolderName), unavailable, default)
    {
    }

    internal CodeNameJudge(Func<ISmallScoring> load, Action<string>? unavailable = null)
        : base(ProviderId, ApproveFrom, load, () => true, unavailable)
    {
    }

    // The last parameter only tells this one apart from the public constructor.
    private CodeNameJudge(string directory, Action<string>? unavailable, bool _)
        : base(
            ProviderId,
            ApproveFrom,
            () => CodeNameModel.Load(directory, CodeNameModelPin.Current),
            () => File.Exists(Path.Combine(directory, CodeNameModelPin.Current.Model.Name)),
            unavailable)
    {
    }
}
