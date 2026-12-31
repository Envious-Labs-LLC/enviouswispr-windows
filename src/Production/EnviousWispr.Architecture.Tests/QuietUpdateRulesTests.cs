using EnviousWispr.Core.Distribution;
using EnviousWispr.Services.Lifecycle;
using Windows.Networking.Connectivity;

namespace EnviousWispr.Architecture.Tests;

/// <summary>When a website copy looks for an update, and when it may install one unasked.</summary>
public sealed class QuietUpdateRulesTests
{
    private static readonly AwayMoment Gone = new(TimeSpan.FromMinutes(5), ScreenKeptOn: false, FullScreenApp: false);
    private static readonly QuietUpdateMoment Quiet = new(Gone, WindowOpen: false, SetupComplete: true, WorkRunning: false);
    private static readonly QuietUpdateFacts Offered = new(
        SwitchedOn: true,
        Offered: true,
        GivenUp: false,
        InstallPressed: false,
        Downloaded: false,
        NetworkThere: true,
        Metered: false,
        HasRoom: true);

    [Fact]
    public void AnyOneSignOfSomebodyOrSomethingStopsAQuietInstall()
    {
        var goneForAnHour = Gone with { SinceInput = TimeSpan.FromMinutes(60) };
        Assert.True(QuietUpdatePolicy.MayInstall(Quiet));
        Assert.True(QuietUpdatePolicy.MayInstall(Quiet with { Away = goneForAnHour with { ScreenKeptOn = true } }));

        QuietUpdateMoment[] refused =
        [
            Quiet with { Away = Gone with { SinceInput = TimeSpan.FromSeconds(299) } },
            Quiet with { Away = Gone with { SinceInput = null } },
            Quiet with { Away = Gone with { ScreenKeptOn = true } },
            Quiet with { Away = new AwayMoment(TimeSpan.FromSeconds(3599), ScreenKeptOn: true, FullScreenApp: false) },
            Quiet with { Away = Gone with { ScreenKeptOn = null } },
            Quiet with { Away = goneForAnHour with { ScreenKeptOn = null } },
            Quiet with { Away = goneForAnHour with { ScreenKeptOn = true, FullScreenApp = true } },
            Quiet with { Away = Gone with { FullScreenApp = true } },
            Quiet with { Away = Gone with { FullScreenApp = null } },
            Quiet with { WindowOpen = true },
            Quiet with { SetupComplete = false },
            Quiet with { WorkRunning = true },
        ];

        Assert.All(refused, moment => Assert.False(QuietUpdatePolicy.MayInstall(moment), moment.ToString()));
    }

    [Fact]
    public void AnOfferIsFetchedByItselfOnlyWhereNothingSpeaksAgainstIt()
    {
        (QuietUpdateFacts Facts, QuietUpdateStep Step)[] expected =
        [
            (Offered, QuietUpdateStep.Download),
            (Offered with { SwitchedOn = false }, QuietUpdateStep.LeaveToPerson),
            (Offered with { Offered = false }, QuietUpdateStep.LeaveToPerson),
            (Offered with { GivenUp = true }, QuietUpdateStep.LeaveToPerson),
            (Offered with { InstallPressed = true }, QuietUpdateStep.LeaveToPerson),
            (Offered with { Metered = true }, QuietUpdateStep.WaitForUnmeteredNetwork),
            (Offered with { HasRoom = false }, QuietUpdateStep.LeaveToPerson),

            // A dropped connection is still a download, whatever else is said about a network that is not there.
            (Offered with { NetworkThere = false, Metered = true }, QuietUpdateStep.Download),

            // What is here already needs neither a network nor more room, but it is still the person's switch.
            (Offered with { Downloaded = true, NetworkThere = false, Metered = true, HasRoom = false }, QuietUpdateStep.Install),
            (Offered with { Downloaded = true, SwitchedOn = false }, QuietUpdateStep.LeaveToPerson),
            (Offered with { Downloaded = true, GivenUp = true }, QuietUpdateStep.LeaveToPerson),
            (Offered with { Downloaded = true, InstallPressed = true }, QuietUpdateStep.LeaveToPerson),
        ];

        Assert.All(expected, row => Assert.Equal(row.Step, QuietUpdatePolicy.NextStep(row.Facts)));
    }

    [Fact]
    public void ThePersonIsToldWhereverTheAppCannotGoOnByItself()
    {
        QuietUpdateStep[] held = [QuietUpdateStep.Download, QuietUpdateStep.Install];
        Assert.Equal(held, Enum.GetValues<QuietUpdateStep>().Where(QuietUpdatePolicy.HoldsCues));

        Assert.False(QuietUpdatePolicy.GivesUpDownloading(2));
        Assert.True(QuietUpdatePolicy.GivesUpDownloading(3));
        Assert.False(QuietUpdatePolicy.GivesUpWaiting(TimeSpan.FromDays(3)));
        Assert.True(QuietUpdatePolicy.GivesUpWaiting(TimeSpan.FromDays(3) + TimeSpan.FromMinutes(1)));
    }

    [Theory]
    [InlineData(NetworkCostType.Unrestricted, false, false)]
    [InlineData(NetworkCostType.Unknown, false, false)]
    [InlineData(NetworkCostType.Fixed, false, true)]
    [InlineData(NetworkCostType.Variable, false, true)]
    [InlineData(NetworkCostType.Unrestricted, true, true)]
    public void AConnectionThatCostsByUseIsMetered(NetworkCostType type, bool roaming, bool metered) =>
        Assert.Equal(metered, WindowsNetworkCost.IsMetered(type, roaming));

    [Fact]
    public void ALookIsDueHourlyAndSoonerAfterAFailure()
    {
        var schedule = new DirectUpdateSchedule(Minutes(10));
        AssertDueAt(schedule, 70);

        var now = 11;
        foreach (var delay in new[] { 1, 5, 15, 30, 60, 60 })
        {
            schedule.Failed(Minutes(now));
            AssertDueAt(schedule, now + delay);
            now += delay;
        }

        schedule.Answered(Minutes(now));
        AssertDueAt(schedule, now + 60);

        // An answer starts the short delays over.
        schedule.Failed(Minutes(now + 60));
        AssertDueAt(schedule, now + 61);
    }

    [Fact]
    public void ANetworkThatCameBackAsksOnlyWhenTheLastAnswerIsMissingOrOld()
    {
        var schedule = new DirectUpdateSchedule(TimeSpan.Zero);
        schedule.Answered(Minutes(1));
        schedule.NetworkCameBack(Minutes(31));
        Assert.False(schedule.IsDue(Minutes(31)));
        schedule.NetworkCameBack(Minutes(32));
        Assert.True(schedule.IsDue(Minutes(32)));

        schedule.Answered(Minutes(40));
        schedule.Failed(Minutes(41));
        schedule.NetworkCameBack(Minutes(41.5));
        Assert.True(schedule.IsDue(Minutes(41.5)));
    }

    [Fact]
    public void AFailingCheckIsMeasuredFromTheLastAnswerOrTheStart()
    {
        var limit = QuietUpdatePolicy.CheckFailingAfter;
        var schedule = new DirectUpdateSchedule(Minutes(10));
        Assert.False(schedule.HasFailedFor(Minutes(1000), limit));

        schedule.Failed(Minutes(11));
        Assert.False(schedule.HasFailedFor(Minutes(369), limit));
        Assert.True(schedule.HasFailedFor(Minutes(370), limit));

        schedule.Answered(Minutes(400));
        Assert.False(schedule.HasFailedFor(Minutes(1000), limit));
        schedule.Failed(Minutes(460));
        Assert.False(schedule.HasFailedFor(Minutes(759), limit));
        Assert.True(schedule.HasFailedFor(Minutes(760), limit));
    }

    [Fact]
    public void TheTimeSinceInputSurvivesTheTickCountStartingOver()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(300), WindowsAwayProbe.Elapsed(tickCount: 100, lastInput: uint.MaxValue - 199));
        Assert.Equal(TimeSpan.Zero, WindowsAwayProbe.Elapsed(tickCount: 1000, lastInput: 1016));
    }

    [Fact]
    public void OnlyKnownNotificationStatesAnswerTheFullScreenQuestion()
    {
        var expected = new bool?[] { null, false, true, true, true, false, false, false, null };

        Assert.Equal(expected, Enumerable.Range(0, 9).Select(WindowsAwayProbe.IsFullScreen));
    }

    [Fact]
    public void TheRealProbeAnswersWithoutThrowing()
    {
        var moment = WindowsAwayProbe.Read();
        _ = WindowsNetworkCost.IsMetered();
        WindowsNetworkCost.Watch(() => { }).Dispose();

        Assert.True(moment.SinceInput is null || moment.SinceInput >= TimeSpan.Zero);
    }

    private static TimeSpan Minutes(double minutes) => TimeSpan.FromMinutes(minutes);

    private static void AssertDueAt(DirectUpdateSchedule schedule, int minute)
    {
        Assert.False(schedule.IsDue(Minutes(minute) - TimeSpan.FromSeconds(1)));
        Assert.True(schedule.IsDue(Minutes(minute)));
    }
}
