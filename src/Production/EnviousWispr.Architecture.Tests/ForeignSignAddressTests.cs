using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Pipeline;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// A short dictated address in another language with Language on automatic. When this fails, the user sees
/// "bewerbung at nordwerk punkt com" typed as words, or an "@" put into an English sentence. All made up. Ref: #782.
/// </summary>
public sealed class ForeignSignAddressTests
{
    private const string Parakeet = ParakeetModelIds.Final + ":cpu:isolated";

    [Theory]
    // No language found: the address is written and the rest stays.
    [InlineData("bewerbung at nordwerk punkt com um 14 Uhr 30", null, "bewerbung@nordwerk.com um 14 Uhr 30")]
    [InlineData("factures arobase elec-dubois point fr 25", null, "factures@elec-dubois.fr 25")]
    [InlineData("curriculum chiocciola azienda punto com 25", null, "curriculum@azienda.com 25")]
    [InlineData("redactie apenstaartje krant punt org 25", null, "redactie@krant.org 25")]
    [InlineData("geral arroba padaria ponto pt 25", null, "geral@padaria.pt 25")]
    [InlineData("Mi correo: carmen arroba telefonica.net.", null, "Mi correo: carmen@telefonica.net.")]
    // No English rule reads inside what was written.
    [InlineData("info2 arroba web24 punto es", null, "info2@web24.es")]
    [InlineData("one-two arroba seven-eleven punto com", null, "one-two@seven-eleven.com")]
    // Spoken punctuation, and a command of #757 after the address, which runs once.
    [InlineData("bewerbung at nordwerk punkt com period", null, "bewerbung@nordwerk.com.")]
    [InlineData("bewerbung at nordwerk punkt com Diktiere Punkt", null, "bewerbung@nordwerk.com.")]
    [InlineData("bewerbung at nordwerk punkt com. question mark", null, "bewerbung@nordwerk.com?")]
    // A mailbox often called by an English word.
    [InlineData("info arroba gmail.com", null, "info@gmail.com")]
    // One address does not open the rest of the take.
    [InlineData("geral arroba padaria ponto pt. Type arroba gmail.com.", "en", "geral@padaria.pt. Type arroba gmail.com.")]
    [InlineData("Type arroba gmail.com. geral arroba padaria ponto pt", "en", "Type arroba gmail.com. geral@padaria.pt")]
    [InlineData("Type arroba gmail.com. Punto final.", "en", "Type arroba gmail.com. Punto final.")]
    // Written by the engine and then said: what was said is written whole.
    [InlineData("a@web24.es then info2 arroba web24 punto es", null, "a@web24.es then info2@web24.es")]
    // English: a written website after an English word, and "at" without "punkt".
    [InlineData("Type arroba gmail.com.", null, "Type arroba gmail.com.")]
    [InlineData("Stop shouting at the punkt", null, "Stop shouting at the punkt")]
    // Whisper says English: only a sign with a dot word English does not have.
    [InlineData("geral arroba padaria ponto pt", "en", "geral@padaria.pt")]
    [InlineData("bewerbung at nordwerk punkt com", "en", "bewerbung at nordwerk punkt com")]
    [InlineData("Mi correo: carmen arroba telefonica.net.", "en", "Mi correo: carmen arroba telefonica.net.")]
    public async Task AnAddressSaidWithAForeignSignIsWrittenOnAutomatic(string said, string? heard, string written)
    {
        var transcript = new Transcript(
            DictationSessionId.Create(), said, heard is null ? Parakeet : "whisper", DetectedLanguage: heard);
        var options = new DeterministicTextOptions(false, false, false, SpokenPunctuationEnabled: true);

        var result = await PatientPipeline.Create().ProcessAsync(
            new DeterministicTextRequest(transcript, [], options));

        Assert.Equal(written, result.Output.Text);
    }
}
