using EnviousWispr.Core.Learning;
using EnviousWispr.LLM.SmallModels;

namespace EnviousWispr.LLM;

/// <summary>
/// Answers "was this visible name meant here?" for the names on screen. A port of the macOS <c>ScreenNameCheck</c>.
/// </summary>
public sealed class ScreenNameJudge : SmallJudge
{
    public const string ProviderId = "screen-name-check";

    private const double ApproveFrom = 0.5;

    /// <param name="sound">How alike two words sound. It lives with the spelling rules, which this module does not use.</param>
    /// <param name="modelDirectory">Where the model files ship: <c>small-models</c> beside the app.</param>
    /// <param name="unavailable">Told once why the model cannot be used, never with any words.</param>
    public ScreenNameJudge(
        Func<string, string, ScreenNameSignal> sound, string? modelDirectory = null, Action<string>? unavailable = null)
        : this(sound, modelDirectory ?? Path.Combine(AppContext.BaseDirectory, DictionaryModelPin.FolderName), unavailable, default)
    {
    }

    internal ScreenNameJudge(
        Func<string, string, ScreenNameSignal> sound, Func<IScreenNameScoring> load, Action<string>? unavailable = null)
        : base(ProviderId, ApproveFrom, () => new Heard(load(), sound), () => true, unavailable)
    {
        ArgumentNullException.ThrowIfNull(sound);
    }

    // The last parameter only tells this one apart from the public constructor.
    private ScreenNameJudge(
        Func<string, string, ScreenNameSignal> sound, string directory, Action<string>? unavailable, bool _)
        : base(
            ProviderId,
            ApproveFrom,
            () => new Heard(ScreenNameModel.Load(directory, ScreenNameModelPin.Current), sound),
            () => File.Exists(Path.Combine(directory, ScreenNameModelPin.Current.Model.Name)),
            unavailable)
    {
        ArgumentNullException.ThrowIfNull(sound);
    }

    private sealed class Heard(IScreenNameScoring model, Func<string, string, ScreenNameSignal> sound) : ISmallScoring
    {
        public double Score(LearnedWordCheckQuestion question) =>
            model.Score(question, sound(question.OriginalSpan, question.Word));

        public void Dispose() => model.Dispose();
    }
}
