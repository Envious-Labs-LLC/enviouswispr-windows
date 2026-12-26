using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// The text pipeline with default settings never deletes a word a person said (#566). Removing filler
/// sounds is all the clean-up may take away.
/// </summary>
public sealed class CleanupKeepsSpokenWordsTests
{
    [Theory]
    [InlineData("en", "the fourth of July twenty twenty seven", "the fourth of July 2027")]
    [InlineData("en", "in twenty twenty seven", "in 2027")]
    [InlineData("en", "call nine one one", "call nine one one")]
    [InlineData("en", "call 9 1 1", "call 9 1 1")]
    [InlineData("en", "the code is five five five", "the code is five five five")]
    [InlineData("en", "the code is 5 5 5", "the code is 5 5 5")]
    [InlineData("en", "my number is 0 4 1 1 2 2 3 3", "my number is 0 4 1 1 2 2 3 3")]
    [InlineData("en", "my number is oh four one one two two three three", "my number is oh four one one two two three three")]
    [InlineData("en", "the score was 10 10", "the score was 10 10")]
    [InlineData("en", "she had had enough", "she had had enough")]
    [InlineData("en", "I know that that is true", "I know that that is true")]
    [InlineData("en", "what it is is a question", "what it is is a question")]
    [InlineData("en", "it was very very good", "it was very very good")]
    [InlineData("en", "no no do not do that", "no no do not do that")]
    [InlineData("en", "bye bye", "bye bye")]
    [InlineData("en", "we flew to Walla Walla", "we flew to Walla Walla")]
    [InlineData("en", "I love Duran Duran", "I love Duran Duran")]
    [InlineData("fr", "nous nous sommes vus hier", "nous nous sommes vus hier")]
    [InlineData("fr", "vous vous trompez", "vous vous trompez")]
    [InlineData("de", "die Frau die die Blumen brachte", "die Frau die die Blumen brachte")]
    [InlineData("de", "ich glaube dass sie sie sah", "ich glaube dass sie sie sah")]
    [InlineData("es", "yo como como un pajaro", "yo como como un pajaro")]
    [InlineData("es", "muy muy bien", "muy muy bien")]
    [InlineData("en", "we should go- going tomorrow", "we should go- going tomorrow")]
    [InlineData("de", "die Kinder- Kinderbetreuung ist gut", "die Kinder- Kinderbetreuung ist gut")]
    [InlineData("en", "I I think this works", "I I think this works")]
    [InlineData("en", "the the report is late", "the the report is late")]
    public Task AWordSaidTwiceStays(string language, string said, string typed) =>
        AssertTyped(language, said, typed);

    /// <remarks>
    /// Checked on the step itself: the number formatter that runs after it regroups this one, which is its
    /// own behaviour with filler removal on or off.
    /// </remarks>
    [Fact]
    public void GroupedNumbersLeaveTheCleanupWhole() =>
        Assert.Equal("the budget is 1 000 000", FillerWordRemover.Remove("the budget is 1 000 000", "en"));

    /// <summary>Written wholly in capitals, a filler-shaped token is an abbreviation.</summary>
    [Theory]
    [InlineData("they took him to the ER")]
    [InlineData("they took him to the ER, and then home")]
    [InlineData("go to the ER.")]
    [InlineData("she studies at UH")]
    [InlineData("the unit is MM on that drawing")]
    [InlineData("the battery is rated in AH")]
    public Task AnAbbreviationInCapitalsStays(string said) => AssertTyped("en", said, said);

    [Theory]
    [InlineData("um so we uh should go", "so we should go")]
    [InlineData("Er, I think so", "I think so")]
    [InlineData("Um we leave now", "we leave now")]
    [InlineData("I um um want it", "I want it")]
    [InlineData("um I I think this works", "I I think this works")]
    public Task FillerSoundsStillGo(string said, string typed) => AssertTyped("en", said, typed);

    /// <summary>A sound joined to a word by a hyphen is part of that word (#597).</summary>
    [Theory]
    [InlineData("Mm-hmm, that works")]
    [InlineData("mm-hmm")]
    [InlineData("uh-uh")]
    [InlineData("hm-hmm")]
    [InlineData("Uh-huh")]
    [InlineData("I went to the-um store")]
    public Task AHyphenatedSoundStaysWhole(string said) => AssertTyped("en", said, said);

    [Fact]
    public void NoFillerSoundIsCutOffTheWordItIsJoinedTo()
    {
        foreach (var sound in (string[])["um", "umm", "uh", "uhh", "hmm", "mhm", "mmm", "er", "mm", "ah"])
        {
            Assert.Equal($"ha-{sound} yes", FillerWordRemover.Remove($"ha-{sound} yes", "en"));
        }
    }

    /// <summary>A hyphen with a space after it, and the longer dashes, join nothing.</summary>
    [Theory]
    [InlineData("um- I think", "I think")]
    [InlineData("well - um - yes", "well - - yes")]
    [InlineData("I was going\u2014um", "I was going\u2014")]
    [InlineData("I was going\u2013um", "I was going\u2013")]
    public Task AFillerSoundBesideADashStillGoes(string said, string typed) => AssertTyped("en", said, typed);

    /// <summary>One row per language in which a filler sound is also an ordinary word.</summary>
    [Theory]
    [InlineData("br", "emañ er gêr")]
    [InlineData("bs", "on ima bistar um")]
    [InlineData("cs", "měl velký um")]
    [InlineData("cy", "er mwyn y plant")]
    [InlineData("da", "han er hjemme")]
    [InlineData("de", "er kommt um acht")]
    [InlineData("fo", "hon er um at fara")]
    [InlineData("hr", "ima bistar um")]
    [InlineData("is", "hann er um það bil tvítugur")]
    [InlineData("lb", "hie sëtzt um Stull")]
    [InlineData("nl", "er is nog tijd")]
    [InlineData("no", "han er hjemme")]
    [InlineData("nn", "han er heime")]
    [InlineData("pt", "tenho um carro")]
    [InlineData("sk", "má bystrý um")]
    [InlineData("sl", "ima bister um")]
    [InlineData("so", "waa nin macallin ah")]
    [InlineData("sq", "nën hijen e një ah")]
    [InlineData("sr", "on ima bistar um")]
    [InlineData("sv", "tack för er hjälp")]
    [InlineData("tr", "er geç gelecek")]
    [InlineData("uz", "er va xotin")]
    public Task AWordThatOnlyLooksLikeAFillerStays(string language, string said) =>
        AssertTyped(language, said, said);

    /// <summary>The other side of the rows above: where the sound is not a word, it still goes.</summary>
    [Theory]
    [InlineData("da", "vi um går nu", "vi går nu")]
    [InlineData("tr", "um yarın gel", "yarın gel")]
    [InlineData("fr", "je er veux partir", "je veux partir")]
    [InlineData("so", "um waa hagaag", "waa hagaag")]
    public Task AFillerSoundStillGoesInALanguageWhereItIsNotAWord(string language, string said, string typed) =>
        AssertTyped(language, said, typed);

    /// <summary>Parakeet names no language and a few words cannot tell it, so no word is taken (#658).</summary>
    [Theory]
    [InlineData("Er kommt.")]
    [InlineData("Er hilft mir.")]
    [InlineData("Komm um zehn.")]
    [InlineData("Wann kommt er?")]
    [InlineData("Só um minuto.")]
    [InlineData("Bitte um Antwort.")]
    [InlineData("Det er bra.")]
    [InlineData("Um, dois, quatro.")]
    public async Task AShortSentenceOfNoKnownLanguageKeepsEveryWord(string said) =>
        Assert.Equal(said, await TypedByParakeet(said));

    /// <summary>A hesitation the engine set off with a comma still goes, and short English is still English.</summary>
    [Theory]
    [InlineData("Um, yes.", "yes.")]
    [InlineData("Er, maybe.", "maybe.")]
    [InlineData("Um, I think so.", "I think so.")]
    [InlineData("Set a timer for ten minutes.", "Set a timer for 10 minutes.")]
    [InlineData("Store opens at nine am.", "Store opens at 9:00 AM.")]
    public async Task ShortEnglishStillGetsItsCleanup(string said, string typed) =>
        Assert.Equal(typed, await TypedByParakeet(said), ignoreCase: true);

    private static Task AssertTyped(string language, string said, string typed) =>
        AssertTyped("whisper", language, said, typed);

    private static async Task<string> TypedByParakeet(string said) =>
        (await Process(ParakeetModelIds.Final, null, said)).Output.Text;

    private static async Task AssertTyped(string engine, string? language, string said, string typed) =>
        Assert.Equal(typed, (await Process(engine, language, said)).Output.Text);

    private static Task<DeterministicTextResult> Process(string engine, string? language, string said)
    {
        var options = DeterministicTextOptions.From(DictationPreferences.Default);
        Assert.True(options.FillerRemovalEnabled, "Filler removal must be on by default for this suite to prove anything.");

        return PatientPipeline.Create().ProcessAsync(new DeterministicTextRequest(
            new Transcript(DictationSessionId.Create(), said, engine, DetectedLanguage: language),
            [],
            options));
    }
}
