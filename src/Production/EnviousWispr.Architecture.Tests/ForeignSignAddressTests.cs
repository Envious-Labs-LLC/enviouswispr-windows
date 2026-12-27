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
    // The other sign words (#787): with a capital, without its accent, and each one in two signs of one take.
    [InlineData("Anna Snabel-a telia punkt se", null, "Anna@telia.se")]
    [InlineData("anna snabela telia punkt se", null, "anna@telia.se")]
    [InlineData("kari krøllalfa online prikk com", null, "kari@online.com")]
    [InlineData("maili: matti miukumauku elisa.fi", null, "maili: matti@elisa.fi")]
    [InlineData("matti miukumauku elisa piste fi", "en", "matti@elisa.fi")]
    [InlineData("jan zavináč seznam tečka cz", null, "jan@seznam.cz")]
    [InlineData("peter kukac freemail pont hu", null, "peter@freemail.hu")]
    [InlineData("jan malpa onet kropka pl", null, "jan@onet.pl")]
    [InlineData("Ivan Собака yandex точка ru", null, "Ivan@yandex.ru")]
    [InlineData("max klammeraffe posteo punkt de", null, "max@posteo.de")]
    [InlineData("Pes je собака, piš na jan zavináč firma tečka cz", null, "Pes je собака, piš na jan@firma.cz")]
    // A sign word that is the name or the website of another sign's address is a word of it.
    [InlineData("kukac arroba padaria ponto pt", null, "kukac@padaria.pt")]
    [InlineData("info2 arroba kukac punto net", null, "info2@kukac.net")]
    [InlineData("info arroba kukac.es", null, "info@kukac.es")]
    // A comma after the Polish sign, which the address rules take beside "mail".
    [InlineData("mail: jan małpa, onet kropka pl", null, "mail: jan@onet.pl")]
    // Norway's ending, which is also an English word: read after a Norwegian dot word only (#795).
    [InlineData("ola krøllalfa online punktum no", null, "ola@online.no")]
    [InlineData("per krøllalfa firma prikk no", null, "per@firma.no")]
    [InlineData("mette snabel-a skole punktum no", null, "mette@skole.no")]
    [InlineData("kari snabel-a bedrift prikk no", null, "kari@bedrift.no")]
    [InlineData("carmen arroba empresa punto no", null, "carmen arroba empresa punto no")]
    [InlineData("kari krøllalfa firma punktum no-no", null, "kari krøllalfa firma punktum no-no")]
    // Also an everyday word: no written website, no dot said elsewhere, and no dot said only in the name.
    [InlineData("jan zavináč seznam.cz a potom tečka konec", null, "jan zavináč seznam.cz a potom tečka konec")]
    [InlineData("bořek zavináč seznam.cz", null, "bořek zavináč seznam.cz")]
    [InlineData("max punkt schäfer Klammeraffe gmail.com", null, "max punkt schäfer Klammeraffe gmail.com")]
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
