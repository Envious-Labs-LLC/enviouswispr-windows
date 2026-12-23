using EnviousWispr.Pipeline;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Faster preview passes show words sooner without locking them sooner (#497).</summary>
public sealed class LivePreviewAgreementSpanTests
{
    [Fact]
    public void TwoPassesCloseTogetherShowTheNewestWordsWithoutLockingThem()
    {
        var stabilizer = new LivePreviewAgreementStabilizer();

        stabilizer.Stabilize("send the for", heardAt: At(1_000));
        var shown = stabilizer.Stabilize("send the for", heardAt: At(1_500));

        Assert.Empty(stabilizer.AgreedTail);
        Assert.Equal("send the for", shown);
        Assert.Equal("send the form", stabilizer.Stabilize("send the form", heardAt: At(2_000)));
    }

    [Fact]
    public void AgreementAcrossTheSpanLocksAndTheNewestWordsStayOpen()
    {
        var stabilizer = new LivePreviewAgreementStabilizer();

        stabilizer.Stabilize("send the", heardAt: At(1_000));
        stabilizer.Stabilize("send the for", heardAt: At(1_500));
        var shown = stabilizer.Stabilize("send the form today", heardAt: At(3_400));

        Assert.Equal(["send", "the"], stabilizer.AgreedTail.Select(word => word.Key));
        Assert.Equal("send the form today", shown);
    }

    [Fact]
    public void ASlidWindowWithARewordedEndingDoesNotRepeatTheLockedWords()
    {
        var stabilizer = new LivePreviewAgreementStabilizer();
        const string first = "good morning I want to set up a payment and have a question";
        stabilizer.Stabilize(first, heardAt: At(1_000));
        stabilizer.Stabilize(first, heardAt: At(4_000));

        // The window has moved past the opening words, and the last locked word came out differently.
        var shown = stabilizer.Stabilize("to set up a payment and have one question about fees", heardAt: At(4_500));

        Assert.Equal("good morning I want to set up a payment and have a question about fees", shown);
    }

    [Theory]
    [InlineData("please call me back please call me back tonight")]
    [InlineData("I am waiting so please call me back please call me back tonight")]
    public void WordsTheSpeakerReallyRepeatsAreKept(string said)
    {
        var stabilizer = new LivePreviewAgreementStabilizer();
        const string first = "I am waiting so please call me back";
        stabilizer.Stabilize(first, heardAt: At(1_000));
        stabilizer.Stabilize(first, heardAt: At(4_000));

        var shown = stabilizer.Stabilize(said, heardAt: At(4_500));

        Assert.EndsWith("please call me back please call me back tonight", shown);
    }

    [Fact]
    public void ARepeatAfterNewWordsInASlidWindowIsNotSwallowed()
    {
        var stabilizer = new LivePreviewAgreementStabilizer();
        const string first = "good evening everyone please call me back";
        stabilizer.Stabilize(first, heardAt: At(1_000));
        stabilizer.Stabilize(first, heardAt: At(4_000));

        // The window has slid past every locked word; the speaker says something new, then repeats.
        var shown = stabilizer.Stabilize("tomorrow morning please call me back", heardAt: At(4_500));

        Assert.Equal("good evening everyone please call me back tomorrow morning please call me back", shown);
    }

    [Fact]
    public void ARepeatedPhraseAtTheHeadOfASlidWindowKeepsTheNewWords()
    {
        var stabilizer = new LivePreviewAgreementStabilizer();
        const string first = "please call me back tomorrow please call me back";
        stabilizer.Stabilize(first, heardAt: At(1_000));
        stabilizer.Stabilize(first, heardAt: At(4_000));

        var shown = stabilizer.Stabilize("please call me back tomorrow about the quote", heardAt: At(4_500));

        Assert.EndsWith("please call me back tomorrow about the quote", shown);
    }

    [Fact]
    public void ATwoWordExactEndingOutranksAnEarlierPartialMatch()
    {
        var stabilizer = new LivePreviewAgreementStabilizer();
        const string first = "good evening everyone please call me back please call";
        stabilizer.Stabilize(first, heardAt: At(1_000));
        stabilizer.Stabilize(first, heardAt: At(4_000));

        var shown = stabilizer.Stabilize("please call me back about the quote", heardAt: At(4_500));

        Assert.Equal(first + " me back about the quote", shown);
    }

    [Fact]
    public void TheFirstWordsWaitForASecondPassThatStartsTheSameWay()
    {
        var stabilizer = new LivePreviewAgreementStabilizer(holdOpeningWords: true);

        Assert.Equal(string.Empty, stabilizer.Stabilize("Okay, you look", heardAt: At(1_000)));
        Assert.Equal(string.Empty, stabilizer.Stabilize("I would", heardAt: At(1_500)));
        Assert.Equal("I would like", stabilizer.Stabilize("I would like", heardAt: At(2_000)));
    }

    [Fact]
    public void ASlowSecondPassShowsItsWordsWithoutAgreement()
    {
        var stabilizer = new LivePreviewAgreementStabilizer(holdOpeningWords: true);
        stabilizer.Stabilize("Okay", heardAt: At(500));

        Assert.Equal("I would like", stabilizer.Stabilize("I would like", heardAt: At(3_000)));
    }

    [Theory]
    [InlineData("set up a join.", "set up a join")]
    [InlineData("how do I proceed?", "how do I proceed")]
    [InlineData("my partner. How do", "my partner. How do")]
    public void TheOpenEndOfTheTextCarriesNoSentenceEnd(string heard, string shown) =>
        Assert.Equal(shown, new LivePreviewAgreementStabilizer().Stabilize(heard, heardAt: At(1_000)));

    [Fact]
    public void ALockedSentenceKeepsItsFullStop()
    {
        var stabilizer = new LivePreviewAgreementStabilizer();
        stabilizer.Stabilize("my partner.", heardAt: At(1_000));

        Assert.Equal("my partner.", stabilizer.Stabilize("my partner.", heardAt: At(4_000)));
    }

    [Fact]
    public void TheNewestWordWaitsUntilItIsHeardTwice()
    {
        var stabilizer = new LivePreviewAgreementStabilizer(holdNewestWord: true);

        Assert.Equal("set up", stabilizer.Stabilize("set up a", heardAt: At(1_000)));
        Assert.Equal("set up a", stabilizer.Stabilize("set up a joint", heardAt: At(1_750)));
        Assert.Equal("set up a joint", stabilizer.Stabilize("set up a joint", heardAt: At(2_500)));
    }

    [Fact]
    public void AWordOnScreenStaysWhenTheWordsBeforeItLock()
    {
        var stabilizer = new LivePreviewAgreementStabilizer(holdNewestWord: true);
        stabilizer.Stabilize("a b", heardAt: At(1_000));
        stabilizer.Stabilize("a b c", heardAt: At(1_750));

        Assert.Equal("a b c", stabilizer.Stabilize("a b c", heardAt: At(2_500)));
        Assert.Equal("a b c", stabilizer.Stabilize("a b c", heardAt: At(4_000)));
    }

    [Fact]
    public void AGuessAfterALongSilenceIsStillHeld()
    {
        var stabilizer = new LivePreviewAgreementStabilizer(holdOpeningWords: true);
        stabilizer.Stabilize(string.Empty, heardAt: At(2_000));
        stabilizer.Stabilize(string.Empty, heardAt: At(4_000));

        Assert.Equal(string.Empty, stabilizer.Stabilize("Okay", heardAt: At(4_500)));
    }

    private static TimeSpan At(int milliseconds) => TimeSpan.FromMilliseconds(milliseconds);
}
