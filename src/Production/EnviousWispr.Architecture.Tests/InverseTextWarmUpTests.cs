using System.Text.RegularExpressions;
using EnviousWispr.PostProcessing;

namespace EnviousWispr.Architecture.Tests;

public sealed class InverseTextWarmUpTests
{
    [Fact]
    public void AWarmUpPassThatHitsTheTimeLimitIsRetriedThenLeftAndTheOthersStillRun()
    {
        var stalledOnce = 0;
        var alwaysStalls = 0;
        var last = 0;

        InverseTextNormalizer.RunWarmPasses(
            () =>
            {
                if (++stalledOnce == 1)
                {
                    throw new RegexMatchTimeoutException();
                }
            },
            () =>
            {
                alwaysStalls++;
                throw new RegexMatchTimeoutException();
            },
            () => last++);

        Assert.Equal(2, stalledOnce);
        Assert.Equal(3, alwaysStalls);
        Assert.Equal(1, last);
    }

    [Fact]
    public void AWarmUpPassThatFailsForAnotherReasonIsNotSwallowed() =>
        Assert.Throws<InvalidOperationException>(() =>
            InverseTextNormalizer.RunWarmPasses(() => throw new InvalidOperationException("not the time limit")));
}
