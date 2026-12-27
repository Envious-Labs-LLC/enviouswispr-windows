using System.Globalization;
using EnviousWispr.Presentation;

namespace EnviousWispr.Architecture.Tests;

public sealed class HistoryMeetingTitleTests
{
    private static readonly Guid First = Guid.NewGuid();
    private static readonly Guid Second = Guid.NewGuid();

    [Fact]
    public void WordsTypedReachTheMeetingTheFieldWasOpenedForOrNothing()
    {
        var edit = new MeetingTitleEdit();
        edit.Begin(First, "Old");
        edit.Typed(Second, "from a card the list handed on");
        edit.Typed(First, "  Weekly sync ");

        Assert.Equal(new MeetingTitleSave(First, "Weekly sync"), edit.Begin(Second, null));
        Assert.False(edit.Finish(First, saved: false)); // its field is gone, so the second one is left alone
        Assert.Equal((Second, string.Empty, false), (edit.MeetingId!.Value, edit.Draft, edit.IsFailed));
    }

    [Fact]
    public void LeavingWritesOnceAndNothingWhenNothingWasTyped()
    {
        var edit = new MeetingTitleEdit();
        edit.Begin(First, "Named");
        Assert.Null(edit.Leave()); // unchanged: a name given meanwhile is not wiped

        edit.Begin(First, "Named");
        edit.Typed(First, "   ");
        Assert.Equal(new MeetingTitleSave(First, null), edit.Leave()); // empty puts the default back
        Assert.Null(edit.Leave()); // the window losing the front, then the app closing
        Assert.Null(edit.Commit());
    }

    [Fact]
    public void AFailedNameStaysAndWaitsForTryAgain()
    {
        var edit = new MeetingTitleEdit();
        edit.Begin(First, null);
        edit.Typed(First, "Kept");
        var save = edit.Commit();

        Assert.True(edit.Finish(First, saved: false));
        Assert.Null(edit.Leave());
        Assert.Equal(save, edit.Commit());
        Assert.True(edit.Finish(First, saved: true));
        Assert.Null(edit.MeetingId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Untitled meeting")]
    public void AnUnnamedMeetingIsShownByWhenItStarted(string? listed)
    {
        var machine = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture; // not the calendar of whoever runs this
        try
        {
            var shown = HistoryMeetingTitle.Shown(listed, new DateTimeOffset(2026, 3, 4, 15, 5, 0, TimeSpan.Zero));

            Assert.StartsWith("Meeting, ", shown, StringComparison.Ordinal);
            Assert.Contains("2026 at ", shown, StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentCulture = machine;
        }
    }
}
