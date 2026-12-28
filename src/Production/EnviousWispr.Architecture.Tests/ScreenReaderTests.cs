using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Screen;
using EnviousWispr.Services.Screen;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// The read a dictation starts with. When this fails, a window the person ruled out is read, or an email or a
/// file name is left as said because the box was read wrong. Ref: #810.
/// </summary>
public sealed class ScreenReaderTests
{
    private static readonly TargetWindowId Target = new(42, 7, "1.1", "notepad");
    private static readonly ScreenReadSettings On = new(true, []);

    [Fact]
    public async Task ReadsTheBoxFirstAndThenWhatIsAroundIt()
    {
        var box = new Part(ScreenElementKind.Edit, "1.2") { Text = "Dear Ana", Height = 200 };
        var root = new Part(ScreenElementKind.Other, "1.0", "Draft - Notepad").With(
            new Part(ScreenElementKind.Text, "1.1", "far away"),
            new Part(ScreenElementKind.Text, "1.3", "near"),
            box,
            new Part(ScreenElementKind.Furniture, "1.4", "File"),
            new Part(ScreenElementKind.Text, "1.5", "hidden") { IsOffscreen = true });

        var take = await ReadAsync(new Window(root, box));

        Assert.Equal("1.2", take?.FocusedElementId);
        Assert.Equal(["Draft - Notepad", "Dear Ana", "near", "far away"], take?.Texts);
        Assert.False(take?.IsMailBody);
    }

    [Theory]
    [InlineData(ScreenElementKind.Edit, "// ", "int maxRetryCount;\n// ", "int maxRetryCount;\n//")]
    [InlineData(ScreenElementKind.Edit, "", "int maxRetryCount;\n// ", "int maxRetryCount;\n//")]
    [InlineData(ScreenElementKind.Edit, "on screen\nalso", "scrolled away\non screen\nalso", "on screen\nalso")]
    [InlineData(ScreenElementKind.Document, "> ", "scrolled away\n> ", ">")]
    public async Task AnEditorThatShowsOnlyItsCursorLineIsReadAroundTheCursor(
        object kind, string visible, string around, string read)
    {
        var box = new Part((ScreenElementKind)kind, "1.2") { Text = visible, Around = around };
        var root = new Part(ScreenElementKind.Other, "1.0").With(box);

        var take = await ReadAsync(new Window(root, box));

        Assert.Equal([read], take?.Texts);
    }

    [Theory]
    [InlineData("olk", null, 200, true)]
    [InlineData("olk", null, 30, false)]
    [InlineData("msedge", "https://mail.google.com/mail/u/0/#inbox", 200, true)]
    [InlineData("msedge", "https://example.com/mail", 200, false)]
    [InlineData("notepad", null, 200, false)]
    public async Task OnlyAMessageBoxOfAMailAppOrPageIsAnEmail(string process, string? address, int height, bool email)
    {
        var box = new Part(ScreenElementKind.Edit, "1.2") { Height = height };
        var page = new Part(ScreenElementKind.Document, "1.1") { Address = address }.With(box);
        var root = new Part(ScreenElementKind.Other, "1.0").With(page);

        var take = await ReadAsync(new Window(root, box), Target with { ProcessName = process });

        Assert.Equal(email, take?.IsMailBody);
    }

    [Theory]
    [InlineData("https://mail.google.com/mail/u/0/#chat/space", false)]
    [InlineData("https://mail.google.com/chat/u/0/", false)]
    [InlineData("http://mail.google.com/mail/u/0/", false)]
    [InlineData("https://outlook.office.com/mail/inbox", true)]
    [InlineData("https://outlook.office.com/calendar/view", false)]
    [InlineData("https://mail.proton.me/u/0/inbox", true)]
    public void AWebPageIsMailOnlyOnItsMailPaths(string address, bool mail) =>
        Assert.Equal(mail, MailDestination.IsMailPage(address));

    [Theory]
    [InlineData("1Password")]
    [InlineData("KeePassXC.exe")]
    [InlineData("mstsc")]
    [InlineData("vmplayer")]
    [InlineData("EnviousWispr.App")]
    [InlineData("LockApp")]
    [InlineData("chosen")]
    [InlineData("")]
    public async Task ARefusedWindowIsNeverOpened(string process)
    {
        var opened = 0;
        var reader = new WindowsScreenReader(
            null, _ => { opened++; return Window.Empty; }, _ => false, TimeProvider.System);

        reader.Begin(Session, Target with { ProcessName = process }, new ScreenReadSettings(true, ["Chosen.exe"]));
        await reader.LastRead;

        Assert.Equal(0, opened);
        Assert.Null(reader.Ready(Session));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task ASwitchedOffReadAndAnElevatedWindowAreNeverOpened(bool enabled, bool elevated)
    {
        var opened = 0;
        var reader = new WindowsScreenReader(
            null, _ => { opened++; return Window.Empty; }, _ => elevated, TimeProvider.System);

        reader.Begin(Session, Target, new ScreenReadSettings(enabled, []));
        await reader.LastRead;

        Assert.Equal(0, opened);
        Assert.Null(reader.Ready(Session));
    }

    [Fact]
    public async Task NothingIsReadFromAPasswordBoxOrAroundIt()
    {
        var box = new Part(ScreenElementKind.Edit, "1.2") { Text = "secret", IsPassword = true };
        var label = new Part(ScreenElementKind.Text, "1.1", "Password");

        var take = await ReadAsync(new Window(new Part(ScreenElementKind.Other, "1.0").With(label, box), box));

        Assert.Null(take);
        Assert.Equal(0, box.TextReads);
    }

    /// <summary>The focus moved to another window of the same program before the read got there.</summary>
    [Fact]
    public async Task ABoxInAnotherWindowIsNotReadAndNothingIsClimbedFromIt()
    {
        var box = new Part(ScreenElementKind.Edit, "2.2") { Text = "other window" };
        var other = new Part(ScreenElementKind.Text, "2.1", "elsewhere");
        _ = new Part(ScreenElementKind.Other, "0.0", "Desktop").With(
            new Part(ScreenElementKind.Other, "2.0").With(other, box));
        var root = new Part(ScreenElementKind.Other, "1.0", "Draft");

        var take = await ReadAsync(new Window(root, box));

        Assert.Null(take);
        Assert.Equal(0, box.TextReads);
    }

    [Fact]
    public async Task APasswordBoxBesideTheBoxIsNeverAskedForItsText()
    {
        var box = new Part(ScreenElementKind.Edit, "1.2") { Text = "hello" };
        var secret = new Part(ScreenElementKind.Edit, "1.1") { Text = "secret", IsPassword = true };

        var take = await ReadAsync(new Window(new Part(ScreenElementKind.Other, "1.0").With(secret, box), box));

        Assert.Equal(["hello"], take?.Texts);
        Assert.Equal(0, secret.TextReads);
    }

    [Fact]
    public async Task ABoxThatIsNamedLateIsStillRead()
    {
        var pane = new Part(ScreenElementKind.Other, "1.9");
        var box = new Part(ScreenElementKind.Edit, "1.2") { Text = "hello" };

        var take = await ReadAsync(new Window(new Part(ScreenElementKind.Other, "1.0").With(box), pane, box));

        Assert.Equal("1.2", take?.FocusedElementId);
    }

    [Fact]
    public async Task ReadingStopsAtItsLimits()
    {
        var box = new Part(ScreenElementKind.Edit, "1.2") { Text = "hello" };
        var many = Enumerable.Range(0, ScreenWalk.MaxElements + 500)
            .Select(index => new Part(ScreenElementKind.Text, $"2.{index}", $"line {index}"))
            .ToArray();

        var take = await ReadAsync(new Window(new Part(ScreenElementKind.Other, "1.0").With([box, .. many]), box));

        Assert.Equal(ScreenWalk.MaxElements, take?.Texts.Count);
    }

    /// <summary>A window that does not answer keeps one thread, not one for every dictation after it.</summary>
    [Fact]
    public async Task NoSecondReadStartsWhileOneIsStuckAndForgetDropsIt()
    {
        using var release = new ManualResetEventSlim();
        var box = new Part(ScreenElementKind.Edit, "1.2") { Text = "hello" };
        var window = new Window(new Part(ScreenElementKind.Other, "1.0").With(box), box);
        var opened = 0;
        var reader = new WindowsScreenReader(
            null,
            _ =>
            {
                Interlocked.Increment(ref opened);
                release.Wait(TimeSpan.FromSeconds(30));
                return window;
            },
            _ => false,
            TimeProvider.System);

        reader.Begin(Session, Target, On);
        var first = reader.LastRead;
        reader.Forget();
        var next = DictationSessionId.Create();
        reader.Begin(next, Target, On);
        release.Set();
        await first;

        Assert.Equal(1, opened);
        Assert.Null(reader.Ready(Session));
        Assert.Null(reader.Ready(next));
    }

    [Fact]
    public async Task WhatWasReadIsOnlyForItsOwnTakeAndGoesWhenItEnds()
    {
        var box = new Part(ScreenElementKind.Edit, "1.2") { Text = "hello" };
        var reader = Reader(new Window(new Part(ScreenElementKind.Other, "1.0").With(box), box));
        reader.Begin(Session, Target, On);
        await reader.LastRead;

        Assert.Null(reader.Ready(DictationSessionId.Create()));
        Assert.NotNull(reader.Ready(Session));
        reader.Forget();
        Assert.Null(reader.Ready(Session));
    }

    [Fact]
    public async Task AWindowTitleLosesTheBrowsersNameAndTheBoxKeepsItsLabel()
    {
        var box = new Part(ScreenElementKind.Edit, "1.2", "Message Mehwish") { Height = 200 };
        var root = new Part(ScreenElementKind.Other, "1.0", "Mehwish Keller (DM) - Acme - Slack - Google Chrome").With(box);

        var take = await ReadAsync(new Window(root, box), Target with { ProcessName = "chrome" });

        Assert.Equal(
            [new ScreenItem(ScreenPart.Title, "Mehwish Keller (DM) - Acme - Slack"), new ScreenItem(ScreenPart.BoxLabel, "Message Mehwish")],
            take?.Items.Take(2));
    }

    [Theory]
    [InlineData("Inbox - Person - Google Chrome", "Inbox - Person")]
    [InlineData("Docs and 2 more pages - Profile 3 - Microsoft\u200B Edge", "Docs")]
    [InlineData("Page \u2014 Mozilla Firefox", "Page")]
    [InlineData("Notes - Notepad", "Notes - Notepad")]
    public void OnlyABrowsersOwnNameIsTakenOffATitle(string title, string page) =>
        Assert.Equal(page, ScreenWalk.PageTitle(title));

    [Fact]
    public async Task InAnEmailTheRecipientFieldsAndAddressLinesAreToldApart()
    {
        var person = new Part(ScreenElementKind.Text, "1.4", "Angela Zeqja");
        var to = new Part(ScreenElementKind.Edit, "1.3", "To:").With(person);
        var line = new Part(ScreenElementKind.Text, "1.5", "Niamh Reyes <niamh@example.com>");
        var subject = new Part(ScreenElementKind.Text, "1.6", "Weekly plan");
        var box = new Part(ScreenElementKind.Edit, "1.2") { Height = 200 };
        var root = new Part(ScreenElementKind.Other, "1.0").With(to, line, subject, box);

        var mail = await ReadAsync(new Window(root, box), Target with { ProcessName = "olk" });
        var elsewhere = await ReadAsync(new Window(root, box), Target with { ProcessName = "notepad" });

        Assert.Equal(
            ["Angela Zeqja", "Niamh Reyes <niamh@example.com>"],
            mail!.Items.Where(item => item.Part == ScreenPart.To).Select(item => item.Text).Order(StringComparer.Ordinal));
        Assert.Contains(new ScreenItem(ScreenPart.Text, "Weekly plan"), mail.Items);
        Assert.DoesNotContain(elsewhere!.Items, item => item.Part == ScreenPart.To);
    }

    private static readonly DictationSessionId Session = DictationSessionId.Create();

    private static WindowsScreenReader Reader(IScreenWindow window) =>
        new(null, _ => window, _ => false, TimeProvider.System);

    private static async Task<ScreenTake?> ReadAsync(IScreenWindow window, TargetWindowId? target = null)
    {
        var reader = Reader(window);
        reader.Begin(Session, target ?? Target, On);
        await reader.LastRead;
        return reader.Ready(Session);
    }

    /// <summary>A window whose cursor is where <c>focused</c> says, one answer for each time it is asked.</summary>
    private sealed class Window(Part root, params Part[] focused) : IScreenWindow
    {
        private int _asked;

        public static Window Empty => new(new Part(ScreenElementKind.Other, "0"));

        public double Scale => 1;

        public IScreenElement? Root() => root;

        public IScreenElement? Focused() =>
            focused.Length == 0 ? null : focused[Math.Min(_asked++, focused.Length - 1)];
    }

    private sealed class Part(ScreenElementKind kind, string id, string name = "") : IScreenElement
    {
        private readonly List<Part> _children = [];
        private Part? _parent;

        public ScreenElementKind Kind => kind;

        public string RuntimeId => id;

        public string Name => name;

        public string? Text { get; init; }

        public string? Address { get; init; }

        public string? Around { get; init; }

        public bool IsPassword { get; init; }

        public bool IsOffscreen { get; init; }

        public double Height { get; init; } = 20;

        /// <summary>How many times its text or value was asked for.</summary>
        public int TextReads { get; private set; }

        public Part With(params Part[] children)
        {
            foreach (var child in children)
            {
                child._parent = this;
                _children.Add(child);
            }

            return this;
        }

        public bool TakesText() => kind is ScreenElementKind.Edit or ScreenElementKind.Document;

        public bool IsReadOnly() => false;

        public string? Value()
        {
            TextReads++;
            return Address;
        }

        public string? VisibleText(int limit)
        {
            TextReads++;
            return Text;
        }

        public string? TextAroundCursor(int limit)
        {
            TextReads++;
            return Around;
        }

        public IScreenElement? Parent() => _parent;

        public IReadOnlyList<IScreenElement> Children() => _children;

        public IReadOnlyList<IScreenElement> Descendants() =>
            [.. _children.SelectMany(child => new IScreenElement[] { child }.Concat(child.Descendants()))];
    }
}
