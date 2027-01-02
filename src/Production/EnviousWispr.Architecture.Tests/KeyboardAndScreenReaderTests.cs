using System.Text.RegularExpressions;
using System.Xml.Linq;
using EnviousWispr.Core.Input;

namespace EnviousWispr.Architecture.Tests;

/// <summary>What a person gets with the keyboard alone, or through a screen reader (#660).</summary>
public sealed class KeyboardAndScreenReaderTests
{
    private const uint VkTab = 0x09;
    private const uint VkLShift = 0xA0;
    private const uint VkLControl = 0xA2;
    private const uint VkRAlt = 0xA5;

    [Theory]
    [InlineData(' ', false)]
    [InlineData('A', false)]
    [InlineData('5', false)]
    [InlineData('A', true)]
    [InlineData('\r', false)]
    public void AKeyThatTypesIsNeverRecordedAsAShortcut(char key, bool shift)
    {
        foreach (var capture in EverySlot())
        {
            if (shift)
            {
                capture.Process(VkLShift, isKeyDown: true);
            }

            Assert.Equal(KeybindCaptureStatus.InvalidAttempt, capture.Process(key, isKeyDown: true).Status);
        }
    }

    [Theory]
    [InlineData(0x77u, "F8")]
    [InlineData(0xA3u, "RightCtrl")]
    [InlineData(0xA1u, "RightShift")]
    [InlineData(0x5Cu, "RightWin")]
    [InlineData(0x13u, "Pause")]
    [InlineData(0x91u, "ScrollLock")]
    public void AKeyThatTypesNothingIsStillRecordedAlone(uint key, string gesture)
    {
        var capture = EverySlot()[0];
        var step = capture.Process(key, isKeyDown: true);
        if (step.Status == KeybindCaptureStatus.Listening)
        {
            step = capture.Process(key, isKeyDown: false);
        }

        Assert.Equal((KeybindCaptureStatus.Committed, gesture), (step.Status, step.GestureText));
    }

    [Theory]
    [InlineData("Space")]
    [InlineData("A")]
    [InlineData("Shift+A")]
    public void AShortcutSomeoneAlreadySavedStillReads(string saved) =>
        Assert.True(HotkeyGestureParser.Parse(saved).Succeeded);

    [Fact]
    public void TabLeavesTheShortcutAsItWas() =>
        Assert.All(EverySlot(), capture =>
            Assert.Equal(KeybindCaptureStatus.Cancelled, capture.Process(VkTab, isKeyDown: true).Status));

    [Fact]
    public void RightAltOnAnAltGrKeyboardIsNotAnsweredWithTryRightAlt()
    {
        var capture = EverySlot()[0];
        capture.Process(VkLControl, isKeyDown: true);
        capture.Process(VkRAlt, isKeyDown: true);
        capture.Process(VkRAlt, isKeyDown: false);
        var answer = capture.Process(VkLControl, isKeyDown: false);

        Assert.Equal(KeybindCaptureStatus.InvalidAttempt, answer.Status);
        Assert.DoesNotContain("RightAlt", answer.HintMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void OnlyARecordingTheButtonStartedWritesAShortcutBox() =>
        Assert.DoesNotContain("new HotkeyGesture(", Source("MainWindow.Keybinds.cs"), StringComparison.Ordinal);

    [Theory]
    [InlineData("MainWindow.History.cs")]
    [InlineData("MainWindow.Dictionary.cs")]
    [InlineData("MainWindow.Navigation.cs")]
    [InlineData("MainWindow.MeetingCalls.cs")]
    [InlineData("MainWindow.WordsAndSnippets.cs")]
    [InlineData("Pages/TranscribeFile/TranscribeFilePageView.xaml.cs")]
    [InlineData("Pages/DictionaryPageView.xaml.cs")]
    [InlineData("Controls/PolishBeforeAfterDemoControl.xaml.cs")]
    public void TheChosenTabIsSaidAsWellAsDrawn(string file)
    {
        Assert.Contains("ApplyChosenState(", Source(file), StringComparison.Ordinal);
        Assert.DoesNotMatch(@"\.Style = [^;]+\? (activeTab|active|activeStyle|activeButtonStyle|idleButtonStyle|normal) : (normalTab|normal|quietStyle|idleButtonStyle|activeButtonStyle|active);", Source(file));
    }

    [Theory]
    [InlineData("MainWindow.ChromeAndFeedback.cs", "Speak(OperationInfoBar")]
    [InlineData("MainWindow.History.Cards.cs", "AnnounceCopied(")]
    [InlineData("MainWindow.History.Recovery.cs", "AnnounceCopied(")]
    [InlineData("Pages/TranscribeFile/TranscribeFileDoneSide.xaml.cs", "AnnounceCopied(")]
    [InlineData("Pages/MeetingDetailView.xaml.cs", "AnnounceCopied(")]
    [InlineData("MainWindow.WordsAndSnippets.cs", "SetLiveRegion(errorText,")]
    [InlineData("Services/SpokenPunctuationConfigureDialog.cs", "rejectionText,\n                    editor.RejectionMessage")]
    [InlineData("MainWindow.OpenAiAuth.cs", "SetLiveText(ChatGptSubtitleText,")]
    [InlineData("Controls/FeedbackPopoverView.xaml.cs", "EmailValidationText,\n            showEmailError")]
    [InlineData("MainWindow.MeetingSummary.cs", "Speak(_meetingDetailView.MeetingSummaryStatusText,")]
    [InlineData("MainWindow.Meetings.cs", "Speak(view.MeetingDetailStatusText,")]
    [InlineData("MainWindow.History.cs", "SetName(HistoryDateFilterButton")]
    [InlineData("MainWindow.History.cs", "SetName(HistoryAppFilterButton")]
    [InlineData("MainWindow.Onboarding.Rendering.cs", "SetName(OnboardingSuggestedLanguageButton")]
    public void WhatTheEyeSeesIsAlsoSaid(string file, string call) =>
        Assert.Contains(call, Source(file).ReplaceLineEndings("\n"), StringComparison.Ordinal);

    [Fact]
    public void AShortcutHintIsWrittenInTheCardOfTheBoxBeingRecorded()
    {
        var view = XDocument.Load(AppPath("Pages/Settings/KeybindsSectionView.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        // A card with no line of its own uses the page's line, which sits under the shortcuts card.
        string HintBeside(string box) => view.Descendants()
            .Single(element => (string?)element.Attribute(x + "Name") == box)
            .Ancestors().First(element => ((string?)element.Attribute("Style"))?.Contains("BrandSettingsCardStyle", StringComparison.Ordinal) == true)
            .Descendants().Select(element => (string?)element.Attribute(x + "Name"))
            .SingleOrDefault(name => name?.EndsWith("CaptureHintText", StringComparison.Ordinal) == true) ?? "KeybindCaptureHintText";

        var code = Source("MainWindow.Keybinds.cs");
        var shortcutSlots = Regex.Match(code, @"slot is ((?:KeybindCaptureSlot\.\w+|or|\s)+)\? \(KeybindCaptureHintText, RecordingCaptureHintText\)").Groups[1].Value;
        var fields = view.Descendants().Where(element => element.Name.LocalName == "ShortcutField").ToArray();

        Assert.Equal(7, fields.Length);
        Assert.All(fields, field => Assert.Equal(
            Regex.IsMatch(shortcutSlots, $@"\.{(string?)field.Attribute("Tag")}\b") ? "KeybindCaptureHintText" : "RecordingCaptureHintText",
            HintBeside((string)field.Attribute(x + "Name")!)));
    }

    [Fact]
    public void EveryShortcutFieldNamesASlotOfItsOwn()
    {
        // The click reads the slot from the tag; one that names no slot does nothing at all.
        var slots = Regex.Match(Source("MainWindow.Keybinds.cs"), @"enum KeybindCaptureSlot\s*\{([^}]*)\}").Groups[1].Value
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var tags = XDocument.Load(AppPath("Pages/Settings/KeybindsSectionView.xaml")).Descendants()
            .Where(element => element.Name.LocalName == "ShortcutField")
            .Select(element => (string?)element.Attribute("Tag"));

        Assert.Equal(slots.Order(), tags.Order());
    }

    [Fact]
    public void AButtonDrawnAsChosenFromTheStartSaysSo()
    {
        var chosen = Directory.EnumerateFiles(AppPath("."), "*.xaml", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .SelectMany(path => XDocument.Load(path).Descendants())
            .Where(element => element.Name.LocalName == "Button" &&
                ((string?)element.Attribute("Style"))?.Contains("ActiveButtonStyle", StringComparison.Ordinal) == true &&
                (string?)element.Attribute("Content") is not ("Hide edits" or "{l:T Text='Hide edits'}"))
            .ToArray();

        Assert.NotEmpty(chosen);
        // The word may be written in the file or asked from the translation table.
        Assert.All(chosen, button => Assert.True(
            (string?)button.Attribute("AutomationProperties.ItemStatus") is "Selected" or "{l:T Text='Selected'}",
            button.ToString()));
    }

    [Theory]
    [InlineData("Controls/FeedbackPopoverView.xaml", "EmailValidationText")]
    [InlineData("Pages/Settings/AiPolishSectionView.xaml", "ChatGptSubtitleText")]
    public void ASpokenTextIsMarkedLive(string file, string name)
    {
        var text = XDocument.Load(AppPath(file)).Descendants().Single(element =>
            element.Attributes().Any(attribute => attribute.Name.LocalName == "Name" && attribute.Value == name));
        Assert.NotNull(text.Attribute("AutomationProperties.LiveSetting"));
    }

    [Fact]
    public void EveryShortcutFieldSaysWhatItIsFor()
    {
        var names = XDocument.Load(AppPath("Pages/Settings/KeybindsSectionView.xaml")).Descendants()
            .Where(element => element.Name.LocalName == "ShortcutField")
            .Select(element => (string?)element.Attribute("RowName"))
            .ToArray();

        Assert.Equal(7, names.Length);
        Assert.All(names, name => Assert.False(string.IsNullOrEmpty(name)));
        Assert.Equal(names.Length, names.Distinct().Count());
        Assert.Contains("AutomationProperties.SetName(this, $\"{RowName}, {SpokenKeys}, ", Source("Controls/ShortcutField.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public void TheWordButtonTheSetupKeyAndItsCardsSayWhichTheyAre()
    {
        var dictionary = XDocument.Load(AppPath("Pages/DictionaryPageView.xaml"));
        var setup = XDocument.Load(AppPath("Pages/OnboardingPageView.xaml"));
        var controls = dictionary.Descendants()
            .Where(element => (string?)element.Attribute("Click") == "EditWordRowButton_Click")
            .Concat(setup.Descendants().Where(element => element.Attributes().Any(attribute =>
                attribute.Value == "OnboardingKeycapButton" ||
                (element.Name.LocalName == "RadioButton" && attribute.Value.StartsWith("OnboardingPolish", StringComparison.Ordinal)) ||
                attribute.Value.StartsWith("OnboardingSeeAllEgOne", StringComparison.Ordinal) && element.Name.LocalName == "RadioButton")))
            .ToArray();

        Assert.Equal(7, controls.Length);
        Assert.All(controls, element => Assert.Contains(element.Attributes(), attribute =>
            attribute.Name.LocalName is "AutomationProperties.LabeledBy" or "AutomationProperties.Name" &&
            !attribute.Value.StartsWith("Current dictation", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("Composition/SessionFinalizationEffects.cs", "on Home")]
    [InlineData("MainWindow.MeetingCalls.cs", "Speech Engine settings")]
    [InlineData("../EnviousWispr.Presentation/MeetingPresentation.cs", "Transcription settings")]
    [InlineData("../EnviousWispr.Core/Presentation/OnboardingClosingFilmEngine.cs", "open Settings, then")]
    [InlineData("../EnviousWispr.Presentation/OnboardingCopy.cs", "open Settings, then")]
    [InlineData("../EnviousWispr.Core/Presentation/OnboardingClosingFilmEngine.cs", "Check out Your Words")]
    [InlineData("Controls/OnboardingClosingFilmControl.xaml", "Check out Your Words")]
    [InlineData("MainWindow.AiPolish.cs", "Open Diagnostics")]
    public void NoMessageSendsAPersonToAPageThatIsNotThere(string file, string wrongName) =>
        Assert.DoesNotContain(wrongName, Source(file), StringComparison.Ordinal);

    private static KeybindCaptureStateMachine[] EverySlot() =>
    [
        new(allowModifierOnly: true, allowEscapeAsBinding: false),
        new(allowModifierOnly: false, allowEscapeAsBinding: true),
        new(allowModifierOnly: false, allowEscapeAsBinding: false),
        new(allowModifierOnly: false, allowEscapeAsBinding: false, allowClear: true),
        new(allowModifierOnly: true, allowEscapeAsBinding: false, allowClear: true),
    ];

    private static string Source(string file) => File.ReadAllText(AppPath(file));

    private static string AppPath(string file)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "EnviousWispr.Windows.slnx")))
        {
            root = root.Parent;
        }

        Assert.NotNull(root);
        return Path.Combine(AppXamlSources.AppDirectory(root.FullName), file);
    }
}
