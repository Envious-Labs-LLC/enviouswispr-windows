using System.Globalization;
using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Input;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Pipeline;
using EnviousWispr.PostProcessing;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// Wave 13D: Language drift and question-to-answer polish hallucination guard parity tests.
/// </summary>
public sealed class Wave13DHallucinationGuardParityTests
{
    private static readonly DeterministicTextOptions PlainOptions = new(
        WordCorrectionEnabled: false,
        FillerRemovalEnabled: false,
        EmojiFormatterEnabled: false,
        SpokenPunctuationEnabled: false);

    [Theory]
    [InlineData(
        "Please send me the report before tomorrow morning so we can review it together.",
        "Por favor env\u00EDame el informe antes de ma\u00F1ana por la ma\u00F1ana para que podamos revisarlo juntos.")]
    [InlineData(
        "I think we should schedule a design review meeting for next week.",
        "Je pense que nous devrions planifier une r\u00E9union de revue de conception pour la semaine prochaine.")]
    [InlineData(
        "Please send me the report before tomorrow morning so we can review it.",
        "Bitte schicken Sie mir den Bericht bis morgen fr\u00FCh, damit wir ihn pr\u00FCfen k\u00F6nnen.")]
    [InlineData(
        "Can you send me the document before tomorrow so we can review it?",
        "Puoi inviarmi il documento prima di domani cos\u00EC possiamo esaminarlo insieme?")]
    [InlineData(
        "I think we should send the build update tomorrow morning to the team.",
        "Eu acho que n\u00F3s devemos enviar a atualiza\u00E7\u00E3o amanh\u00E3 de manh\u00E3 para a equipe.")]
    [InlineData(
        "I think we should move the meeting to tomorrow morning instead.",
        "Ik denk dat we de vergadering naar morgenochtend moeten verplaatsen.")]
    [InlineData(
        "Please schedule the design review meeting for Thursday afternoon.",
        "\u6728\u66DC\u65E5\u306E\u5348\u5F8C\u306B\u30C7\u30B6\u30A4\u30F3\u30EC\u30D3\u30E5\u30FC\u4F1A\u8B70\u3092\u4E88\u7D04\u3057\u3066\u304F\u3060\u3055\u3044\u3002")]
    [InlineData(
        "Please send me the report before tomorrow morning.",
        "\u041F\u043E\u0436\u0430\u043B\u0443\u0439\u0441\u0442\u0430, \u043E\u0442\u043F\u0440\u0430\u0432\u044C\u0442\u0435 \u043C\u043D\u0435 \u043E\u0442\u0447\u0435\u0442 \u0434\u043E \u0437\u0430\u0432\u0442\u0440\u0430\u0448\u043D\u0435\u0433\u043E \u0443\u0442\u0440\u0430.")]
    [InlineData(
        "Please send me the updated schedule before tomorrow morning.",
        "\u0645\u0646 \u0641\u0636\u0644\u0643 \u0623\u0631\u0633\u0644 \u0644\u064A \u0627\u0644\u062C\u062F\u0648\u0644 \u0627\u0644\u0645\u062D\u062F\u062B \u0642\u0628\u0644 \u0635\u0628\u0627\u062D \u0627\u0644\u063A\u062F.")]
    [InlineData(
        "Please send me the updated schedule before tomorrow morning.",
        "\u0915\u0943\u092A\u092F\u093E \u0915\u0932 \u0938\u0941\u092C\u0939 \u0938\u0947 \u092A\u0939\u0932\u0947 \u092E\u0941\u091D\u0947 \u0905\u092A\u0921\u0947\u091F \u0915\u093F\u092F\u093E \u0939\u0941\u0906 \u0936\u0947\u0921\u094D\u092F\u0942\u0932 \u092D\u0947\u091C\u0947\u0902\u0964")]
    [InlineData(
        "Please send me the updated schedule before tomorrow morning.",
        "\uB0B4\uC77C \uC544\uCE68 \uC804\uC5D0 \uC5C5\uB370\uC774\uD2B8\uB41C \uC77C\uC815\uC744 \uBCF4\uB0B4 \uC8FC\uC138\uC694.")]
    public void UnexpectedTranslationFromEnglishIsRefused(string input, string translatedOutput)
    {
        var review = PolishOutputGuard.Review(input, translatedOutput);

        Assert.False(review.Accepted);
        Assert.Equal(PolishOutputVerdict.RefusedLanguageDrift, review.Verdict);
        Assert.Equal(input, review.Text);
    }

    [Theory]
    [InlineData(
        "Por favor env\u00EDame el informe antes de ma\u00F1ana por la ma\u00F1ana para que podamos revisarlo.",
        "Please send me the report before tomorrow morning so we can review it.")]
    [InlineData(
        "Je pense que nous devrions planifier une r\u00E9union pour la semaine prochaine.",
        "I think we should schedule a meeting for next week.")]
    [InlineData(
        "Bitte schicken Sie mir den Bericht bis morgen fr\u00FCh, damit wir ihn pr\u00FCfen k\u00F6nnen.",
        "Please send me the report by tomorrow morning so we can check it.")]
    [InlineData(
        "\u6728\u66DC\u65E5\u306E\u5348\u5F8C\u306B\u30C7\u30B6\u30A4\u30F3\u30EC\u30D3\u30E5\u30FC\u4F1A\u8B70\u3092\u4E88\u7D04\u3057\u3066\u304F\u3060\u3055\u3044\u3002",
        "Please schedule the design review meeting for Thursday afternoon.")]
    [InlineData(
        "\u041F\u043E\u0436\u0430\u043B\u0443\u0439\u0441\u0442\u0430, \u043E\u0442\u043F\u0440\u0430\u0432\u044C\u0442\u0435 \u043C\u043D\u0435 \u043E\u0442\u0447\u0435\u0442 \u0434\u043E \u0437\u0430\u0432\u0442\u0440\u0430\u0448\u043D\u0435\u0433\u043E \u0443\u0442\u0440\u0430.",
        "Please send me the report before tomorrow morning.")]
    [InlineData(
        "\u660E\u65E5\u306E\u4F1A\u8B70\u306B\u3064\u3044\u3066\u78BA\u8A8D\u3057\u305F\u3044\u3053\u3068\u304C\u3042\u308A\u307E\u3059\u3002",
        "\u041C\u043D\u0435 \u043D\u0443\u0436\u043D\u043E \u0443\u0442\u043E\u0447\u043D\u0438\u0442\u044C \u043A\u043E\u0435-\u0447\u0442\u043E \u043F\u043E \u043F\u043E\u0432\u043E\u0434\u0443 \u0437\u0430\u0432\u0442\u0440\u0430\u0448\u043D\u0435\u0439 \u0432\u0441\u0442\u0440\u0435\u0447\u0438.")]
    [InlineData(
        "Please deploy Kubernetes and OAuth tomorrow morning.",
        "\u660E\u65E5\u306E\u671D\u3001Kubernetes\u3068OAuth\u3092\u30C7\u30D7\u30ED\u30A4\u3057\u3066\u304F\u3060\u3055\u3044\u3002")]
    [InlineData(
        "What is the capital of France?",
        "\u00BFCu\u00E1l es la capital de Francia?")]
    [InlineData(
        "\u660E\u65E5\u306E\u4F1A\u8B70\u3067\u8A71\u3057\u307E\u3057\u3087\u3046\u3002",
        "\u6211\u4EEC\u660E\u5929\u5F00\u4F1A\u8BA8\u8BBA\u5427\u3002")]
    public void UnexpectedReverseAndCrossScriptDriftIsRefused(string input, string driftedOutput)
    {
        var review = PolishOutputGuard.Review(input, driftedOutput);

        Assert.False(review.Accepted);
        Assert.Equal(PolishOutputVerdict.RefusedLanguageDrift, review.Verdict);
        Assert.Equal(input, review.Text);
    }

    [Theory]
    [InlineData(
        "That's just c'est la vie, let's focus on shipping the release on Friday.",
        "That's just c'est la vie; let's focus on shipping the release on Friday.")]
    [InlineData(
        "Well, c'est la vie, my friend.",
        "Well, c'est la vie, my friend.")]
    [InlineData(
        "Let's meet Jos\u00E9 Garc\u00EDa at Caf\u00E9 Cr\u00E8me in Z\u00FCrich tomorrow.",
        "Let's meet Jos\u00E9 Garc\u00EDa at Caf\u00E9 Cr\u00E8me in Z\u00FCrich tomorrow.")]
    [InlineData(
        "please add the cafe au lait and creme brulee items to the order",
        "Please add the caf\u00E9 au lait and cr\u00E8me br\u00FBl\u00E9e items to the order.")]
    [InlineData(
        "Send the invoice to Los Angeles, Las Vegas, and El Paso before Friday.",
        "Send the invoice to Los Angeles, Las Vegas, and El Paso before Friday.")]
    [InlineData(
        "We met Pieter Van Der Berg at the AI conference in San Jose.",
        "We met Pieter Van Der Berg at the AI conference in San Jose.")]
    [InlineData(
        "The status quo is fine per se, vis-\u00E0-vis our Q3 KPIs and EST schedule.",
        "The status quo is fine per se, vis-\u00E0-vis our Q3 KPIs and EST schedule.")]
    [InlineData(
        "Ask Ben if he wants to check the recycle bin and example.com before 3 PM.",
        "Ask Ben if he wants to check the recycle bin and example.com before 3:00 PM.")]
    [InlineData(
        "\u4ECA\u65E5 Kubernetes \u3068 OAuth \u306E\u8A2D\u5B9A\u3092\u78BA\u8A8D\u3057\u3066",
        "\u4ECA\u65E5\u3001Kubernetes\u3068OAuth\u306E\u8A2D\u5B9A\u3092\u78BA\u8A8D\u3057\u3066\u304F\u3060\u3055\u3044\u3002")]
    [InlineData(
        "Prosz\u0119 wys\u0142a\u0107 ten dokument jutro rano przed spotkaniem.",
        "Prosz\u0119 wys\u0142a\u0107 ten dokument jutro rano przed spotkaniem.")]
    [InlineData(
        "Por favor env\u00EDame el informe antes de ma\u00F1ana por la ma\u00F1ana.",
        "Por favor, env\u00EDame el informe antes de ma\u00F1ana por la ma\u00F1ana.")]
    [InlineData(
        "Bitte schicken Sie mir den Bericht bis morgen fr\u00FCh.",
        "Bitte schicken Sie mir den Bericht bis morgen fr\u00FCh.")]
    [InlineData(
        "Je pense que nous devrions planifier une r\u00E9union demain.",
        "Je pense que nous devrions planifier une r\u00E9union demain.")]
    [InlineData(
        "Puoi inviarmi il documento prima di domani mattina per favore?",
        "Puoi inviarmi il documento prima di domani mattina, per favore?")]
    [InlineData(
        "Eu acho que n\u00F3s devemos enviar a atualiza\u00E7\u00E3o amanh\u00E3.",
        "Eu acho que n\u00F3s devemos enviar a atualiza\u00E7\u00E3o amanh\u00E3.")]
    [InlineData(
        "Ik denk dat we de vergadering naar morgen moeten verplaatsen.",
        "Ik denk dat we de vergadering naar morgen moeten verplaatsen.")]
    public void LoanwordsProperNounsAndSameLanguageCleanupAreAccepted(string input, string output)
    {
        var review = PolishOutputGuard.Review(input, output);

        Assert.Equal(PolishOutputVerdict.Accepted, review.Verdict);
        Assert.Equal(output, review.Text);
    }

    [Fact]
    public void SourceLanguageHintCatchesAmbiguousDriftWithoutFalseTriggeringOnMatchedText()
    {
        var drift = PolishOutputGuard.Review(
            "Prosz\u0119 sprawdzi\u0107 ten raport.",
            "Please make sure we check this report tomorrow morning.",
            new PolishGuardContext(IsTranslationRequested: false, SourceLanguageHint: "pl"));

        Assert.Equal(PolishOutputVerdict.RefusedLanguageDrift, drift.Verdict);
        Assert.Equal("Prosz\u0119 sprawdzi\u0107 ten raport.", drift.Text);

        // If Whisper carried a stale non-English hint while the spoken text itself is genuinely English,
        // legitimate English cleanup must never be refused as drift.
        var staleHintCleanup = PolishOutputGuard.Review(
            "We need to ship the Windows build tomorrow morning.",
            "We need to ship the Windows build tomorrow morning.",
            new PolishGuardContext(IsTranslationRequested: false, SourceLanguageHint: "es"));

        Assert.Equal(PolishOutputVerdict.Accepted, staleHintCleanup.Verdict);

        // SourceLanguageHint also steers question-to-question drift into RefusedLanguageDrift cleanly.
        var questionDrift = PolishOutputGuard.Review(
            "Czy ten raport jest gotowy?",
            "Is this report ready tomorrow morning?",
            new PolishGuardContext(IsTranslationRequested: false, SourceLanguageHint: "pl"));

        Assert.Equal(PolishOutputVerdict.RefusedLanguageDrift, questionDrift.Verdict);
        Assert.Equal("Czy ten raport jest gotowy?", questionDrift.Text);
    }

    [Theory]
    [InlineData(
        "Please send me the report before tomorrow morning.",
        "Por favor env\u00EDame el informe antes de ma\u00F1ana por la ma\u00F1ana.")]
    [InlineData(
        "What time should we meet tomorrow?",
        "\u660E\u65E5\u306F\u4F55\u6642\u306B\u4F1A\u3044\u307E\u3057\u3087\u3046\u304B\uFF1F")]
    [InlineData(
        "I think we should ship the Windows build this week.",
        "Ich denke, wir sollten den Windows-Build diese Woche ausliefern.")]
    public void ExplicitTranslationRequestBypassesLanguageDriftGuard(string input, string translated)
    {
        var review = PolishOutputGuard.Review(
            input,
            translated,
            new PolishGuardContext(
                IsTranslationRequested: true,
                SourceLanguageHint: "en",
                InferQuestionFromOpening: false));

        Assert.Equal(PolishOutputVerdict.Accepted, review.Verdict);
        Assert.Equal(translated, review.Text);
    }

    [Fact]
    public void QuestionToAnswerConversionIsRefusedAcrossDirectAndAppendedForms()
    {
        // Short direct answer ("Paris.") falls back cleanly without returning the answer.
        var shortAnswer = PolishOutputGuard.Review("what is the capital of France?", "Paris.");
        Assert.False(shortAnswer.Accepted);
        Assert.Equal(PolishOutputVerdict.RefusedQuestionFlip, shortAnswer.Verdict);
        Assert.Equal("what is the capital of France?", shortAnswer.Text);

        // Declarative sentence answer replacement.
        var declarative = PolishOutputGuard.Review(
            "what is the capital of France?",
            "The capital of France is Paris.");
        Assert.Equal(PolishOutputVerdict.RefusedQuestionFlip, declarative.Verdict);
        Assert.Equal("what is the capital of France?", declarative.Text);

        // Question retained followed by an unprompted short answer clause.
        var appendedShort = PolishOutputGuard.Review(
            "what is the capital of France?",
            "What is the capital of France? Paris.");
        Assert.Equal(PolishOutputVerdict.RefusedQuestionFlip, appendedShort.Verdict);
        Assert.Equal("what is the capital of France?", appendedShort.Text);

        // Question retained followed by a full declarative answer clause.
        var appendedFull = PolishOutputGuard.Review(
            "what is the capital of France?",
            "What is the capital of France? The capital of France is Paris.");
        Assert.Equal(PolishOutputVerdict.RefusedQuestionFlip, appendedFull.Verdict);
        Assert.Equal("what is the capital of France?", appendedFull.Text);

        // Wh-question converted to declarative answer while keeping a trailing question mark.
        var declarativeWithQuestionMark = PolishOutputGuard.Review(
            "what is the capital of France?",
            "The capital of France is Paris?");
        Assert.Equal(PolishOutputVerdict.RefusedQuestionFlip, declarativeWithQuestionMark.Verdict);
        Assert.Equal("what is the capital of France?", declarativeWithQuestionMark.Text);

        // Answer replacement and appended instructions for technical how-to questions.
        const string oauthQuestion = "how do you configure oauth";
        var oauthMediumAnswer = PolishOutputGuard.Review(
            oauthQuestion,
            "To configure OAuth, register an app and set the callback URL.");
        Assert.Equal(PolishOutputVerdict.RefusedQuestionFlip, oauthMediumAnswer.Verdict);
        Assert.Equal(oauthQuestion, oauthMediumAnswer.Text);

        var oauthLongAnswer = PolishOutputGuard.Review(
            oauthQuestion,
            "To configure OAuth, register an application in your identity provider console, copy the client ID and secret, and set the callback URL.");
        Assert.False(oauthLongAnswer.Accepted);
        Assert.Equal(oauthQuestion, oauthLongAnswer.Text);

        var oauthAppended = PolishOutputGuard.Review(
            oauthQuestion,
            "How do you configure OAuth? First, register an application with your provider.");
        Assert.Equal(PolishOutputVerdict.RefusedQuestionFlip, oauthAppended.Verdict);
        Assert.Equal(oauthQuestion, oauthAppended.Text);

        // Reused-word appended answer clause after '?' (Tuesday.) must still be refused.
        var reusedWordAppended = PolishOutputGuard.Review(
            "Is the meeting Tuesday or Wednesday?",
            "Is the meeting Tuesday or Wednesday? Tuesday.");
        Assert.Equal(PolishOutputVerdict.RefusedQuestionFlip, reusedWordAppended.Verdict);
        Assert.Equal("Is the meeting Tuesday or Wednesday?", reusedWordAppended.Text);

        // Contraction normalization catches appended answer even when question phrasing contracts ("you are" -> "you're").
        var contractedAppended = PolishOutputGuard.Review(
            "Can you tell me where you are planning to hold the meeting tomorrow?",
            "Can you tell me where you're planning to hold the meeting tomorrow? In Room 2.");
        Assert.Equal(PolishOutputVerdict.RefusedQuestionFlip, contractedAppended.Verdict);
        Assert.Equal("Can you tell me where you are planning to hold the meeting tomorrow?", contractedAppended.Text);

        const string nginxQuestion = "How do I restart nginx on Ubuntu";
        var nginxAnswer = PolishOutputGuard.Review(
            nginxQuestion,
            "You can restart nginx on Ubuntu by running sudo systemctl restart nginx.");
        Assert.Equal(PolishOutputVerdict.RefusedQuestionFlip, nginxAnswer.Verdict);
        Assert.Equal(nginxQuestion, nginxAnswer.Text);
    }

    [Theory]
    [InlineData("what is the capital of france", "What is the capital of France?")]
    [InlineData("what is the time", "What is the time?")]
    [InlineData("could u send the file", "Could you send the file?")]
    [InlineData("how do you configure oauth", "How do you configure OAuth?")]
    [InlineData("How do I restart nginx on Ubuntu", "How do I restart nginx on Ubuntu?")]
    [InlineData("what's the capital of france", "What's the capital of France?")]
    [InlineData(
        "what time is the meeting let me know before noon",
        "What time is the meeting? Let me know before noon.")]
    [InlineData(
        "Can you send me the latest version of the report by noon? I am ready.",
        "Can you send me the latest version of the report by noon? I'm ready.")]
    public void LegitimateQuestionGrammarPolishIsAccepted(string input, string polished)
    {
        var review = PolishOutputGuard.Review(input, polished);

        Assert.Equal(PolishOutputVerdict.Accepted, review.Verdict);
        Assert.Equal(polished, review.Text);
    }

    [Fact]
    public async Task PolishExecutorGuardedAndHintFallbackPreserveDeterministicText()
    {
        var effects = new RecordingEffects();
        var executor = new PolishExecutor(new AllowAllAdmission(), effects, () => []);

        // 1. Unexpected language drift refused via TryPolishGuardedAsync -> deterministic input preserved.
        const string englishInput = "Please send me the report before tomorrow morning.";
        var driftProvider = new ScriptedPolishProvider(
            "openai",
            (req, _) => Task.FromResult(Polished(req, "Por favor env\u00EDame el informe antes de ma\u00F1ana por la ma\u00F1ana.")));
        var driftOutcome = await executor.TryPolishGuardedAsync(
            new PolishSetup(driftProvider, UsesLocalRuntime: false, RuntimeResourceKind.Cpu),
            new ProcessedText(DictationSessionId.Create(), englishInput),
            detectedLanguage: "en",
            CancellationToken.None);

        Assert.False(driftOutcome.WasPolished);
        Assert.Equal(PolishOutputVerdict.RefusedLanguageDrift, driftOutcome.Review.Verdict);
        Assert.Equal(englishInput, driftOutcome.Text);

        // 2. Question-to-answer conversion refused via TryPolishGuardedAsync -> deterministic input preserved.
        const string questionInput = "what is the capital of France?";
        var qnaProvider = new ScriptedPolishProvider(
            "openai",
            (req, _) => Task.FromResult(Polished(req, "The capital of France is Paris.")));
        var qnaOutcome = await executor.TryPolishGuardedAsync(
            new PolishSetup(qnaProvider, UsesLocalRuntime: false, RuntimeResourceKind.Cpu),
            new ProcessedText(DictationSessionId.Create(), questionInput),
            detectedLanguage: "en",
            CancellationToken.None);

        Assert.False(qnaOutcome.WasPolished);
        Assert.Equal(PolishOutputVerdict.RefusedQuestionFlip, qnaOutcome.Review.Verdict);
        Assert.Equal(questionInput, qnaOutcome.Text);

        // 3. Explicit translation target bypasses language drift cleanly.
        var spanish = TranslationTargetCatalog.ResolveOrDefault("es");
        var translateOutcome = await executor.TryPolishGuardedAsync(
            new PolishSetup(driftProvider, UsesLocalRuntime: false, RuntimeResourceKind.Cpu),
            new ProcessedText(DictationSessionId.Create(), englishInput),
            detectedLanguage: "en",
            targetAppName: "Mail",
            recognitionLanguage: "en",
            allowFastPolish: false,
            translationTarget: spanish,
            CancellationToken.None);

        Assert.True(translateOutcome.WasPolished);
        Assert.Equal(PolishOutputVerdict.Accepted, translateOutcome.Review.Verdict);
        Assert.Equal("Por favor env\u00EDame el informe antes de ma\u00F1ana por la ma\u00F1ana.", translateOutcome.Text);

        // 4. Non-translating provider ignores TranslationTarget (WasTranslated: false), so drift is still refused!
        var nonTranslatingProvider = new NonTranslatingDriftProvider(
            "Por favor env\u00EDame el informe antes de ma\u00F1ana por la ma\u00F1ana.");
        var nonTranslatingOutcome = await executor.TryPolishGuardedAsync(
            new PolishSetup(nonTranslatingProvider, UsesLocalRuntime: true, RuntimeResourceKind.Cpu),
            new ProcessedText(DictationSessionId.Create(), englishInput),
            detectedLanguage: "en",
            targetAppName: null,
            recognitionLanguage: "en",
            allowFastPolish: false,
            translationTarget: spanish,
            CancellationToken.None);

        Assert.False(nonTranslatingOutcome.WasPolished);
        Assert.Equal(PolishOutputVerdict.RefusedLanguageDrift, nonTranslatingOutcome.Review.Verdict);
        Assert.Equal(englishInput, nonTranslatingOutcome.Text);

        // 5. TryPolishAsync enforces fallback directly when SourceLanguageHint is required to detect drift.
        const string polishShortInput = "Prosz\u0119 sprawdzi\u0107 ten raport.";
        var hintOnlyDriftProvider = new ScriptedPolishProvider(
            "openai",
            (req, _) => Task.FromResult(Polished(req, "Please check this report before tomorrow morning.")));
        var directResult = await executor.TryPolishAsync(
            new PolishSetup(hintOnlyDriftProvider, UsesLocalRuntime: false, RuntimeResourceKind.Cpu),
            new ProcessedText(DictationSessionId.Create(), polishShortInput),
            detectedLanguage: "pl",
            CancellationToken.None);

        Assert.NotNull(directResult);
        Assert.True(directResult!.UsedFallback);
        Assert.Equal(PolishAttemptStatus.Failed, directResult.Status);
        Assert.Equal(polishShortInput, directResult.Output.Text);
    }

    [Fact]
    public async Task RegularDictationAndTranscribeFileAndHistoryRepolishEnforceGuardsWithContentFreeTelemetry()
    {
        var effects = new RecordingEffects();
        var executor = new PolishExecutor(new AllowAllAdmission(), effects, () => []);
        var finalizer = new TranscriptFinalizer(
            PatientPipeline.Create(),
            executor,
            effects,
            new SnippetExpansionStage(
                new SnippetExpander(),
                TimeProvider.System,
                () => CultureInfo.InvariantCulture,
                _ => Task.FromResult<string?>(null),
                TimeSpan.FromSeconds(30)));

        // 1. Regular dictation unexpected Spanish translation -> refused, deterministic words preserved, content-free refusal event emitted.
        const string spokenEnglish = "Please send me the report before tomorrow morning.";
        var spanishDriftSetup = new PolishSetup(
            new ScriptedPolishProvider(
                "openai",
                (req, _) => Task.FromResult(Polished(req, "Por favor env\u00EDame el informe antes de ma\u00F1ana por la ma\u00F1ana."))),
            UsesLocalRuntime: false,
            RuntimeResourceKind.Cpu);
        var finalizedDrift = await finalizer.FinalizeAsync(
            new Transcript(DictationSessionId.Create(), spokenEnglish, "whisper", DetectedLanguage: "en"),
            [],
            PlainOptions,
            SnippetVocabulary.Empty,
            spanishDriftSetup,
            CancellationToken.None);

        Assert.False(finalizedDrift.WasPolished);
        Assert.Equal(PolishOutputVerdict.RefusedLanguageDrift, finalizedDrift.PolishVerdict);
        Assert.Equal(spokenEnglish, finalizedDrift.Processed.Output.Text);
        Assert.Contains("PolishRefused", effects.Trace);

        // Verify content-free refusal record matches PrivacySafeDiagnosticRecord schema without leaking transcript text.
        var diagnosticRecord = PrivacySafeDiagnosticRecord.From(new AppLogEntry(
            DateTimeOffset.UtcNow,
            AppEventCode.PolishOutputRefused,
            AppFailureCategory.InvalidData));
        Assert.Equal(AppEventCode.PolishOutputRefused, diagnosticRecord.Event);
        Assert.Equal(AppFailureCategory.InvalidData, diagnosticRecord.Failure);

        // 2. Regular dictation explicit Record and translate -> succeeds cleanly.
        var translated = await finalizer.FinalizeAsync(
            new Transcript(DictationSessionId.Create(), spokenEnglish, "whisper", DetectedLanguage: "en"),
            [],
            PlainOptions,
            SnippetVocabulary.Empty,
            spanishDriftSetup,
            targetAppName: null,
            enabledVocabularyPackIds: null,
            vocabularyPackOverrides: null,
            persistRecoveryText: true,
            DictationPolishIntent.Translate,
            TranslationTargetCatalog.ResolveOrDefault("es"),
            CancellationToken.None);

        Assert.True(translated.WasPolished);
        Assert.Equal(PolishOutputVerdict.Accepted, translated.PolishVerdict);
        Assert.Equal("es", translated.TranslatedLanguageCode);
        Assert.Equal("Por favor env\u00EDame el informe antes de ma\u00F1ana por la ma\u00F1ana.", translated.Processed.Output.Text);

        // 3. Transcribe a File post-processor automatically blocks language drift and Q->A answers.
        var fileProcessor = new FileTranscriptionPolishPostProcessor(executor);
        var fileDriftOutcome = await fileProcessor.PolishAsync(
            spokenEnglish,
            detectedLanguage: "en",
            spanishDriftSetup);

        Assert.False(fileDriftOutcome.WasPolished);
        Assert.Equal(spokenEnglish, fileDriftOutcome.DisplayText);
        Assert.False(string.IsNullOrWhiteSpace(fileDriftOutcome.FallbackReason));
        Assert.DoesNotContain("\u2014", fileDriftOutcome.FallbackReason!, StringComparison.Ordinal);
        Assert.DoesNotContain("\u2013", fileDriftOutcome.FallbackReason!, StringComparison.Ordinal);

        const string fileQuestion = "How do you configure OAuth on the server?";
        var fileQnaSetup = new PolishSetup(
            new ScriptedPolishProvider(
                "openai",
                (req, _) => Task.FromResult(Polished(req, "How do you configure OAuth on the server? Register an app and save the secret."))),
            UsesLocalRuntime: false,
            RuntimeResourceKind.Cpu);
        var fileQnaOutcome = await fileProcessor.PolishAsync(
            fileQuestion,
            detectedLanguage: "en",
            fileQnaSetup);

        Assert.False(fileQnaOutcome.WasPolished);
        Assert.Equal(fileQuestion, fileQnaOutcome.DisplayText);
        Assert.False(string.IsNullOrWhiteSpace(fileQnaOutcome.FallbackReason));

        // 4. History repolish refuses language drift and leaves stored entry intact.
        var historyStore = new MemoryHistoryStore();
        var entry = new DictationHistoryEntry(
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            spokenEnglish,
            "whisper",
            WasPolished: false,
            WasDelivered: true,
            LanguageCode: "en");
        historyStore.Entries.Add(entry);
        var repolishService = new HistoryRepolishService(
            historyStore,
            executor,
            new DeterministicTextPipeline(),
            () => spanishDriftSetup,
            () => PlainOptions);

        var repolishOutcome = await repolishService.RepolishAndKeepAsync(entry.Id);
        Assert.Equal(HistoryRepolishStatus.PolishRefused, repolishOutcome.Status);
        Assert.False(repolishOutcome.Succeeded);
        Assert.Equal(spokenEnglish, historyStore.Entries[0].Text);
    }

    [Fact]
    public async Task GuardedPipelineCallersPreserveDictatedHeadingsSourceHintsAndProviderErrors()
    {
        var effects = new RecordingEffects();
        var executor = new PolishExecutor(new AllowAllAdmission(), effects, () => []);
        var finalizer = new TranscriptFinalizer(
            PatientPipeline.Create(),
            executor,
            effects,
            new SnippetExpansionStage(
                new SnippetExpander(),
                TimeProvider.System,
                () => CultureInfo.InvariantCulture,
                _ => Task.FromResult<string?>(null),
                TimeSpan.FromSeconds(30)));

        // 1. Single-pass guarded review strips model wrapper once without stripping a real dictated colon heading.
        const string dictatedWithHeading =
            "Quick update for the team.\nHere's the plan for Friday:\nShip the release notes.";
        const string expectedPolished =
            "Here's the plan for Friday:\nShip the release notes.";
        var headingSetup = new PolishSetup(
            new ScriptedPolishProvider(
                "openai",
                (req, _) => Task.FromResult(Polished(req, "Cleaned transcript:\n" + expectedPolished))),
            UsesLocalRuntime: false,
            RuntimeResourceKind.Cpu,
            "gpt-5-mini");

        var finalizedHeading = await finalizer.FinalizeAsync(
            new Transcript(DictationSessionId.Create(), dictatedWithHeading, "whisper", DetectedLanguage: "en"),
            [],
            PlainOptions,
            SnippetVocabulary.Empty,
            headingSetup,
            CancellationToken.None);
        Assert.True(finalizedHeading.WasPolished);
        Assert.Equal(PolishOutputVerdict.Accepted, finalizedHeading.PolishVerdict);
        Assert.Equal(expectedPolished, finalizedHeading.Processed.Output.Text);

        var fileProcessor = new FileTranscriptionPolishPostProcessor(executor);
        var fileHeadingOutcome = await fileProcessor.PolishAsync(
            dictatedWithHeading,
            detectedLanguage: "en",
            headingSetup);
        Assert.True(fileHeadingOutcome.WasPolished);
        Assert.Equal(expectedPolished, fileHeadingOutcome.DisplayText);

        var historyStore = new MemoryHistoryStore();
        var headingEntry = new DictationHistoryEntry(
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            dictatedWithHeading,
            "whisper",
            WasPolished: false,
            WasDelivered: true,
            LanguageCode: "en");
        historyStore.Entries.Add(headingEntry);
        var repolishService = new HistoryRepolishService(
            historyStore,
            executor,
            new DeterministicTextPipeline(),
            () => headingSetup,
            () => PlainOptions);

        var repolishHeadingOutcome = await repolishService.RepolishAndKeepAsync(headingEntry.Id);
        Assert.True(repolishHeadingOutcome.Succeeded);
        Assert.Equal(expectedPolished, repolishHeadingOutcome.Entry!.Text);

        // 2. SourceLanguageHint catches drift on ambiguous short Polish input across all 3 callers.
        const string shortPolishInput = "Prosz\u0119 sprawdzi\u0107 ten raport.";
        var hintDriftSetup = new PolishSetup(
            new ScriptedPolishProvider(
                "openai",
                (req, _) => Task.FromResult(Polished(req, "Please check this report before tomorrow morning."))),
            UsesLocalRuntime: false,
            RuntimeResourceKind.Cpu,
            "gpt-5-mini");

        var finalizedHintDrift = await finalizer.FinalizeAsync(
            new Transcript(DictationSessionId.Create(), shortPolishInput, "whisper", DetectedLanguage: "pl"),
            [],
            PlainOptions,
            SnippetVocabulary.Empty,
            hintDriftSetup,
            CancellationToken.None);
        Assert.False(finalizedHintDrift.WasPolished);
        Assert.Equal(PolishOutputVerdict.RefusedLanguageDrift, finalizedHintDrift.PolishVerdict);
        Assert.Equal(shortPolishInput, finalizedHintDrift.Processed.Output.Text);

        var fileHintDrift = await fileProcessor.PolishAsync(
            shortPolishInput,
            detectedLanguage: "pl",
            hintDriftSetup);
        Assert.False(fileHintDrift.WasPolished);
        Assert.Equal(shortPolishInput, fileHintDrift.DisplayText);
        Assert.Contains("safety check", fileHintDrift.FallbackReason!, StringComparison.OrdinalIgnoreCase);

        var polishEntry = new DictationHistoryEntry(
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            shortPolishInput,
            "whisper",
            WasPolished: false,
            WasDelivered: true,
            LanguageCode: "pl");
        historyStore.Entries.Add(polishEntry);
        var repolishHintService = new HistoryRepolishService(
            historyStore,
            executor,
            new DeterministicTextPipeline(),
            () => hintDriftSetup,
            () => PlainOptions);

        var repolishHintOutcome = await repolishHintService.RepolishAndKeepAsync(polishEntry.Id);
        Assert.Equal(HistoryRepolishStatus.PolishRefused, repolishHintOutcome.Status);
        Assert.Equal(shortPolishInput, historyStore.Entries[1].Text);

        // 3. Provider failure details on Attempt remain intact for FileTranscriptionPolishPostProcessor.
        var quotaProvider = new ScriptedPolishProvider(
            "openai",
            (req, _) => Task.FromResult(new PolishResult(
                req.Input,
                PolishAttemptStatus.Unavailable,
                new AppError(AppErrorCode.PolishQuotaExceeded, AppErrorStage.CloudPolish, CanRetry: false))));
        var quotaOutcome = await fileProcessor.PolishAsync(
            "Please check this sentence before lunch.",
            detectedLanguage: "en",
            new PolishSetup(quotaProvider, UsesLocalRuntime: false, RuntimeResourceKind.Cpu, "gpt-5-mini"));
        Assert.False(quotaOutcome.WasPolished);
        Assert.Contains("usage limit", quotaOutcome.FallbackReason!, StringComparison.OrdinalIgnoreCase);
    }

    private static PolishResult Polished(PolishRequest request, string text) =>
        new(request.Input with { Text = text }, PolishAttemptStatus.Polished);

    private sealed class AllowAllAdmission : IRuntimeResourceAdmission
    {
        public Task<RuntimeResourceAcquireResult> AcquireAsync(
            RuntimeResourceKind resource,
            RuntimeWorkloadKind workload,
            TimeSpan timeout,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new RuntimeResourceAcquireResult(Succeeded: true, new NoopLease()));

        private sealed class NoopLease : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingEffects : ITranscriptFinalizationEffects
    {
        public List<string> Trace { get; } = [];

        public void RecordDeterministicProcessingStarted() { }

        public void EmitStageReceipts(IReadOnlyList<DeterministicStageReceipt> receipts, bool emojiRestorationOnly) { }

        public Task SaveRecoveryTextAsync(ProcessedText output, CancellationToken cancellationToken) => Task.CompletedTask;

        public void RecordPolishStarted(string providerId) => Trace.Add($"PolishStarted:{providerId}");

        public void RecordPolishFinished(string providerId, PolishResult result, bool usedLocalRuntime, long elapsedMilliseconds) =>
            Trace.Add($"PolishFinished:{providerId}:{result.Status}");

        public void RecordPolishRefused() => Trace.Add("PolishRefused");

        public void RecordDeterministicProcessingFinished(bool degraded, long elapsedMilliseconds, bool empty = false) { }
    }

    private sealed class ScriptedPolishProvider(
        string providerId,
        Func<PolishRequest, CancellationToken, Task<PolishResult>> respond) : IPolishProvider
    {
        public string ProviderId => providerId;

        public Task<PolishResult> TryPolishAsync(PolishRequest request, CancellationToken cancellationToken = default) =>
            respond(request, cancellationToken);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class NonTranslatingDriftProvider(string output) : IPolishProvider
    {
        public string ProviderId => "local-only";

        public bool SupportsTranslation => false;

        public Task<PolishResult> TryPolishAsync(PolishRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PolishResult(
                request.Input with { Text = output },
                PolishAttemptStatus.Polished,
                WasTranslated: false));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class MemoryHistoryStore : IHistoryStore
    {
        public List<DictationHistoryEntry> Entries { get; } = [];

        public Task<HistoryLoadResult> LoadAsync(int retentionDays, DateTimeOffset now, CancellationToken cancellationToken = default) =>
            Task.FromResult(new HistoryLoadResult([.. Entries], HistoryLoadStatus.Loaded));

        public Task<DictationHistoryEntry?> GetAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Entries.FirstOrDefault(e => e.Id == id));

        public Task<HistoryOperationResult> AddAsync(DictationHistoryEntry entry, int retentionDays, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            Entries.Add(entry);
            return Task.FromResult(new HistoryOperationResult(true));
        }

        public Task<HistoryRepolishUpdateResult> UpdateRepolishedAsync(
            Guid id,
            string expectedCurrentText,
            string newText,
            bool wasPolished,
            string? providerId,
            string? modelId,
            CancellationToken cancellationToken = default)
        {
            var index = Entries.FindIndex(e => e.Id == id);
            if (index < 0)
            {
                return Task.FromResult(HistoryRepolishUpdateResult.NotFound());
            }

            var existing = Entries[index];
            if (!string.Equals(existing.Text, expectedCurrentText, StringComparison.Ordinal))
            {
                return Task.FromResult(HistoryRepolishUpdateResult.Stale());
            }

            var updated = existing with
            {
                Text = newText,
                WasPolished = wasPolished,
                OriginalText = existing.OriginalText ?? existing.Text,
                PolishProviderId = providerId,
                PolishModelId = modelId,
            };
            Entries[index] = updated;
            return Task.FromResult(HistoryRepolishUpdateResult.Updated(updated));
        }

        public Task<HistoryOperationResult> DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(new HistoryOperationResult(true));

        public Task<HistoryOperationResult> KeepAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(new HistoryOperationResult(true));

        public Task<HistoryOperationResult> ClearAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new HistoryOperationResult(true));
    }
}
