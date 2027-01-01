using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;

namespace EnviousWispr.Architecture.Tests;

/// <summary>
/// The file page reports why AI Polish could not run. That report must name the same reason in every language:
/// it reads a typed reason, never the words on screen.
/// </summary>
[Collection("AppLanguage")]
public sealed class PolishBlockReasonTests
{
    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public void EveryReadinessStateSendsTheSameReasonInAnyLanguage(string language)
    {
        Loc.Use(language);
        try
        {
            Assert.Equal("off", Cloud(PolishProvider.None));
            Assert.Equal("needs_setup", Cloud(PolishProvider.EgOne));
            Assert.Equal("needs_setup", Cloud(PolishProvider.S1Mini));
            Assert.Equal("invalid_endpoint", Cloud(PolishProvider.Ollama));
            Assert.Equal("needs_model", Cloud(PolishProvider.Ollama, model: null, endpoint: true));
            Assert.Null(Cloud(PolishProvider.Ollama, endpoint: true));
            foreach (var provider in new[] { PolishProvider.OpenAI, PolishProvider.Anthropic, PolishProvider.Gemini })
            {
                Assert.Equal("no_key", Cloud(provider));
                Assert.Equal("key_rejected", Cloud(provider, key: true, rejected: true));
                Assert.Equal("needs_model", Cloud(provider, model: null, key: true));
                Assert.Equal("needs_model", Cloud(provider, key: true, unavailable: true));
                Assert.Null(Cloud(provider, key: true));
            }

            Assert.Equal("sign_in", Plan(ChatGptSessionSnapshot.Empty));
            Assert.Equal("sign_in", Plan(ChatGptSessionSnapshot.Empty, unreadable: true));
            Assert.Equal("sign_in", Plan(new ChatGptSessionSnapshot(ChatGptSessionStatus.SignedOutByServer)));
            Assert.Equal("limit_reached", Plan(Ready(ChatGptPlanBlock.LimitReached)));
            Assert.Equal("plan_unavailable", Plan(Ready(ChatGptPlanBlock.NotEligible)));
            foreach (var block in Enum.GetValues<ChatGptPlanBlock>()
                .Where(block => block is not (ChatGptPlanBlock.LimitReached or ChatGptPlanBlock.NotEligible)))
            {
                Assert.Equal("plan_unavailable", Plan(Ready(block)));
            }

            Assert.Equal("needs_model", Plan(Ready(null), model: null));
            Assert.Equal("needs_model", Plan(Ready(null), unavailable: true));
            Assert.Null(Plan(Ready(null)));
        }
        finally
        {
            Loc.Use("en");
        }
    }

    private static ChatGptSessionSnapshot Ready(ChatGptPlanBlock? block) =>
        new(ChatGptSessionStatus.Ready, Block: block);

    private static string? Cloud(
        PolishProvider provider,
        string? model = "a-model",
        bool endpoint = false,
        bool key = false,
        bool rejected = false,
        bool unavailable = false) =>
        FileTranscriptionPolishPresentation.ClassifyPolishBlockCategory(HistoryPlaybackPresentation.DescribePolishReadiness(
            provider, model, isEgOneReady: false, endpoint, key, rejected, unavailable));

    private static string? Plan(
        ChatGptSessionSnapshot session,
        string? model = "a-model",
        bool unavailable = false,
        bool unreadable = false) =>
        FileTranscriptionPolishPresentation.ClassifyPolishBlockCategory(HistoryPlaybackPresentation.DescribePolishReadiness(
            PolishProvider.OpenAI, model, isEgOneReady: false, isOllamaEndpointValid: false, hasCloudCredential: false,
            isCloudKeyRejected: false, unavailable, OpenAiAuthMode.ChatGptPlan, session, unreadable));
}
