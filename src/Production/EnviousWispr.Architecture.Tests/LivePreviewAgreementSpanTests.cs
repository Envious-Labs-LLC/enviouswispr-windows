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

    private static TimeSpan At(int milliseconds) => TimeSpan.FromMilliseconds(milliseconds);
}
