using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// #656: the number that was said is the number that is typed, and no word disappears. When this fails, a
/// dictated "40, 20, 10 percent" is typed "70%", or "a coupon and twenty dollars" loses its "and".
/// The list and "and" rows are the macOS app's test sentences (its #4632, #5610 and #2874).
/// </summary>
public sealed class WrongNumberTests
{
    [Theory]
    // Numbers said one after another are never added up.
    [InlineData("this 40, 20, 10 percent is arbitrary", "this 40, 20, 10% is arbitrary")]
    [InlineData("prices were 40, 20, 10 dollars", "prices were 40, 20, $10")]
    [InlineData("the split is 40 20 10 percent", "the split is 40 20 10 percent")]
    [InlineData("two thousand and three thousand people", "two thousand and three thousand people")]
    [InlineData("prices were 45 5 dollars", "prices were 45 5 dollars")]
    [InlineData("between one thousand and two thousand dollars", "between 1,000-2,000 dollars")]
    [InlineData("It costs between 10 and 20 dollars.", "It costs between 10-20 dollars.")]
    [InlineData("it cost 100 and 5 dollars", "it cost $105")]
    [InlineData("about two thousand 500 dollars", "about $2,500")]
    // The speaker's "and" stays.
    [InlineData("he gave me a card and five dollars", "he gave me a card and $5")]
    [InlineData("a quarter and five cents", "a quarter and $0.05")]
    [InlineData("Rate it one to ten and tell me why.", "Rate it 1-10 and tell me why.")]
    [InlineData("Pages 3 to 7 and 9.", "Pages 3-7 and 9.")]
    [InlineData("Sizes 6 to 10 and 12 to 14.", "Sizes 6-10 and 12-14.")]
    [InlineData("on June second nineteen ninety and we left", "on June 2, 1990 and we left")]
    [InlineData("January fifth and twenty twenty six", "January fifth and 2026")]
    [InlineData("between nine and eleven a m", "between nine and 11:00 AM")]
    [InlineData("two thousand and twenty percent", "2020%")]
    // After "from", "to" is a change as often as a range: both ends in digits, the word kept.
    [InlineData("Upgrade from 16 to 17 on the box.", "Upgrade from 16 to 17 on the box.")]
    [InlineData("From twenty nineteen to twenty twenty four.", "From 2019 to 2024.")]
    [InlineData("from sixteen to seventeen", "from 16 to 17")]
    [InlineData("from version 16 to 17", "from version 16 to 17")]
    [InlineData("from 10 000 to 20 000", "from 10 000 to 20 000")]
    [InlineData("twenty nineteen to twenty twenty four", "2019-2024")]
    [InlineData("Between 1990 and 2000", "Between 1990-2000")]
    // One "hundred" shared by two numbers can be read two ways, so the words stay.
    [InlineData("two or three hundred", "two or three hundred")]
    [InlineData("between two and three hundred dollars", "between two and three hundred dollars")]
    [InlineData("two to three thousand users", "two to three thousand users")]
    [InlineData("five to one hundred", "5-100")]
    [InlineData("between ten and two hundred", "between 10-200")]
    // A clock time needs more than "one am".
    [InlineData("Which one am I supposed to use?", "Which one am I supposed to use?")]
    [InlineData("The call is at one am I think", "The call is at 1:00 AM I think")]
    // A count after a date is not its year, and a duration is not an ordinal.
    [InlineData("On March third twenty five people came.", "On March third 25 people came.")]
    [InlineData("on March third twenty twenty five", "on March 3, 2025")]
    [InlineData("on May fifth two thousand and twenty six", "on May 5, 2026")]
    [InlineData("A thirty second track", "A thirty second track")]
    [InlineData("a twenty second nap", "a twenty second nap")]
    [InlineData("the twenty second song", "the 22nd song")]
    [InlineData("sixty second warning", "60 second warning")]
    [InlineData("on the twenty second floor", "on the 22nd floor")]
    [InlineData("a twenty second birthday party", "a twenty second birthday party")]
    // Small ones.
    [InlineData("A hundred people came.", "100 people came.")]
    [InlineData("add my two cents", "add my two cents")]
    [InlineData("Oh one more thing.", "Oh one more thing.")]
    [InlineData("the code is oh seven", "the code is 07")]
    [InlineData("the nineteen eighties", "the 1980s")]
    [InlineData("the early twenty twenties", "the early 2020s")]
    [InlineData("I deposited nineteen fifties", "I deposited 19 fifties")]
    [InlineData("two four oh seven point one two three", "2407.123")]
    [InlineData("two four oh seven dot one two three", "2407.123")]
    [InlineData("oh point five is fine", "oh point five is fine")]
    [InlineData("Between five and ten dollars is fine.", "Between 5-10 dollars is fine.")]
    [InlineData("Negative point five five five", "Negative 0.555")]
    public void TheNumberSaidIsTheNumberTyped(string said, string typed) =>
        Assert.Equal(typed, InverseTextNormalizer.Normalize(said));

    // What the number rules already wrote right, as they wrote it before #656.
    [Theory]
    [InlineData("call 212 555 0147", "call 212-555-0147")]
    [InlineData("at three thirty p m", "at 3:30 PM")]
    [InlineData("in nineteen eighty four", "in 1984")]
    [InlineData("May third two thousand and five", "May 3, 2005")]
    [InlineData("zero point five", "0.5")]
    [InlineData("two point five million", "2.5 million")]
    [InlineData("version two point one point three", "version 2.1 point three")]
    [InlineData("one hundred and five", "105")]
    [InlineData("two thousand and five", "2005")]
    [InlineData("one thousand two hundred dollars and five cents", "$1,200.05")]
    public void WhatWasRightStaysRight(string said, string typed) =>
        Assert.Equal(typed, InverseTextNormalizer.Normalize(said));

    [Theory]
    [InlineData("de", "Die Seiten 3 bis 7 und 9.")]
    [InlineData("de", "between one thousand and two thousand dollars")]
    [InlineData("fr", "from five to ten, two or three hundred, the nineteen eighties")]
    public async Task NoEnglishRuleReachesAnotherLanguage(string language, string said)
    {
        var result = await PatientPipeline.Create().ProcessAsync(new DeterministicTextRequest(
            new Transcript(DictationSessionId.Create(), said, WhisperModelIds.Final, DetectedLanguage: language),
            [],
            DeterministicTextOptions.From(DictationPreferences.Default)));

        Assert.Equal(said, result.Output.Text);
    }

    [Theory]
    [InlineData("Slash prices before Friday.", "Slash prices before Friday.")]
    [InlineData("Please slash costs.", "Please slash costs.")]
    [InlineData("slash costs command", "/costs command")]
    [InlineData("slash clear", "/clear")]
    public void TheVerbSlashStaysAWord(string said, string typed) =>
        Assert.Equal(typed, InverseTextNormalizer.Normalize(said, spokenPunctuation: false, spokenSymbols: true, out _));
}
