using EnviousWispr.PostProcessing.Screen;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// File names on screen. When this fails, a file name on screen is pasted with the wrong spelling, or the
/// user's own words turn into the name of a file they did not mean. The tables are the macOS
/// <c>ScreenFileNamesTests</c>, with the same inputs and the same answers. Ref: #810.
/// </summary>
public sealed class ScreenFileNamesTests
{
    private static readonly ScreenFileNames Window = new(
    [
        "package.json\nREADME.md\nnode.js\nbudget.pdf", "Q3_forecast.xlsx",
        "Meeting notes.docx - Word",
        "src/app/SessionStore.swift:42", "0042_drop_flags.sql", "invoice_march.pdf", "user_guide.pdf",
        "user_guide_v2.pdf", "photo.png", "photo.jpg", "old_sync.rb", "PnL-draft.xlsx",
        "invoice_parser.go",
        "He came at 9 a.m. to see example.com",
    ]);

    [Theory]
    [InlineData("Open session store dot swift.", "Open SessionStore.swift.")]
    [InlineData("Open session store.swift, please.", "Open SessionStore.swift, please.")]
    [InlineData("Look at zero zero forty two underscore drop flags dot SQL.", "Look at 0042_drop_flags.sql.")]
    [InlineData("Send the meeting notes dot docx to Ana.", "Send the Meeting notes.docx to Ana.")]
    [InlineData("Open user guide version two dot P D F.", "Open user_guide_v2.pdf.")]
    [InlineData("Use photo dot jpeg.", "Use photo.jpg.")]
    // What the three speech engines made of a file name, from real recordings.
    [InlineData("I think package Jason still pins it.", "I think package.json still pins it.")]
    [InlineData("Check the version in package Jason.", "Check the version in package.json.")]
    [InlineData("Update the README MD with it.", "Update the README.md with it.")]
    [InlineData("Attached is invoice March PDF, payable now.", "Attached is invoice_march.pdf, payable now.")]
    [InlineData("Port the logic from old sync.abi.", "Port the logic from old_sync.rb.")]
    [InlineData("Write a test for invoice pass at.go first.", "Write a test for invoice_parser.go first.")]
    [InlineData("Use P&L draft dot xlsx.", "Use PnL-draft.xlsx.")]
    // What the AI polish made of one.
    [InlineData("Why does `session-store.swift` fail?", "Why does SessionStore.swift fail?")]
    public void WritesTheVisibleName(string said, string pasted) => Assert.Equal(pasted, Write(said));

    [Fact]
    public void BringsBackANumberTheAiPolishTookOut() =>
        Assert.Equal(
            "Add a migration to 0042_drop_flags.sql.",
            Write("Add a migration to drop flags.SQL.", before: "Add a migration to 0042 drop flags dot SQL."));

    [Theory]
    [InlineData("Open invoice_april.pdf, not the other one.")]
    [InlineData("Create session_store_tests.swift next.")]
    [InlineData("Open the user guide v3.pdf.")]
    [InlineData("Export the user guide to PDF.")]
    [InlineData("Send me the budget PDF.")]
    [InlineData("The package Jason sent has arrived.")]
    [InlineData("Put it in the session store.")]
    [InlineData("We should rebuild this on Node.js.")]
    [InlineData("Meet me at 9 A.M. at example.com.")]
    [InlineData("Look at stringphoto.png.")]
    [InlineData("Open meeting photo.gif.")]
    public void LeavesOtherWordsAlone(string said) => Assert.Equal(said, Write(said));

    [Fact]
    public void NeverReplacesAWordTheUserSaved()
    {
        Assert.Equal("Open invoice pass at.go.", Write("Open invoice pass at.go.", saved: ["Invoice Pass"]));
        Assert.Equal("Open SessionStore.swift.", Write("Open session store.swift.", saved: ["Swift"]));
        // The saved phrase begins before the place of the file name.
        Assert.Equal("Open my invoice pass at.go.", Write("Open my invoice pass at.go.", saved: ["My Invoice Pass"]));
    }

    [Theory]
    [InlineData("package.JSON", "session store.swift", "package.json", "SessionStore.swift")]
    [InlineData("package.json", "SessionStore.swift", "package.JSON", "session store.swift")]
    public void IsNotHiddenByAWrongSpellingStillInTheBox(string a, string b, string c, string d)
    {
        var names = new ScreenFileNames([a, b, c, d]);
        Assert.Equal(["package.json"], names.Edits("Open package dot JSON.").Select(edit => edit.Shown));
        Assert.Equal(["SessionStore.swift"], names.Edits("Open session store.swift.").Select(edit => edit.Shown));
    }

    [Theory]
    [InlineData("contact.json", "Please contact Jason about it.")]
    [InlineData("settings.json", "Which settings Jason likes is a mystery.")]
    [InlineData("package.json", "I got a new package Jason sent.")]
    [InlineData("package.json", "The large brown package Jason sent arrived yesterday.")]
    [InlineData("front_door.lock", "The front door lock is broken.")]
    [InlineData("api_client.go", "Let the API client go first.")]
    [InlineData("release_notes.pages", "The release notes pages are too long.")]
    [InlineData("a.pdf", "Add a dot. PDF exports take longer.")]
    [InlineData("release_notes.pdf", "Please send the release notes\nPDF exports take longer.")]
    public void LeavesPlainWordsThatSoundLikeAFile(string file, string said) =>
        Assert.Empty(new ScreenFileNames([file]).Edits(said));

    [Fact]
    public void ChangesNothingWhenTwoNamesSoundTheSame() =>
        Assert.Empty(new ScreenFileNames(["session-store.ts", "SessionStore.ts"]).Edits("Open session store dot ts."));

    private static string Write(string said, string? before = null, IReadOnlyCollection<string>? saved = null)
    {
        var text = said;
        foreach (var edit in Window.Edits(said, before, saved).Reverse())
        {
            text = string.Concat(text.AsSpan(0, edit.Span.Start), edit.Shown, text.AsSpan(edit.Span.End));
        }

        return text;
    }
}
