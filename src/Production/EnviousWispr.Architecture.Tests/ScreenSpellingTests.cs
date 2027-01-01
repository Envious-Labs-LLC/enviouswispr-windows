using EnviousWispr.Core.Learning;
using EnviousWispr.Core.Screen;
using EnviousWispr.PostProcessing.Screen;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// Names on screen. When this fails, the person reads a name that they did not say, or the wrong spelling although
/// the right one is on their screen. The tables are the macOS <c>ScreenSpellingTests</c>, with the same inputs, the
/// same answers and the same small dictionary, so both platforms decide alike. Ref: #810.
/// </summary>
public sealed class ScreenSpellingTests
{
    // A small dictionary, so these tests say the same on every PC.
    internal static readonly ScreenWordKnowledge Sample = SampleWords();

    private static ScreenWordKnowledge SampleWords()
    {
        var names = new HashSet<string>(StringComparer.Ordinal)
        {
            "Agnes", "Brian", "Cheng", "Dada", "Daniela", "Danielle", "Don", "Gale", "Golan", "Keller", "Lee", "Naomi",
            "Shane", "Neve", "Reyes",
        };
        var ordinary = ("about am and are ask at be can free gale hi i is lunch me my new on page run shoes sir so spoke " +
            "strong table the today was will with you").Split(' ').ToHashSet(StringComparer.Ordinal);
        return new ScreenWordKnowledge(
            word => ordinary.Contains(word.ToLowerInvariant()),
            word => names.Contains(word) || ordinary.Contains(word.ToLowerInvariant()),
            text => (NonLetters(text).Where(names.Contains).ToHashSet(StringComparer.Ordinal),
                new HashSet<string>(StringComparer.Ordinal)),
            (_, _) => false,
            _ => false);

        static IEnumerable<string> NonLetters(string text) => new string([.. text.Select(c => char.IsLetter(c) ? c : ' ')])
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    private static ScreenSpelling Spelling(ScreenItem[] items) => new(items, codingApp: false, Sample);

    private static ScreenItem[] Mail(string names) => [new(ScreenPart.To, names)];

    private static ScreenItem[] Text(params string[] names) => [.. names.Select(name => new ScreenItem(ScreenPart.Text, name))];

    private static ScreenItem[] Chat(string name) => [new(ScreenPart.Title, $"{name} (DM) - Acme - Slack")];

    // A chat of several people, with what two of them wrote.
    private static ScreenItem[] Group(string title, params string[] writers) =>
        [new(ScreenPart.Title, title), .. writers.Select(writer => new ScreenItem(ScreenPart.Text, $"{writer}: the table is new"))];

    private static string Written(string said, IReadOnlyList<ScreenNameEdit> edits)
    {
        foreach (var edit in edits.Reverse())
        {
            said = string.Concat(said.AsSpan(0, edit.Span.Start), edit.Shown, said.AsSpan(edit.Span.End));
        }

        return said;
    }

    private static LearnedWordCheckDecision Yes(ScreenNameDraft draft, int question, double? score) =>
        new(draft.Questions[question].Id, true, score);

    private static IEnumerable<int> Indices(ScreenNameDraft draft) => Enumerable.Range(0, draft.Questions.Count);

    // Looked up by name, so every case is counted before the run.
    private static readonly Dictionary<string, (ScreenItem[] Items, string Said, string Shown)> SureChanges = new(StringComparer.Ordinal)
    {
        // The greeted name is the receiver, also when it only sounds a little alike.
        ["greeted"] = (Chat("Mehwish Keller"), "Hi Mavis, are you free?", "Hi Mehwish, are you free?"),
        // Another real name was heard, but the engine cannot write the receiver's, and the two sound near.
        ["unwritable"] = (Chat("Ana\u00EFs Keller"), "Hi Agnes, are you free?", "Hi Ana\u00EFs, are you free?"),
        // A group: its title is no person, so the people who wrote decide.
        ["writers"] = (Group("Chat | Launch Team", "Wojciech Nowak", "Bryan Keller"), "Hi Woytek, are you free?", "Hi Wojciech, are you free?"),
        // The same sound, anywhere in the text.
        ["same sound"] = (Text("Bryan Keller"), "Ask Brian about lunch.", "Ask Bryan about lunch."),
        ["brand"] = (Text("The new HOKA shoes"), "My new Hoka shoes.", "My new HOKA shoes."),
        ["digit name"] = (Text("Look at k9s today"), "Open K nine s now.", "Open k9s now."),
        // Three people in one message.
        ["three"] = (Text("Bryan Keller", "Siobhan Reyes", "Wojciech Nowak"), "Ask Brian, Shivon and Voychek about lunch.", "Ask Bryan, Siobhan and Wojciech about lunch."),
        // A mail to two people.
        ["two receivers"] = ([new(ScreenPart.To, "Niamh Reyes, Bryan Keller")], "Hi Neve and Brian, are you free?", "Hi Niamh and Bryan, are you free?"),
        // Two receivers with one sound: the last name says who is meant.
        ["last name decides"] = ([new(ScreenPart.To, "Sean Keller, Shaun Reyes")], "Hi Shawn Reyes, are you free?", "Hi Shaun Reyes, are you free?"),
        // The last name of a receiver, with and without a title. The title stays.
        ["title mr"] = (Mail("Vincenzo Cipollina"), "Dear Mr. Kipolina, are you free?", "Dear Mr. Cipollina, are you free?"),
        ["title miss"] = (Mail("Vincenzo Cipollina"), "Hi Miss Kipolina, are you free?", "Hi Miss Cipollina, are you free?"),
        ["no title"] = (Mail("Vincenzo Cipollina"), "Hi Kipolina, are you free?", "Hi Cipollina, are you free?"),
        ["mister"] = (Mail("Vincenzo Cipollina"), "I spoke with Mister Kipolina today.", "I spoke with Mister Cipollina today."),
        // One half of the full name was said right.
        ["first half right"] = (Text("Rohan Datta"), "I spoke with Rohan Dada today.", "I spoke with Rohan Datta today."),
        ["second half right"] = (Mail("Leigh Anne Reyes"), "I spoke with Lee Reyes today.", "I spoke with Leigh Reyes today."),
    };

    public static TheoryData<string> SureChangeCases()
    {
        var data = new TheoryData<string>();
        foreach (var label in SureChanges.Keys)
        {
            data.Add(label);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(SureChangeCases))]
    public void ChangesThatNeedNoQuestion(string label)
    {
        var (items, said, shown) = SureChanges[label];
        var spelling = Spelling(items);

        var edits = spelling.Finish(spelling.Draft(said, []), []);

        Assert.Equal(shown, Written(said, edits));
    }

    // Looked up by name, so every case is counted before the run.
    private static readonly Dictionary<string, (ScreenItem[] Items, string Said, string[] Saved)> AsSaid = new(StringComparer.Ordinal)
    {
        // A saved word: not changed, not even when it is greeted or was heard with its number as a word, and not
        // asked about.
        ["saved"] = (Text("Bryan Keller"), "Ask Brian about lunch.", ["Brian"]),
        ["saved greeted"] = (Chat("Mehwish Keller"), "Hi Mavis, are you free?", ["Mavis"]),
        ["saved digits"] = (Text("Look at k9s today"), "Open K nine s now.", ["K9s"]),
        ["saved close"] = (Text("Joaquin Keller"), "Ask Joakim about lunch.", ["Joakim"]),
        // No part of a saved phrase either.
        ["phrase greeted"] = (Chat("Bryan Keller"), "Hi Brian Keller, are you free?", ["Brian Keller"]),
        ["phrase same"] = (Text("Bryan Kessler"), "Ask Brian Keller about lunch.", ["Brian Keller"]),
        ["phrase alike"] = (Text("Joaquin Reyes"), "Ask Joakim Keller about lunch.", ["Joakim Keller"]),
        // Both spellings are visible, so the heard one may be meant.
        ["both visible"] = (Text("Bryan Keller", "Brian Reyes"), "Ask Brian about lunch.", []),
        // Another real name is another person.
        ["other person greeted"] = (Chat("Danielle Reyes"), "Hi Daniela, are you free?", []),
        ["other person"] = (Text("Danielle Reyes"), "I spoke with Daniela today.", []),
        ["other person far"] = (Chat("Siobhan Reyes"), "Hi Sean, are you free?", []),
        // Also when the engine cannot write the receiver's name, but the two do not sound near.
        ["not near"] = (Chat("Niamh Reyes"), "Hi Naomi, are you free?", []),
        // Two people who wrote in the group fit.
        ["two writers"] = (Group("launch (Channel) - Acme - Slack", "Sean Keller", "Shaun Reyes"), "Hi Shawn, are you free?", []),
        // Two receivers fit equally well.
        ["two receivers"] = ([new(ScreenPart.To, "Sean Keller, Shaun Reyes")], "Hi Shawn, are you free?", []),
        // "page 90" sounds like Paige, and a yes would delete the number.
        ["page"] = (Text("Paige Keller"), "I am on page 90, so ask me today.", []),
        ["90 page"] = (Chat("Paige Keller"), "My new table, 90 page, is with you.", []),
        // A normal word in small letters, and more than one of a visible thing.
        ["gale"] = (Text("Gayle Keller"), "The gale was strong today.", []),
        ["hokas"] = (Text("The new HOKA shoes"), "My new Hokas.", []),
        // Somebody else, with a title.
        ["miss brown"] = (Mail("James Price"), "Hi Miss Brown, are you free?", []),
        ["mr rogers"] = (Mail("Maria Keller"), "Dear Mr. Rogers, are you free?", []),
        // One half was said right, but the other one is another person, a saved word, or fits two people.
        ["half other"] = (Text("Rohan Datta"), "I spoke with Rohan Keller today.", []),
        ["half saved"] = (Text("Rohan Datta"), "I spoke with Rohan Dada today.", ["Dada"]),
        ["half two"] = (Text("Rohan Datta", "Rowan Dada"), "I spoke with Rohan Dada today.", []),
        ["half danielle"] = (Text("Daniela Reyes"), "I spoke with Danielle Reyes today.", []),
        ["half shane"] = (Text("Shawn Keller"), "I spoke with Shane Keller today.", []),
    };

    public static TheoryData<string> AsSaidCases()
    {
        var data = new TheoryData<string>();
        foreach (var label in AsSaid.Keys)
        {
            data.Add(label);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(AsSaidCases))]
    public void TheTextStaysAsSaidAndNothingIsAsked(string label)
    {
        var (items, said, saved) = AsSaid[label];
        var spelling = Spelling(items);

        var draft = spelling.Draft(said, saved);

        Assert.Equal(said, draft.Text);
        Assert.Empty(draft.Questions);
        Assert.Empty(spelling.Finish(draft, []));
    }

    // A word the person saved, or the app learned from this screen, is on screen itself. It must be written there too:
    // learning a name once stopped the app from writing it. Port of the macOS table for #5772.
    [Theory]
    [InlineData("Caoimhe Gallagher|Wojciech Nowak", "Hi Quiva. The table is new.", "Caoimhe", "Hi Caoimhe. The table is new.")]
    [InlineData("Caoimhe Gallagher|Wojciech Nowak", "Hi Voychek. The table is new.", "Wojciech", "Hi Wojciech. The table is new.")]
    [InlineData("Look at k9s today", "Open K nine s now.", "k9s", "Open k9s now.")]
    [InlineData("Siobhan Kessler", "Ask Shivon Kesler today.", "Siobhan Kessler", "Ask Siobhan Kessler today.")]
    [InlineData("Rohan Datta", "I spoke with Rohan Dada today.", "Rohan Datta", "I spoke with Rohan Datta today.")]
    [InlineData("Rohan Datta", "I spoke with Rohan Dada today.", "Datta", "I spoke with Rohan Datta today.")]
    // Another saved word that sounds the same may be the one that was said.
    [InlineData("Caoimhe Gallagher|Wojciech Nowak", "Hi Quiva. The table is new.", "Queeva", "Hi Quiva. The table is new.")]
    [InlineData("Caoimhe Gallagher|Wojciech Nowak", "Hi Quiva. The table is new.", "Caoimhe|Queeva", "Hi Quiva. The table is new.")]
    public void ASavedWordThatIsOnScreenIsWrittenLikeAnyOtherName(string visible, string said, string saved, string shown)
    {
        var spelling = Spelling(Text(visible.Split('|')));

        var edits = spelling.Finish(spelling.Draft(said, saved.Split('|')), []);

        Assert.Equal(shown, Written(said, edits));
    }

    [Theory]
    [InlineData(0.9, 0.5, "Ask Sean about lunch.")]
    // The surest yes is for the name that was not saved, so the saved one may not win either.
    [InlineData(0.5, 0.9, "Ask Shawn about lunch.")]
    [InlineData(0.9, 0.95, "Ask Shawn about lunch.")]
    public void ASavedNameBesideAnotherOfTheSameSoundNeedsTheSurestYes(double sean, double shaun, string shown)
    {
        const string said = "Ask Shawn about lunch.";
        var spelling = Spelling(Text("Sean Keller", "Shaun Reyes"));
        var draft = spelling.Draft(said, ["Sean"]);
        Assert.Equal(["Sean", "Shaun"], draft.Questions.Select(question => question.Word).Order().Distinct());

        var answers = Indices(draft).Select(i => Yes(draft, i, draft.Questions[i].Word == "Sean" ? sean : shaun)).ToList();

        Assert.Equal(shown, Written(said, spelling.Finish(draft, answers)));
    }

    // The AI polish made list lines of the spoken sentences. The name check learned on spoken sentences, so it reads
    // what was said; the change still goes into the polished text.
    [Theory]
    [InlineData("- Ask Joakim about it.", "Second, ask Joakim about it.", "Second, ask Joakim about it.")]
    // The same misspelling twice: each one in its own sentence.
    [InlineData("- Joakim is free.\n- Ask Joakim.", "First, Joakim is free. Second, ask Joakim.", "First, Joakim is free.|Second, ask Joakim.")]
    // The polish gave the name its capital.
    [InlineData("- Joakim is free.", "And then joakim is free.", "And then joakim is free.")]
    // A sentence the polish left alone is asked about as it stands.
    [InlineData("Ask Joakim about it. Thanks.", "Ask Joakim about it. Um, thanks.", "Ask Joakim about it.")]
    // Said twice and written once, or not said like this at all: nobody knows which place it was.
    [InlineData("- Ask Joakim.", "Ask Joakim. No, ask Joakim.", "- Ask Joakim.")]
    [InlineData("- Ask Joakim.", "Second, ask Walkin.", "- Ask Joakim.")]
    [InlineData("- Ask Joakim.", null, "- Ask Joakim.")]
    public void AWordNobodyKnowsIsJudgedInTheSentenceThatWasSaid(string written, string? before, string contexts)
    {
        var spelling = Spelling(Text("Joaquin Keller"));

        var draft = spelling.Draft(written, [], before: before);

        Assert.Equal(contexts.Split('|'), draft.Questions.OrderBy(question => question.RangeStart).Select(question => question.ContextText));
        Assert.All(draft.Questions, question => Assert.Equal("Joakim", question.OriginalSpan, ignoreCase: true));
        var edits = spelling.Finish(draft, [.. Indices(draft).Select(i => Yes(draft, i, 0.99))]);
        Assert.Equal(written.Replace("Joakim", "Joaquin", StringComparison.Ordinal), Written(written, edits));
    }

    [Fact]
    public void ARealNameIsJudgedInTheTextThatIsWritten()
    {
        var draft = Spelling(Text("Bryan Kessler"))
            .Draft("- Ask Bryan Keller about it.", [], before: "Second, ask Bryan Keller about it.");

        Assert.Equal("- Ask Bryan Keller about it.", draft.Questions[0].ContextText);
    }

    [Fact]
    public void TwoPeopleWithOneSoundNeedAYesForJustOneOfThem()
    {
        var spelling = Spelling(Text("Sean Keller", "Shaun Reyes"));
        var draft = spelling.Draft("Ask Shawn about lunch.", []);
        Assert.Equal("Ask Shawn about lunch.", draft.Text);
        Assert.Equal(["Sean", "Shaun"], draft.Questions.Select(question => question.Word).Order().Distinct());
        Assert.Empty(spelling.Finish(draft, []));

        foreach (var (sean, shaun, shown) in new (double, double, string[])[] { (0.9, 0.5, ["Sean"]), (0.5, 0.9, ["Shaun"]), (0.9, 0.95, []) })
        {
            var answers = Indices(draft).Select(i => Yes(draft, i, draft.Questions[i].Word == "Sean" ? sean : shaun)).ToList();
            Assert.Equal(shown, spelling.Finish(draft, answers).Select(edit => edit.Shown));
        }
    }

    [Fact]
    public void TwoYesAnswersForTheSameWordsTheSurestWins()
    {
        var spelling = Spelling(Text("Joaquin Keller", "Joachim Reyes"));
        var draft = spelling.Draft("Ask Joakin about lunch.", []);
        Assert.Equal(["Joachim", "Joaquin"], draft.Questions.Select(question => question.Word).Order().Distinct());

        foreach (var (joaquin, joachim, shown) in new[] { (0.98, 0.99, "Joachim"), (0.99, 0.98, "Joaquin") })
        {
            var answers = Indices(draft).Select(i => Yes(draft, i, draft.Questions[i].Word == "Joaquin" ? joaquin : joachim)).ToList();
            Assert.Equal([shown], spelling.Finish(draft, answers).Select(edit => edit.Shown));
        }
    }

    [Theory]
    // Another sound.
    [InlineData("Joaquin Keller", "Ask Joakim about lunch.", "Joakim", 0.98, true)]
    [InlineData("Joaquin Keller", "Ask Joakim about lunch.", "Joakim", 0.97, false)]
    [InlineData("Joaquin Keller", "Ask Joakim about lunch.", "Joakim", null, false)]
    // The same sound, of a word that is also an ordinary one.
    [InlineData("Gayle Keller", "Ask Gale about lunch.", "Gale", 0.8, true)]
    [InlineData("Gayle Keller", "Ask Gale about lunch.", "Gale", 0.79, false)]
    // Several words that together sound like the name.
    [InlineData("Zedify is new", "Ask Zed if I can run it.", "Zed if I", 0.55, true)]
    [InlineData("Zedify is new", "Ask Zed if I can run it.", "Zed if I", 0.54, false)]
    // Another sound, but the other half of the full name was said.
    [InlineData("Bryan Kessler", "Ask Bryan Keller about lunch.", "Keller", 0.55, true)]
    [InlineData("Bryan Kessler", "Ask Bryan Keller about lunch.", "Keller", 0.54, false)]
    public void HowSureTheNameCheckMustBe(string shown, string said, string heard, double? score, bool changes)
    {
        var spelling = Spelling(Text(shown));
        var draft = spelling.Draft(said, []);
        var question = draft.Questions[0];
        Assert.Equal(heard, question.OriginalSpan);

        var edits = spelling.Finish(draft, [Yes(draft, 0, score)]);

        Assert.Equal(changes ? [heard] : Array.Empty<string>(), edits.Select(edit => edit.Heard));
    }

    [Fact]
    public void AReceiverOfTheMailNeedsALessSureYes()
    {
        var zeqja = Mail("Angela Zeqja");
        (ScreenItem[] Items, string Said, string Heard, double Sure)[] cases =
        [
            // Heard in pieces, but only for a receiver.
            (zeqja, "I spoke with Zek Shaw today.", "Zek Shaw", 0.95),
            (Text("Angela Zeqja"), "I spoke with Zek Shaw today.", "Zek Shaw", 0.9734),
            // After a title a word that nobody knows is a name. The title alone changes nothing.
            (zeqja, "I spoke with Miss Zexua today.", "Zexua", 0.8),
            (zeqja, "Hi, Miss Zek Shaw. Are you free?", "Zek Shaw", 0.8),
            (Text("Angela Zeqja"), "I spoke with Miss Zexua today.", "Zexua", 0.9734),
            // "Sir" can also be the first piece of a name.
            (Chat("Serdar Keller"), "Hi Sir Dar, are you free?", "Sir Dar", 0.9734),
        ];
        foreach (var (items, said, heard, sure) in cases)
        {
            var spelling = Spelling(items);
            var draft = spelling.Draft(said, []);
            Assert.Equal(said, draft.Text);
            var question = Indices(draft).First(i => draft.Questions[i].OriginalSpan == heard);
            foreach (var (score, expected) in new (double, string[])[] { (sure, [heard]), (sure - 0.001, []) })
            {
                var edits = spelling.Finish(draft, [Yes(draft, question, score)]);
                Assert.Equal(expected, edits.Select(edit => edit.Heard));
            }
        }
    }

    [Theory]
    [InlineData("Hi Miss Zek Shaw,\n\nthank you for your help. See you soon.", "Hi Miss Zek Shaw,\n\nthank you for your help.")]
    [InlineData("Hi, Miss Zek Shaw.\n\nThank you for your help.", "Hi, Miss Zek Shaw.")]
    [InlineData("Hi Miss Zek Shaw,", "Hi Miss Zek Shaw,")]
    [InlineData("Thanks to Miss Zek Shaw\nand her team.", "Thanks to Miss Zek Shaw")]
    public void TheCheckReadsOnAfterTheCommaOfAGreetingAndStopsAtTheEndOfASentence(string said, string context)
    {
        var question = Spelling(Mail("Angela Zeqja")).Draft(said, []).Questions[0];

        Assert.Equal(context, question.ContextText);
    }

    [Fact]
    public void OnlyATitleMakesTheCheckOfAReceiverEasierNotTheVerb()
    {
        var spelling = Spelling(Mail("Angela Zeqja"));
        double Limit(string said) => spelling.Draft(said, []).SureEnough[0];

        Assert.True(Limit("I spoke with Miss Zexua today.") < Limit("I miss Zexua today."));
    }

    [Theory]
    [InlineData("Hi Yosung, thank you.")]
    [InlineData("Hi Yosung,\n\nthank you.")]
    public void AGreetingIsNoPieceOfAName(string said)
    {
        var draft = Spelling(Mail("Peter Hyosung")).Draft(said, []);

        Assert.DoesNotContain(draft.Questions, question => question.OriginalSpan.StartsWith("Hi", StringComparison.Ordinal));
    }

    // Real ordinary words: a subject or a button with such a heading once put its capitals on the spoken words.
    [Theory]
    [InlineData("Re: Your Weekly Check-In", "Thank you for the check-in.")]
    [InlineData("Re: Your Weekly Check-In", "Thank you for the check in.")]
    [InlineData("Sign-In", "Please sign-in again.")]
    public void AHeadingOfOrdinaryWordsJoinedByAHyphenIsNoName(string shown, string said)
    {
        var spelling = new ScreenSpelling(Text(shown), codingApp: false, ScreenWordKnowledge.English(word => word == "table")!);
        var draft = spelling.Draft(said, []);

        Assert.Equal(said, Written(said, spelling.Finish(draft, [])));
    }

    [Fact]
    public void AHyphenatedNameIsStillWrittenAsShown()
    {
        const string said = "I spoke with mei-ling today.";
        var spelling = new ScreenSpelling(
            Text("Mei-Ling Reyes"), codingApp: false, ScreenWordKnowledge.English(word => word == "table")!);
        var draft = spelling.Draft(said, []);

        Assert.Equal("I spoke with Mei-Ling today.", Written(said, spelling.Finish(draft, [])));
    }

    // A change over two lines would delete a break the user said; on Windows every spoken break is kept (#788).
    [Theory]
    [InlineData("Leanne Keller", "Please ask Lee\n\nAnne about it.")]
    [InlineData("Siobhan Keller", "Please ask Shiv\non about it.")]
    public void ANameIsNeverJoinedAcrossALineBreak(string visible, string said)
    {
        var spelling = Spelling(Text(visible));
        var draft = spelling.Draft(said, []);

        Assert.Equal(said, draft.Text);
        Assert.Empty(draft.Questions);
        Assert.Empty(spelling.Finish(draft, []));
    }

    [Fact]
    public void AGreetedNameInPiecesStaysWhenALineBreakStandsBetweenThem()
    {
        const string said = "Happy to, may\nwish, I'll pick them up.";
        var spelling = Spelling(Mail("Mehwish Keller"));
        var draft = spelling.Draft(said, []);

        Assert.DoesNotContain("Mehwish", draft.Text, StringComparison.Ordinal);
        Assert.Empty(spelling.Finish(draft, []));
    }

    [Fact]
    public void OneHalfWasSaidRightButTheOtherHalfStaysWithoutAYes()
    {
        var datta = Text("Rohan Datta");
        (ScreenItem[] Items, string Said, string[] Saved)[] cases =
        [
            // Two visible people fit, a saved name, and two entries of a list.
            (Text("Rohan Datta", "Rohan Dhata"), "I spoke with Rohan Dada today.", []),
            (datta, "I spoke with Rohan Dada today.", ["Rohan Dadda"]),
            (datta, "Rohan\nDada", []),
            // The verb opens a sentence or a line.
            (Text("Will Datta"), "Will Dada come?", []),
            (Text("Will Datta"), "Hi Angela,\n\nWill Dada come?", []),
            (Text("Will Datta"), "Hi Angela, Will Dada come?", []),
            (Text("Will Datta"), "Hi Angela - Will Dada come?", []),
            (Text("Rohan Sear"), "I spoke with Rohan Sir today.", []),
        ];
        foreach (var (items, said, saved) in cases)
        {
            var spelling = Spelling(items);
            Assert.Empty(spelling.Finish(spelling.Draft(said, saved), []));
        }
    }

    [Theory]
    [InlineData("Dawn Golon", "I spoke with Don Golan today.")]
    [InlineData("Dawn Hendricks", "I spoke with Don Hen Drix today.")]
    public void AYesAboutOneHalfAlsoDecidesTheOtherHalf(string receiver, string said)
    {
        var spelling = Spelling(Mail(receiver));
        var draft = spelling.Draft(said, []);
        var answers = Indices(draft).Where(i => draft.Questions[i].Word != "Dawn").Select(i => Yes(draft, i, 0.99)).ToList();

        var edits = spelling.Finish(draft, answers);

        Assert.Equal($"I spoke with {receiver} today.", Written(said, edits));
    }

    [Fact]
    public void ARealFirstNameWasNotMisread()
    {
        var draft = Spelling(Text("Cemal Reyes")).Draft("Ask Kemal about lunch.", []);

        Assert.Equal("Ask Kemal about lunch.", draft.Text);
    }

    [Fact]
    public void TheSameMisspellingTwiceGetsOneSpelling()
    {
        var spelling = Spelling(Text("Joaquin Keller"));
        const string said = "Ask Joakim about lunch. Joakim is free.";
        var draft = spelling.Draft(said, []);
        Assert.NotEmpty(draft.Questions);

        var edits = spelling.Finish(draft, [Yes(draft, 0, 0.99)]);

        Assert.Equal("Ask Joaquin about lunch. Joaquin is free.", Written(said, edits));
    }

    [Fact]
    public void AProtectedPlaceIsNeverTouched()
    {
        (ScreenItem[] Items, string Said, string Name)[] cases =
        [
            (Text("Bryan Keller"), "Ask Brian about lunch.", "Brian"),
            (Text("Joaquin Keller"), "Ask Joakim about lunch.", "Joakim"),
            (Chat("Mehwish Keller"), "Hi Mavis, are you free?", "Mavis"),
        ];
        foreach (var (items, said, name) in cases)
        {
            var start = said.IndexOf(name, StringComparison.Ordinal);
            var spelling = Spelling(items);
            var draft = spelling.Draft(said, [], [new ScreenSpan(start, start + name.Length)]);
            Assert.Equal(said, draft.Text);
            Assert.Empty(draft.Questions);
            Assert.Empty(spelling.Finish(draft, []));
        }
    }

    [Fact]
    public void RangesArePlacesInTheGivenTextAlsoAfterAnEarlierChangeOfAnotherLength()
    {
        var spelling = Spelling(Text("Siobhan Keller", "Joaquin Reyes"));
        const string said = "\U0001F469\u200D\U0001F469\u200D\U0001F467 Ask Shivon and Joakim about lunch \U0001F35C.";
        var draft = spelling.Draft(said, []);
        Assert.Equal("\U0001F469\u200D\U0001F469\u200D\U0001F467 Ask Siobhan and Joakim about lunch \U0001F35C.", draft.Text);
        Assert.Single(draft.Questions);

        var edits = spelling.Finish(draft, [Yes(draft, 0, 0.99)]);

        Assert.Equal(["Shivon", "Joakim"], edits.Select(edit => edit.Heard));
        Assert.Equal(["Shivon", "Joakim"], edits.Select(edit => said[edit.Span.Start..edit.Span.End]));
        Assert.Equal("\U0001F469\u200D\U0001F469\u200D\U0001F467 Ask Siobhan and Joaquin about lunch \U0001F35C.", Written(said, edits));
    }

    [Fact]
    public void TheSoundsThatTheNameCheckGets()
    {
        var same = ScreenNameSound.Compare("zed if I", "Zedify");
        Assert.Equal(1, same.Likeness);
        Assert.Equal(same.Heard, same.Shown);
        Assert.True(same.SameConsonants);

        var other = ScreenNameSound.Compare("Marcus", "Zedify");
        Assert.True(other.Likeness < 0.5);
        Assert.False(other.SameConsonants);
    }

    /// <summary>
    /// When this fails, a visible name that sounds like the heard one is missed, or another one is written. These
    /// words use every letter rule at least once. The readings are those of the macOS test.
    /// </summary>
    [Fact]
    public void EachWordHasTheReadingsThatTheLimitsWereChosenWith()
    {
        const string table =
            "Adobe: adObE adOb; " +
            "Agnieszka: agnyeSka agnEeSka agnEszka agnESka anEszka anESka aJnEszka aJnESka agnEstska anEstska; " +
            "Aoi: owE aOE E; Ashley: aSlE aSlI; Ashling: aSlin aSliN aSlinJ; Augh: o oJ Og OJ; Aye: Ae Ie I; " +
            "Ay\u015Fe: AS IS As Is; Becker: beker betsker beCker; " +
            "Bj\u00F6rk: byork bJurk bEurk burk bzurk bJork bEork bork bzork; Cate: kAt tsAt CAt; " +
            "Christopher: kristofer Sristofer tSristofer Cristofer; Dhruv: drUv druv; Doughty: dOtE dUJtE; " +
            "Dvo\u0159\u00E1k: dvorZak dvorzak vorzak dvozak dvorJak dvoJak dvortSak dvotSak dvorak; Eau: O eO; " +
            "Eigh: A Eg Ag EJ AJ Ig IJ; Eli: ElI; Erdo\u011Fan: erdOn erdowan erdogan erdoJan; Fitch: fiC fitS fitk; " +
            "Genevieve: Jen@vEv zonvEev JenevEv; Ghosh: gOS goS JoS; Gli: glE lE JlE; Heidi: hEdE hAdE hIdE; " +
            "Huawei: wowA huoI huavI huoE huavE huoA huavA; Hussain: husAn husIn; Iew: U Ev Ew; " +
            "Iva\u0148: Evan ivanE ivan; Izaak: Iz@k izak itsak izok itsok; Joanna: yOna JOana yOana hOana zOana; " +
            "Jo\u00E3o: Zow zwow Jwow JOnO yOnO hOnO zOnO JO yO hO zO; " +
            "J\u016Fza: JUza yUza hUza zUza JUtsa yUtsa hUtsa tSUtsa Juza yuza huza zuza; " +
            "Kami\u0144ska: kaminiska kaminska; Knightley: knItlE kniJtlE nItlE niJtlE knItlI kniJtlI nItlI niJtlI; " +
            "Kova\u010Di\u0107: kovaCiC kovaSiS kovakik kovatSitS kovasik kovatsits; Maeve: mAv maEv; " +
            "Monroe: monrO monru; Mu\u00F1oz: mUnEoz munEoz munEots munoz munots; M\u00FCller: mUler mUyer muler muyer; " +
            "M\u0105dry: mondrE madrE; Niamh: nEv nEam nEav; Nkosi: nkosE enkosE; Phelps: felps fels; " +
            "Phoebe: fEbE fOEb fUb; Qiu: CU CEo kEu CEu; Quinn: kwin Cuin; " +
            "Siobhan: Siv@n sEoban Soban sEovan Sovan; S\u00F8ren: sor@n sern suren soren; Thryve: TrIv trIv; " +
            "Tsch: tsC tS C tsS S tsk k tstS; Txt: tkst tSt tzt Tt; V\u011Bra: vEera vera; " +
            "Wa\u0142\u0119sa: woensa vavensa walesa valesa; White: wIt vIt; Wright: rIt vrIt riJt vriJt; Yves: Ev ives; " +
            "\u00C5sa: Osa osa asa; \u00DE\u00F3r: TUr tUr Tor tor; \u0110or\u0111e: JorJ yorEe hor zorz dord; \u0152uvre: Oeuvr uvr Uivr; " +
            "\u015Awiatek: SwEatek SvEatek swEatek svEatek; \u0160\u00E1rka: Sarka sarka; " +
            "\u0162urcanu: tsurkanu tsurtsanu tsurCanu turkanu turtsanu turCanu; " +
            "\u0179rebak: zrebak Jrebak tSrebak tsrebak; \u017Buk: zuk Juk tSuk tsuk; \u017Di\u017Eek: zizek JiJek tSitSek tsitsek; " +
            "\u021Aepe\u0219: tsepeS tepes";
        var words = table.Split("; ").Select(entry => entry.Split(": ")).ToList();
        Assert.Equal(67, words.Count);
        var wrong = words
            .Select(word => (Word: word[0], Expected: word[1],
                Actual: string.Join(' ', ScreenNameSound.Readings(word[0]).Select(reading => reading.Text))))
            .Where(entry => entry.Expected != entry.Actual)
            .ToList();

        Assert.Empty(wrong);
    }
}
