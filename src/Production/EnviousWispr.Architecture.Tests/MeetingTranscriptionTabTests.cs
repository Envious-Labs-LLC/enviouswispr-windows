using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Settings;
using EnviousWispr.ModelDelivery;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Settings;

namespace EnviousWispr.Architecture.Tests;

/// <summary>The EnviousMeet Transcription tab: its own live words, its own transcript model, and their downloads.</summary>
public sealed partial class MeetingTranscriptionTabTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static string AppRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "EnviousWispr.Windows.slnx")))
        {
            dir = dir.Parent;
        }

        return Path.Combine(dir!.FullName, "src", "Production", "EnviousWispr.App");
    }

    private static MeetingPreferences Read(string member, JsonNode? value)
    {
        var json = JsonSerializer.SerializeToNode(MeetingPreferences.Default, JsonSettingsStore.SerializerOptions)!.AsObject();
        json[member] = value;
        return json.Deserialize<MeetingPreferences>(JsonSettingsStore.SerializerOptions)!;
    }

    [Fact]
    public void LiveWordsFollowDictationUntilChosenAndAreIndependentAfter()
    {
        var follows = MeetingPreferences.Default;
        Assert.Null(follows.LiveWordsEngine);
        Assert.Null(follows.LiveWordsLanguageCode);
        foreach (var dictation in Enum.GetValues<LivePreviewEngineChoice>())
        {
            Assert.Equal(dictation, MeetingTranscriptionTab.EffectiveLiveEngine(follows, dictation));
            foreach (var own in Enum.GetValues<LivePreviewEngineChoice>())
            {
                Assert.Equal(own, MeetingTranscriptionTab.EffectiveLiveEngine(follows with { LiveWordsEngine = own }, dictation));
            }
        }

        var japanese = follows with { LiveWordsLanguageCode = "ja" };
        var automatic = follows with { LiveWordsLanguageCode = LanguageCatalog.AutomaticCode };
        foreach (var dictation in new[] { "de", LanguageCatalog.AutomaticCode })
        {
            Assert.Equal(dictation, MeetingTranscriptionTab.EffectiveLiveLanguage(follows, dictation));
            Assert.Equal("ja", MeetingTranscriptionTab.EffectiveLiveLanguage(japanese, dictation));
            Assert.Equal(LanguageCatalog.AutomaticCode, MeetingTranscriptionTab.EffectiveLiveLanguage(automatic, dictation));
        }
    }

    [Fact]
    public void TheNewSettingsRoundTripWithoutANewVersionAndUnknownValuesFollowDictation()
    {
        Assert.Equal(53, AppSettings.CurrentSchemaVersion);
        Assert.Equal(41, PortableProfile.CurrentSchemaVersion);

        var chosen = MeetingPreferences.Default with { LiveWordsEngine = LivePreviewEngineChoice.Whisper, LiveWordsLanguageCode = "ja" };
        var text = JsonSerializer.Serialize(chosen, JsonSettingsStore.SerializerOptions);
        Assert.Equal(chosen, JsonSerializer.Deserialize<MeetingPreferences>(text, JsonSettingsStore.SerializerOptions));
        var settings = AppSettings.Default with { Preferences = AppSettings.Default.Preferences with { Meetings = chosen } };
        Assert.Null(AppSettingsValidator.Validate(settings, AppErrorStage.SettingsSave));

        foreach (var bad in new Func<JsonNode?>[] { () => null, () => "Apple", () => "", () => 7, () => true, () => new JsonObject { ["a"] = 1 }, () => new JsonArray(1, 2) })
        {
            Assert.Null(Read("liveWordsEngine", bad()).LiveWordsEngine);
            Assert.Null(Read("liveWordsLanguageCode", bad()).LiveWordsLanguageCode);
        }

        Assert.Equal(LivePreviewEngineChoice.Parakeet, Read("liveWordsEngine", "Parakeet").LiveWordsEngine);
        var old = JsonSerializer.SerializeToNode(MeetingPreferences.Default, JsonSettingsStore.SerializerOptions)!.AsObject();
        Assert.True(old.Remove("liveWordsEngine") && old.Remove("liveWordsLanguageCode"));
        Assert.Equal(MeetingPreferences.Default, old.Deserialize<MeetingPreferences>(JsonSettingsStore.SerializerOptions));

        Assert.NotNull(AppSettingsValidator.Validate(
            settings with { Preferences = settings.Preferences with { Meetings = chosen with { LiveWordsLanguageCode = "xx-none" } } },
            AppErrorStage.SettingsSave));
    }

    [Theory]
    [InlineData(true, SpeechModelDelivery.Installed, null, true, "Ready", MeetingModelAction.None)]
    [InlineData(true, SpeechModelDelivery.Downloading, 5.0, true, "Ready", MeetingModelAction.None)]
    [InlineData(false, SpeechModelDelivery.Missing, null, true, "Needs a download", MeetingModelAction.Download)]
    [InlineData(false, SpeechModelDelivery.Cancelled, null, true, "Needs a download", MeetingModelAction.Download)]
    [InlineData(false, SpeechModelDelivery.Downloading, 42.9, true, "Downloading 42%", MeetingModelAction.Cancel)]
    [InlineData(false, SpeechModelDelivery.Downloading, null, true, "Downloading...", MeetingModelAction.Cancel)]
    [InlineData(false, SpeechModelDelivery.Activating, null, true, "Starting...", MeetingModelAction.None)]
    [InlineData(false, SpeechModelDelivery.Failed, null, true, "Download failed", MeetingModelAction.TryAgain)]
    [InlineData(false, SpeechModelDelivery.Unknown, null, false, "Checking...", MeetingModelAction.None)]
    [InlineData(false, SpeechModelDelivery.Missing, null, false, "Unavailable", MeetingModelAction.None)]
    [InlineData(false, SpeechModelDelivery.CannotDownload, null, true, "Unavailable", MeetingModelAction.None)]
    public void EachModelStateHasItsWordsAndItsButton(
        bool installed, SpeechModelDelivery stage, double? percent, bool canDownload, string words, MeetingModelAction action)
    {
        var status = MeetingTranscriptionTab.DescribeModel(installed, stage, percent, canDownload, "Ready");
        Assert.Equal((words, action), (status.Text, status.Action));
        Assert.Equal(action != MeetingModelAction.None, status.ActionText is not null);
    }

    [Fact]
    public void SpeakerLabelsSayReadyOrNotAvailableAndOfferNothing()
    {
        Assert.Equal(("Ready", null), (MeetingTranscriptionTab.DescribeSpeakerLabels(true).Text, MeetingTranscriptionTab.DescribeSpeakerLabels(true).ActionText));
        Assert.Equal(("Not available", null), (MeetingTranscriptionTab.DescribeSpeakerLabels(false).Text, MeetingTranscriptionTab.DescribeSpeakerLabels(false).ActionText));
    }

    [Fact]
    public void TheRowSaysWhichEngineStandsIn()
    {
        Assert.Null(MeetingTranscriptionTab.StandInText(LivePreviewEngineChoice.Whisper, false, true));
        Assert.Equal(
            "Parakeet shows live words until Whisper Small is ready.",
            MeetingTranscriptionTab.StandInText(LivePreviewEngineChoice.Whisper, true, false));
        Assert.Equal(
            "Whisper Small shows live words until Parakeet is ready.",
            MeetingTranscriptionTab.StandInText(LivePreviewEngineChoice.Parakeet, false, true));
        Assert.StartsWith(
            "Live words start when this model is on your PC.",
            MeetingTranscriptionTab.StandInText(LivePreviewEngineChoice.Parakeet, false, false),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ALanguageTheNewEngineDoesNotKnowFollowsDictationAgain()
    {
        Assert.Equal("ja", MeetingTranscriptionTab.KeepLanguage("ja", LivePreviewEngineChoice.Whisper));
        Assert.Null(MeetingTranscriptionTab.KeepLanguage("ja", LivePreviewEngineChoice.Parakeet));
        Assert.Equal("de", MeetingTranscriptionTab.KeepLanguage("de", LivePreviewEngineChoice.Parakeet));
        Assert.Equal(LanguageCatalog.AutomaticCode, MeetingTranscriptionTab.KeepLanguage(LanguageCatalog.AutomaticCode, LivePreviewEngineChoice.Parakeet));
        var choices = MeetingTranscriptionTab.BuildLiveLanguageOptions(LivePreviewEngineChoice.Whisper);
        Assert.Equal((null, "Match dictation"), (choices[0].LanguageCode, choices[0].Label));
        Assert.Equal("Automatic", choices[1].Label);
    }

    [Fact]
    public void RemovingAModelSaysWhatEnviousMeetUsesItFor()
    {
        string? Note(MeetingPreferences preferences, FinalAsrEngine? removed, bool whisperSmall = false) =>
            MeetingTranscriptionTab.RemovalNote(preferences, LivePreviewEngineChoice.Parakeet, true, whisperSmall, removed);

        var silent = MeetingPreferences.Default with { LiveWordsEnabled = false };
        var cohere = silent with { TranscriptEngineId = FinalAsrEngineChoices.ToPersistedValue(FinalAsrEngine.CohereSmall) };
        Assert.Null(Note(silent, FinalAsrEngine.Parakeet));
        Assert.Contains("meeting transcripts", Note(cohere, FinalAsrEngine.CohereSmall), StringComparison.Ordinal);
        Assert.Null(Note(cohere, FinalAsrEngine.CohereLarge));

        var whisperLive = MeetingPreferences.Default with { LiveWordsEngine = LivePreviewEngineChoice.Whisper };
        Assert.Contains("live words", Note(whisperLive, removed: null, whisperSmall: true), StringComparison.Ordinal);
        Assert.Null(Note(whisperLive, FinalAsrEngine.Parakeet, whisperSmall: true));
        // Parakeet stands in until the small model is there, so it is the one in use.
        Assert.Contains("live words", Note(whisperLive, FinalAsrEngine.Parakeet), StringComparison.Ordinal);
    }

    [Fact]
    public void TheTabHasThreeGroupsInOrderAndItsOwnModelRows()
    {
        var view = XDocument.Load(Path.Combine(AppRoot(), "Pages", "MeetingTranscriptionView.xaml"));
        Assert.Equal(
            ["{l:T Text='DURING THE CALL'}", "{l:T Text='AFTER THE CALL'}", "{l:T Text='WHO SAID WHAT'}"],
            view.Descendants().Where(e => (string?)e.Attribute("Style") == "{StaticResource BrandSubsectionEyebrowStyle}")
                .Select(e => (string?)e.Attribute("Text")));

        string[] order =
        [
            "LiveWordsDuringMeetingsToggle", "MeetingLiveWordsEngineChangeButton", "MeetingLiveWordsLanguageComboBox",
            "MeetingTranscriptEngineChangeButton", "MeetingTranscriptLanguageComboBox", "MeetingSpeakerLabelsChip",
        ];
        Assert.Equal(order, view.Descendants().Select(e => (string?)e.Attribute(X + "Name") ?? "").Where(order.Contains));

        // A shared list name would let a pick here clear the one in Dictation Settings.
        var rows = view.Descendants().Where(e => e.Name.LocalName == "SpeechModelRowView").ToArray();
        Assert.Equal(SpeechModels.All.Count, rows.Length);
        Assert.All(rows, row => Assert.Equal("MeetingTranscriptionEngine", (string?)row.Attribute("GroupName")));
    }

    // The window and the app cannot run here. These hold the two promises a small edit would break without a sound.
    [Fact]
    public void ADownloadHereNeverSwitchesDictationAndMeetingsNeverReadItsPreview()
    {
        var tab = File.ReadAllText(Path.Combine(AppRoot(), "MainWindow.MeetingTranscription.cs"));
        Assert.Contains("SpeechEngineDownloadRequested?.Invoke(engine)", tab, StringComparison.Ordinal);
        Assert.DoesNotMatch(ChangesDictation(), tab);
        Assert.Matches(ChangesDictation(), File.ReadAllText(Path.Combine(AppRoot(), "MainWindow.SpeechEngine.cs")));

        var calls = File.ReadAllText(Path.Combine(AppRoot(), "App.MeetingCalls.cs"));
        Assert.Contains("LiveWordsEngine ?? _settings.Preferences.LivePreviewEngine", calls, StringComparison.Ordinal);
        Assert.Contains(
            "MeetingTranscriptionTab.EffectiveLiveLanguage(_settings.Preferences.EffectiveMeetings, CurrentWhisperLanguage())",
            calls,
            StringComparison.Ordinal);
        Assert.DoesNotContain("LivePreviewEnabled", calls, StringComparison.Ordinal);
        Assert.DoesNotContain("_livePreviewOptions", calls, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"ApplySelectedEngineCard|TriggerAutoSaveAsync|TrySaveAsync|UpdateSettingsAsync|SpeechModelChosen\(FinalAsrEngine engine\)\s*\{", RegexOptions.None, 1000)]
    private static partial Regex ChangesDictation();
}
