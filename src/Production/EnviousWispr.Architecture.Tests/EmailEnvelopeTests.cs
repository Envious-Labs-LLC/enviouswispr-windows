using EnviousWispr.Core.Dictation;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing.Screen;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// Email greeting and sign-off. When this fails, the user sees a sentence of their email broken over two
/// lines, a word of theirs changed, or a greeting stuck to the message. The tables are the macOS
/// <c>EmailEnvelopeTests</c>, with the same inputs and the same answers. Ref: #810.
/// </summary>
public sealed class EmailEnvelopeTests
{
    [Theory]
    [InlineData("en", "Hi Maria, can we move the review to Tuesday? Thanks, Elena. ", "Hi Maria,\n\nCan we move the review to Tuesday?\n\nThanks,\nElena ")]
    // One end is already set, as an AI model may leave it.
    [InlineData("en", "Hi Maria,\n\nCan we move it? Thanks, Elena.", "Hi Maria,\n\nCan we move it?\n\nThanks,\nElena")]
    [InlineData("en", "Dear John, it's over.", "Dear John,\n\nIt's over.")]
    // No pause was heard after the name, but the next words open a message.
    [InlineData("en", "hi Maria can you send it", "hi Maria,\n\nCan you send it")]
    [InlineData("en", "It rained all day. Take care.", "It rained all day.\n\nTake care.")]
    [InlineData("en", "Can we move it to Friday? Thanks and best regards, Elena", "Can we move it to Friday?\n\nThanks and best regards,\nElena")]
    [InlineData("en", "Hi Maria, I will send the file tomorrow, thanks, Elena", "Hi Maria,\n\nI will send the file tomorrow.\n\nThanks,\nElena")]
    [InlineData("en", "Hi. Sorry, I missed your call.", "Hi.\n\nSorry, I missed your call.")]
    [InlineData("en", "Please check the logs. Thanks...", "Please check the logs.\n\nThanks...")]
    [InlineData("en", "Hi Maria, that works, thanks Elena.", "Hi Maria,\n\nThat works, thanks Elena.")]
    [InlineData("en", "Hi, everyone, the plan moved.", "Hi, everyone,\n\nThe plan moved.")]
    [InlineData("en", "Hi team the office is closed on Friday", "Hi team,\n\nThe office is closed on Friday")]
    // The AI polish often writes the sign-off into the last sentence, with no pause.
    [InlineData("en", "Hi Maria, I will send the file tomorrow thanks Owen", "Hi Maria,\n\nI will send the file tomorrow.\n\nThanks,\nOwen")]
    [InlineData("en", "Hi Maria, can you send me the file today thanks?", "Hi Maria,\n\nCan you send me the file today?\n\nThanks")]
    [InlineData("en", "Hi Maria, the invoice is attached kind regards Owen Blake", "Hi Maria,\n\nThe invoice is attached.\n\nKind regards,\nOwen Blake")]
    [InlineData("en", "Hi Maria, the draft is ready on Monday best Owen", "Hi Maria,\n\nThe draft is ready on Monday.\n\nBest,\nOwen")]
    [InlineData("en", "Maria, the keys are at the desk take care Owen", "Maria, the keys are at the desk.\n\nTake care,\nOwen")]
    // Lines that the AI set too close together.
    [InlineData("en", "Hi Maria,\nThe plan moved to June.\nThanks,\nOwen", "Hi Maria,\n\nThe plan moved to June.\n\nThanks,\nOwen")]
    [InlineData("en", "Hi Maria, iPhone orders are in.", "Hi Maria,\n\niPhone orders are in.")]
    // Only the greeting is set apart here. What looks like a sign-off belongs to the sentence.
    [InlineData("en", "Hi Maria, you should try Best Buy", "Hi Maria,\n\nYou should try Best Buy")]
    [InlineData("en", "Hi Maria, please tell your team thank you", "Hi Maria,\n\nPlease tell your team thank you")]
    [InlineData("en", "Hi Maria Lopez, I got the file. Thanks, Maria.", "Hi Maria Lopez,\n\nI got the file. Thanks, Maria.")]
    // A name inside a longer word, and a goodbye that is a deadline here.
    [InlineData("fr", "Bonjour Marie, j'ai relu les notes d'Omar hier, merci Omar.", "Bonjour Marie,\n\nJ'ai relu les notes d'Omar hier, merci Omar.")]
    [InlineData("es", "Hola Ana, pueden enviar los cambios por correo, hasta mañana.", "Hola Ana,\n\nPueden enviar los cambios por correo, hasta mañana.")]
    [InlineData("es", "Hola Ana, ya recibí los cambios. Hasta mañana.", "Hola Ana,\n\nYa recibí los cambios.\n\nHasta mañana.")]
    [InlineData("fr", "Bonjour M. Dupont, pouvez-vous m'aider ?", "Bonjour M. Dupont,\n\nPouvez-vous m'aider ?")]
    [InlineData("es", "Llego a las cinco. ¡Muchas gracias, Elena!", "Llego a las cinco.\n\n¡Muchas gracias,\nElena!")]
    [InlineData("de", "Hallo Maria, können wir das verschieben? Viele Grüße Elena", "Hallo Maria,\n\nkönnen wir das verschieben?\n\nViele Grüße\nElena")]
    [InlineData("fr", "Bonjour Marie, peut-on déplacer la réunion ? Merci, Élena.", "Bonjour Marie,\n\nPeut-on déplacer la réunion ?\n\nMerci,\nÉlena")]
    [InlineData("es", "¡Hola María! ¿Podemos moverla? Saludos, Elena.", "¡Hola María!\n\n¿Podemos moverla?\n\nSaludos,\nElena")]
    public void GivesTheGreetingAndTheSignOffTheirOwnLines(string code, string text, string expected) =>
        Assert.Equal(expected, Lay(code, text)?.Text);

    [Theory]
    [InlineData("en", "Priya, can you check the invoice?")]
    [InlineData("en", "Thanks for sending the draft.")]
    [InlineData("en", "No, thanks.")]
    [InlineData("en", "Dear me, that is a lot.")]
    [InlineData("en", "I told him many thanks. Tom.")]
    [InlineData("en", "We loved the show. Let's talk soon, Elena")]
    [InlineData("en", "I'll send it after work thanks Elena")]
    [InlineData("en", "That works for me, thanks Maria.")]
    [InlineData("en", "Great news. See you tomorrow, Maria.")]
    [InlineData("en", "Where did you buy it? Best Buy.")]
    [InlineData("en", "Hi John F. Kennedy, can you send it?")]
    [InlineData("en", "Hi Peter van den Berg, can you send it?")]
    [InlineData("en", "Hi Maria, Tom and Priya, can you send it?")]
    [InlineData("en", "Dear Maria, Tom, and Priya, can you send it?")]
    [InlineData("en", "Hi there is a problem with my order.")]
    [InlineData("en", "Hi everyone in sales, the office is closed.")]
    [InlineData("en", "Hi Sarah gave me your name.")]
    [InlineData("en", "Hi all I need is the invoice.")]
    [InlineData("en", "Hi! Hi Tom, please send the file.")]
    [InlineData("en", "Tom, could you send the invoice? Thanks, Tom.")]
    [InlineData("en", "Tom and Maria, could you send the invoice? Thanks, Maria.")]
    [InlineData("es", "¡Hola! ¡Hola Tom, ¿puedes enviar el archivo?")]
    [InlineData("en", "Hi Maria,\n\nCan Tom send the invoice today, thanks Tom.")]
    [InlineData("en", "Hi Maria... can you call me?")]
    [InlineData("en", "Hi Maria!! Can you call me?")]
    [InlineData("en", "Hi... can you call me?")]
    [InlineData("en", "Hi Maria! Hi Tom, please send the file.")]
    [InlineData("en", "Please forward the report to Dr. Best, Elena.")]
    [InlineData("en", "Hi Maria,\n\nI got the file. Thanks, Maria.")]
    [InlineData("en", "Hi Tom will join us at five.")]
    [InlineData("en", "Hi Oscar Petra finished the report by Friday thanks")]
    [InlineData("de", "Lieber erst am Montag, da habe ich mehr Zeit.")]
    [InlineData("de", "Liebe Maria, lieber Tom, können wir das verschieben?")]
    [InlineData("fr", "Bonjour à tous et à toutes, la réunion est vendredi.")]
    [InlineData("en", "Hi Monday works for me.")]
    [InlineData("en", "Hi Oscar Petra can you send it")]
    [InlineData("en", "Hi Mary Jane would it be possible to move the meeting?")]
    [InlineData("en", "Hi Mary Jane is the meeting still on?")]
    [InlineData("en", "Hi Mary Jane can you, by any chance, send me the file?")]
    [InlineData("en", "Hi Mary Jane is dinner still on?")]
    [InlineData("en", "We're meeting at Cheers Beacon Hill.")]
    [InlineData("en", "We loved Cheers Boston")]
    [InlineData("en", "Please let your parents know I send them my warmest regards.")]
    [InlineData("en", "When they offered me another drink at dinner I said no, thanks.")]
    [InlineData("de", "Ich schicke dir und deiner ganzen Familie ganz liebe Grüße.")]
    [InlineData("fr", "Malgré notre désaccord sur le fond je lui ai répondu cordialement.")]
    [InlineData("es", "Aunque no estaba de acuerdo con ellos los escuché atentamente.")]
    [InlineData("en", "He told me at length about the whole trip and gave thanks")]
    [InlineData("en", "Hi Maria,\n\nCan we move it?\n\nThanks,\nElena")]
    [InlineData("de", "Liebe Grüße an Maria.")]
    [InlineData("de", "Hallo Welt ist ein Programm.")]
    [InlineData("fr", "Merci pour ton aide.")]
    [InlineData("es", "No, gracias.")]
    public void LeavesEverythingElseAsItWasSaid(string code, string text) => Assert.Null(Lay(code, text));

    [Theory]
    [InlineData("I told Omar thanks.")]
    [InlineData("The rep deserved an actual thank you.")]
    [InlineData("The card came with everyone's best wishes.")]
    [InlineData("The other template uses kind regards.")]
    [InlineData("She signed the letter kind regards Omar.")]
    [InlineData("Please send the whole team my kind regards.")]
    [InlineData("We moved our account to Regards Capital.")]
    [InlineData("Let me know which date works best Omar.")]
    [InlineData("The blue one looks best, Omar.")]
    [InlineData("Omar fixed the printer this morning, thanks Omar.")]
    [InlineData("I used Omar's notes for the review, thanks Omar.")]
    [InlineData("I used Omar's notes for the review,\nthanks Omar.")]
    [InlineData("I hope to see you soon Omar.")]
    [InlineData("Get some rest and please take care Omar.")]
    [InlineData("The detective keeps repeating talk soon Omar.")]
    public void KeepsClosingWordsInTheSentenceTheyBelongTo(string sentence) =>
        Assert.Equal("Hi Lena,\n\n" + sentence, Lay("en", "Hi Lena, " + sentence)?.Text);

    [Fact]
    public void LaysOutOnlyTheEndThatIsFreeInTheMiddleOfALine()
    {
        const string Text = "Hi Maria, see you at 5. Best, Elena";
        Assert.Equal(
            "Hi Maria, see you at 5.\n\nBest,\nElena",
            EmailEnvelope.Layout(Text, EmailLanguage.English, startsLine: false)?.Text);
        Assert.Equal(
            "Hi Maria,\n\nSee you at 5. Best, Elena",
            EmailEnvelope.Layout(Text, EmailLanguage.English, endsLine: false)?.Text);
        Assert.False(EmailEnvelope.TryLanguage("ja", out _));
        Assert.True(EmailEnvelope.TryLanguage("en-GB", out var british));
        Assert.Equal(EmailLanguage.English, british);
    }

    [Fact]
    public void SaysTheEmailIsFinishedOnlyAfterASignOff()
    {
        static bool? HasSignOff(string text) =>
            EmailEnvelope.Layout(text, EmailLanguage.English, startsLine: false)?.HasSignOff;

        Assert.True(HasSignOff("it. Thanks, Elena"));
        Assert.Null(HasSignOff("Thanks, Elena"));
        Assert.False(EmailEnvelope.Layout("Hi Maria, see you at 5", EmailLanguage.English)?.HasSignOff);
    }

    // Through the review every polish passes. With no language from the engine, the written words decide.
    [Theory]
    [InlineData("en", "Hi Maria,\n\nwould Friday work for you?", "Hi Maria,\n\nWould Friday work for you?")]
    [InlineData(null, "Hi Maria,\nwould Friday work for you?", "Hi Maria,\nWould Friday work for you?")]
    [InlineData("de", "Hallo Maria,\n\nkönnen wir das verschieben?", "Hallo Maria,\n\nkönnen wir das verschieben?")]
    // Too short to be sure of: German keeps its lower case.
    [InlineData(null, "Hi Tom,\n\nalles klar.", "Hi Tom,\n\nalles klar.")]
    [InlineData("en", "Hi Maria,\n\niPhone orders are in.", "Hi Maria,\n\niPhone orders are in.")]
    [InlineData("en", "Hi Maria, would Friday work?\n\nwe can do Monday.", "Hi Maria, would Friday work?\n\nwe can do Monday.")]
    public void APolishedGreetingLineIsFollowedByACapital(string? language, string wrote, string delivered)
    {
        var input = new ProcessedText(DictationSessionId.Create(), wrote.Replace('\n', ' '));
        var review = PolishExecutor.ReviewResult(
            input,
            new PolishResult(input with { Text = wrote }, PolishAttemptStatus.Polished),
            PolishExecutor.BuildGuardContext(language, recognitionLanguage: null, translationTarget: null));

        Assert.Equal(delivered, review.Text);
    }

    private static EmailLayout? Lay(string code, string text)
    {
        Assert.True(EmailEnvelope.TryLanguage(code, out var language));
        return EmailEnvelope.Layout(text, language);
    }
}
