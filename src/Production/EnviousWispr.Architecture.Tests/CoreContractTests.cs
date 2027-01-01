using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.Polish;
using EnviousWispr.Core.Sessions;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Architecture.Tests;

public sealed class CoreContractTests
{
    [Fact]
    public void SessionSnapshotContainsStateAndTypedFailureButNoContentFields()
    {
        var snapshot = DictationSessionSnapshot.Start(DateTimeOffset.UnixEpoch);
        var propertyNames = typeof(DictationSessionSnapshot).GetProperties()
            .Select(property => property.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.Equal(DictationSessionState.Recording, snapshot.State);
        Assert.DoesNotContain("text", propertyNames);
        Assert.DoesNotContain("transcript", propertyNames);
        Assert.DoesNotContain("audio", propertyNames);
        Assert.DoesNotContain("clipboard", propertyNames);
    }

    [Fact]
    public void ProviderPreferencesHaveNoCredentialOrSecretMember()
    {
        var propertyNames = typeof(PolishPreferences).GetProperties()
            .Where(property => property.GetMethod?.IsStatic == false)
            .Select(property => property.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.Equal(["AnthropicFasterPolish", "AnthropicModelId", "EgOneModelId", "GeminiModelId", "ModelId", "OllamaEndpoint", "OllamaModelId", "OpenAiAuthMode", "OpenAiFasterPolish", "OpenAiModelId", "Provider", "S1Control", "UnloadPolicy"], propertyNames.Order());
        Assert.DoesNotContain("apiKey", propertyNames);
        Assert.DoesNotContain("credential", propertyNames);
        Assert.DoesNotContain("secret", propertyNames);
    }

    [Fact]
    public void ReusableUserDataDefensivelyCopiesCallerCollections()
    {
        var customWords = new List<CustomWordEntry>
        {
            new("envy wisper", "EnviousWispr"),
        };
        var snippets = new List<SnippetEntry>
        {
            new("signoff", "Kind regards"),
        };
        var userData = new ReusableUserData(customWords, snippets);

        customWords.Clear();
        snippets.Clear();

        Assert.Single(userData.CustomWords);
        Assert.Single(userData.Snippets);
    }

    [Fact]
    public void EgMContractsEnforceMeetingOnlySeparationAndRamGate()
    {
        Assert.Equal("eg-m", EgMModelCatalog.ModelId);
        Assert.Equal("EG-M", EgMModelCatalog.DisplayName);
        Assert.Equal("1.0.0", EgMModelCatalog.Version);
        Assert.Equal(16d, EgMModelCatalog.MinimumMemoryGb);
        Assert.Equal(24, EgMModelCatalog.BaseShardCount);
        Assert.Equal("egm-base-00001-of-00024.gguf", EgMModelCatalog.BaseEntryFileName);
        Assert.Equal("egm-12b-biz-dpo-v2-lora.gguf", EgMModelCatalog.LoraAdapterFileName);
        Assert.Equal(0.45f, EgMModelCatalog.LoraScale);
        Assert.Equal("LICENSE.txt", EgMModelCatalog.LicenseFileName);
        Assert.Equal(6_506_932_110L, EgMModelCatalog.DownloadSizeBytes);
        Assert.Equal(26, EgMModelCatalog.AllExpectedRelativePaths().Count);

        Assert.False(EgOneModelCatalog.IsKnown(EgMModelCatalog.ModelId));
        Assert.DoesNotContain(EgMModelCatalog.ModelId, EgOneModelCatalog.LocalIds);
        Assert.False(PolishProviderKinds.IsBuiltInLocal(PolishProvider.EgM));
        Assert.True(PolishProviderKinds.IsBuiltInMeetingSummaryLocal(PolishProvider.EgM));
        Assert.False(PolishProviderKinds.IsBuiltInMeetingSummaryLocal(PolishProvider.EgOne));
        Assert.Equal(PolishProvider.None, MeetingPreferences.Default.SummaryProvider);

        Assert.False(EgMModelCatalog.IsRamSupported(15.99));
        Assert.True(EgMModelCatalog.IsRamSupported(16d));

        var invalidDictation = AppSettings.Default with
        {
            Preferences = AppSettings.Default.Preferences with
            {
                Polish = new PolishPreferences(PolishProvider.EgM, EgMModelCatalog.ModelId),
            },
        };
        Assert.NotNull(AppSettingsValidator.Validate(invalidDictation, AppErrorStage.SettingsSave));

        var validMeeting = AppSettings.Default with
        {
            Preferences = AppSettings.Default.Preferences with
            {
                Meetings = new MeetingPreferences(SummaryProvider: PolishProvider.EgM, SummaryModelId: EgMModelCatalog.ModelId),
            },
        };
        Assert.Null(AppSettingsValidator.Validate(validMeeting, AppErrorStage.SettingsSave));

        Assert.Equal(14, (int)MeetingSummaryFailureReason.EgMNotInstalled);
        Assert.Equal(15, (int)MeetingSummaryFailureReason.EgMMemoryTooLow);
        Assert.True(typeof(Core.Dictation.IPromptCompletionProvider).IsAssignableFrom(typeof(IEgMSummaryProvider)));
    }
}
