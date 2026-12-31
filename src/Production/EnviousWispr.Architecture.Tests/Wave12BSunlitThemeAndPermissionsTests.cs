using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using EnviousWispr.Audio;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Onboarding;
using EnviousWispr.Presentation;
using Xunit;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Guards Wave 12B Sunlit Light Theme gating/contrast (#5454) and unified permission rows (#5476).</summary>
public sealed class Wave12BSunlitThemeAndPermissionsTests
{
    private const string XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";
    private const string PresentationNamespace = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    [Theory]
    [InlineData(true, true, false, false, SunlitBackdropMode.Sunlit)]
    [InlineData(false, true, false, false, SunlitBackdropMode.Hidden)]
    [InlineData(true, false, false, false, SunlitBackdropMode.PlainLight)]
    [InlineData(true, true, false, true, SunlitBackdropMode.PlainLight)]
    [InlineData(true, true, true, false, SunlitBackdropMode.Hidden)]
    [InlineData(false, false, true, true, SunlitBackdropMode.Hidden)]
    public void SunlitThemePolicyActivatesOnlyForLightWithEffectsAndStandardContrast(
        bool isLight,
        bool advancedEffects,
        bool highContrast,
        bool forceReduceTransparency,
        SunlitBackdropMode expectedMode)
    {
        var plan = SunlitThemePresentation.Resolve(
            isLightTheme: isLight,
            advancedEffectsEnabled: advancedEffects,
            highContrastEnabled: highContrast,
            forceReduceTransparency: forceReduceTransparency);

        Assert.Equal(expectedMode, plan.Mode);
        Assert.Equal(expectedMode == SunlitBackdropMode.Sunlit, plan.IsSunlitActive);
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData("yes", true)]
    [InlineData("on", true)]
    [InlineData("0", false)]
    [InlineData("false", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void SunlitEnvironmentFlagParsingHandlesExpectedTokens(string? raw, bool expected) =>
        Assert.Equal(expected, SunlitThemePresentation.ParseFlagEnvironmentVariable(raw));

    [Fact]
    public void DesignTokensDeclareSunlitBrushesAcrossAllThemesAndKeepWcagAaContrast()
    {
        var root = FindRepositoryRoot();
        var tokensPath = Path.Combine(root, "src", "Production", "EnviousWispr.App", "Theme", "DesignTokens.xaml");
        var doc = XDocument.Load(tokensPath);

        var dictionaries = doc.Descendants(XName.Get("ResourceDictionary", PresentationNamespace))
            .Where(d => d.Attribute(XName.Get("Key", XamlNamespace)) is not null)
            .ToDictionary(d => (string)d.Attribute(XName.Get("Key", XamlNamespace))!, StringComparer.Ordinal);

        var sunlitKeys = new[]
        {
            "BrandSunlitPageBaseBrush",
            "BrandSunlitSunriseGlowBrush",
            "BrandSunlitShadeGlowBrush",
            "BrandSunlitQuietSurfaceBrush",
        };

        foreach (var theme in new[] { "Light", "Dark", "HighContrast" })
        {
            var dict = dictionaries[theme];
            var keys = dict.Elements()
                .Select(e => (string?)e.Attribute(XName.Get("Key", XamlNamespace)))
                .Where(k => k is not null)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var key in sunlitKeys)
            {
                Assert.Contains(key, keys);
            }
        }

        var light = dictionaries["Light"];
        var lightForegrounds = new[]
        {
            GetColorHex(light, "BrandTextPrimaryColor"),
            GetColorHex(light, "BrandTextBodyColor"),
            GetColorHex(light, "BrandTextSecondaryColor"),
            GetColorHex(light, "BrandTextTertiaryColor"),
        };

        var baseBrush = FindBrush(light, "BrandSunlitPageBaseBrush");
        var sunriseBrush = FindBrush(light, "BrandSunlitSunriseGlowBrush");
        var shadeBrush = FindBrush(light, "BrandSunlitShadeGlowBrush");

        var baseColors = baseBrush.Descendants(XName.Get("GradientStop", PresentationNamespace))
            .Select(s => ParseArgb((string)s.Attribute("Color")!))
            .ToArray();
        Assert.True(baseColors.Length >= 2);

        foreach (var surface in baseColors)
        {
            foreach (var fg in lightForegrounds)
            {
                var fgRgb = ParseArgb(fg);
                Assert.True(
                    ContrastRatio(fgRgb, surface) >= 4.5,
                    $"Sunlit base stop {fg} vs #{surface.R:X2}{surface.G:X2}{surface.B:X2} must clear 4.5:1.");
            }
        }

        var sunrisePeak = ParseArgb((string)sunriseBrush.Descendants(XName.Get("GradientStop", PresentationNamespace)).First().Attribute("Color")!);
        var shadePeak = ParseArgb((string)shadeBrush.Descendants(XName.Get("GradientStop", PresentationNamespace)).First().Attribute("Color")!);
        foreach (var fg in lightForegrounds)
        {
            var fgRgb = ParseArgb(fg);
            var overBase = baseColors[0];
            var compositedSunrise = CompositeOver(sunrisePeak, overBase);
            var compositedShade = CompositeOver(shadePeak, overBase);
            Assert.True(ContrastRatio(fgRgb, compositedSunrise) >= 4.5, $"Sunlit sunrise peak vs {fg} dropped below 4.5:1.");
            Assert.True(ContrastRatio(fgRgb, compositedShade) >= 4.5, $"Sunlit shade peak vs {fg} dropped below 4.5:1.");
        }
    }

    [Fact]
    public void MainWindowAndOnboardingDeclareCollapsedSunlitLayersWithDynamicObservers()
    {
        var root = FindRepositoryRoot();
        var mainWindowDoc = XDocument.Load(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.xaml"));
        var onboardingDoc = XDocument.Load(Path.Combine(root, "src", "Production", "EnviousWispr.App", "Pages", "OnboardingPageView.xaml"));

        var sunlitLayer = FindNamed(mainWindowDoc, "SunlitBackdropLayer");
        Assert.Equal("False", (string?)sunlitLayer.Attribute("IsHitTestVisible"));
        Assert.Equal("Collapsed", (string?)sunlitLayer.Attribute("Visibility"));

        var host = sunlitLayer.Parent;
        Assert.NotNull(host);
        Assert.Equal("WindowRoot", (string?)host!.Attribute(XName.Get("Name", XamlNamespace)));
        Assert.Contains(host.Elements(), e => (string?)e.Attribute(XName.Get("Name", XamlNamespace)) == "ShellContentGrid");

        var quietLayer = FindNamed(onboardingDoc, "OnboardingSunlitQuietLayer");
        Assert.Equal("False", (string?)quietLayer.Attribute("IsHitTestVisible"));
        Assert.Equal("Collapsed", (string?)quietLayer.Attribute("Visibility"));
        Assert.Equal("3", (string?)quietLayer.Attribute("Grid.RowSpan"));

        var chromeCode = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.ChromeAndFeedback.cs"));
        Assert.Contains("SunlitThemePresentation.Resolve(", chromeCode, StringComparison.Ordinal);
        Assert.Contains("SetWindowSubclass(", chromeCode, StringComparison.Ordinal);
        Assert.Contains("SunlitWmSettingChange", chromeCode, StringComparison.Ordinal);
        Assert.Contains("TryReadAdvancedEffectsEnabled()", chromeCode, StringComparison.Ordinal);
        Assert.Contains("ThemeResourceLookup.IsHighContrastActive()", chromeCode, StringComparison.Ordinal);
        Assert.Contains("ApplySunlitBackdrop()", chromeCode, StringComparison.Ordinal);
        Assert.DoesNotContain("HighContrastChanged", chromeCode, StringComparison.Ordinal);
        Assert.DoesNotContain("AdvancedEffectsEnabledChanged", chromeCode, StringComparison.Ordinal);
        Assert.DoesNotContain("ColorValuesChanged", chromeCode, StringComparison.Ordinal);

        var mainCode = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.xaml.cs"));
        Assert.Contains("InitializeSunlitThemeObserver()", mainCode, StringComparison.Ordinal);
        Assert.Contains("DisposeSunlitThemeObserver()", mainCode, StringComparison.Ordinal);
        Assert.Contains("ApplySunlitBackdrop()", mainCode, StringComparison.Ordinal);
    }

    [Fact]
    public void PermissionRowPresentationUnifiesSettingsAndOnboardingStatesAcrossAllConsents()
    {
        var readinessOk = MicrophoneReadinessReport.For(MicrophoneConsent.Allowed, "Studio Mic");
        var settingsAllowed = PermissionRowPresentation.ForSettingsMicrophone(readinessOk, MicrophoneConsent.Allowed);
        Assert.True(settingsAllowed.ShowAllowedBadge);
        Assert.False(settingsAllowed.ShowActionButton);
        Assert.Equal("Open settings", settingsAllowed.ActionLabel);
        Assert.Equal(readinessOk.Sentence, settingsAllowed.StatusText);

        var readinessBlocked = MicrophoneReadinessReport.For(MicrophoneConsent.Blocked, null);
        var settingsBlocked = PermissionRowPresentation.ForSettingsMicrophone(readinessBlocked, MicrophoneConsent.Blocked);
        Assert.False(settingsBlocked.ShowAllowedBadge);
        Assert.True(settingsBlocked.ShowActionButton);
        Assert.Equal(readinessBlocked.Sentence, settingsBlocked.StatusText);

        var readinessUnknown = MicrophoneReadinessReport.For(MicrophoneConsent.Unknown, "Studio Mic");
        var settingsUnknown = PermissionRowPresentation.ForSettingsMicrophone(readinessUnknown, MicrophoneConsent.Unknown);
        Assert.False(settingsUnknown.ShowAllowedBadge);
        Assert.True(settingsUnknown.ShowActionButton);
        Assert.Equal("Open settings", settingsUnknown.ActionLabel);

        var onboardingAllowed = PermissionRowPresentation.ForOnboardingMicrophone(null, MicrophoneConsent.Allowed);
        Assert.True(onboardingAllowed.ShowAllowedBadge);
        Assert.False(onboardingAllowed.ShowActionButton);
        Assert.Contains("dictation", onboardingAllowed.StatusText, StringComparison.OrdinalIgnoreCase);

        var onboardingUnknown = PermissionRowPresentation.ForOnboardingMicrophone(null, MicrophoneConsent.Unknown);
        Assert.False(onboardingUnknown.ShowAllowedBadge);
        Assert.True(onboardingUnknown.ShowActionButton);
        Assert.Equal("Windows microphone access could not be verified.", onboardingUnknown.StatusText);

        var onboardingBlocked = PermissionRowPresentation.ForOnboardingMicrophone(null, MicrophoneConsent.Blocked);
        Assert.False(onboardingBlocked.ShowAllowedBadge);
        Assert.True(onboardingBlocked.ShowActionButton);
        Assert.Contains("Privacy Settings", onboardingBlocked.StatusText, StringComparison.Ordinal);

        // Permissive Continue rule stays intact for Unknown so fresh/locked-down profiles cannot strand setup.
        var flow = new OnboardingFlow();
        flow.ForceStepForUat(OnboardingStep.Permissions);
        Assert.True(flow.ContinueFromPermissions(MicrophoneConsent.Unknown));
        Assert.Equal(OnboardingStep.Key, flow.Step);
    }

    [Fact]
    public void SettingsAndOnboardingPermissionRowsFollowCalmSingleRowShapeWithoutLegacyAttentionBadges()
    {
        var root = FindRepositoryRoot();
        var settingsDoc = AppXamlSources.LoadMainWindowAndPagesDocument(root);
        var onboardingDoc = XDocument.Load(Path.Combine(root, "src", "Production", "EnviousWispr.App", "Pages", "OnboardingPageView.xaml"));

        var permissionsSection = FindNamed(settingsDoc, "PermissionsSection");
        var settingsButton = FindNamed(permissionsSection, "PermissionsOpenMicrophoneSettingsButton");
        Assert.Equal("{l:T Text='Open settings'}", (string?)settingsButton.Attribute("Content"));
        Assert.Equal(
            "{l:T Text='Open microphone privacy settings'}",
            (string?)settingsButton.Attribute("AutomationProperties.Name"));
        Assert.Single(
            permissionsSection.Descendants(XName.Get("Button", PresentationNamespace)),
            b => (string?)b.Attribute("Click") == "OpenMicrophonePrivacyButton_Click");

        var settingsAllowedBadge = FindNamed(permissionsSection, "PermissionsMicrophoneAllowedBadge");
        Assert.Equal(
            "{l:T Text='Microphone permission: Allowed'}",
            (string?)settingsAllowedBadge.Attribute("AutomationProperties.Name"));
        var allowedText = settingsAllowedBadge.Descendants(XName.Get("TextBlock", PresentationNamespace)).Single();
        Assert.Equal("{l:T Text='Allowed'}", (string?)allowedText.Attribute("Text"));

        var onboardingPanel = FindNamed(onboardingDoc, "OnboardingPermissionsPanel");
        var onboardingAllowedBadge = FindNamed(onboardingPanel, "OnboardingMicAllowedBadge");
        Assert.Equal(
            "{l:T Text='Microphone permission: Allowed'}",
            (string?)onboardingAllowedBadge.Attribute("AutomationProperties.Name"));
        var onboardingAllowedText = onboardingAllowedBadge.Descendants(XName.Get("TextBlock", PresentationNamespace)).Single();
        Assert.Equal("{l:T Text='Allowed'}", (string?)onboardingAllowedText.Attribute("Text"));

        var onboardingButton = FindNamed(onboardingPanel, "OnboardingOpenMicSettingsButton");
        Assert.Equal("{l:T Text='Open settings', Context='Windows settings'}", (string?)onboardingButton.Attribute("Content"));
        Assert.Equal(
            "{l:T Text='Open microphone privacy settings'}",
            (string?)onboardingButton.Attribute("AutomationProperties.Name"));

        foreach (var removedName in new[]
                 {
                     "OnboardingRefreshMicButton",
                     "OnboardingMicNeedsAttentionBadge",
                     "PermissionsMicrophoneAttentionBadge",
                 })
        {
            Assert.DoesNotContain(
                onboardingDoc.Descendants(),
                e => (string?)e.Attribute(XName.Get("Name", XamlNamespace)) == removedName);
            Assert.DoesNotContain(
                settingsDoc.Descendants(),
                e => (string?)e.Attribute(XName.Get("Name", XamlNamespace)) == removedName);
        }

        var audioCode = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.AudioAndChimes.cs"));
        Assert.Contains("PermissionRowPresentation.ForSettingsMicrophone(", audioCode, StringComparison.Ordinal);

        var onboardingRenderCode = File.ReadAllText(Path.Combine(root, "src", "Production", "EnviousWispr.App", "MainWindow.Onboarding.Rendering.cs"));
        Assert.Contains("PermissionRowPresentation.ForOnboardingMicrophone(", onboardingRenderCode, StringComparison.Ordinal);
        Assert.Contains("Windows microphone access could not be verified.", onboardingRenderCode, StringComparison.Ordinal);
    }

    [Fact]
    public void WindowsMicrophoneConsentSupportsUatEnvironmentOverrideWithoutMutatingRegistry()
    {
        var previous = Environment.GetEnvironmentVariable(WindowsMicrophoneConsent.UatEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(WindowsMicrophoneConsent.UatEnvironmentVariable, null);
            Assert.False(WindowsMicrophoneConsent.TryReadUatOverride(out _));

            Environment.SetEnvironmentVariable(WindowsMicrophoneConsent.UatEnvironmentVariable, "allowed");
            Assert.True(WindowsMicrophoneConsent.TryReadUatOverride(out var allowedConsent));
            Assert.Equal(MicrophoneConsent.Allowed, allowedConsent);
            Assert.Equal(MicrophoneConsent.Allowed, WindowsMicrophoneConsent.Read());

            Environment.SetEnvironmentVariable(WindowsMicrophoneConsent.UatEnvironmentVariable, "blocked");
            Assert.True(WindowsMicrophoneConsent.TryReadUatOverride(out var blockedConsent));
            Assert.Equal(MicrophoneConsent.Blocked, blockedConsent);
            Assert.Equal(MicrophoneConsent.Blocked, WindowsMicrophoneConsent.Read());

            Environment.SetEnvironmentVariable(WindowsMicrophoneConsent.UatEnvironmentVariable, "unknown");
            Assert.True(WindowsMicrophoneConsent.TryReadUatOverride(out var unknownConsent));
            Assert.Equal(MicrophoneConsent.Unknown, unknownConsent);
            Assert.Equal(MicrophoneConsent.Unknown, WindowsMicrophoneConsent.Read());

            Environment.SetEnvironmentVariable(WindowsMicrophoneConsent.UatEnvironmentVariable, "invalid");
            Assert.False(WindowsMicrophoneConsent.TryReadUatOverride(out _));
        }
        finally
        {
            Environment.SetEnvironmentVariable(WindowsMicrophoneConsent.UatEnvironmentVariable, previous);
        }
    }

    [Fact]
    public void Wave12BFilesContainNoEmOrEnDashes()
    {
        var root = FindRepositoryRoot();
        var targets = new[]
        {
            Path.Combine(root, "src", "Production", "EnviousWispr.Presentation", "SunlitThemePresentation.cs"),
            Path.Combine(root, "src", "Production", "EnviousWispr.Presentation", "PermissionRowPresentation.cs"),
            Path.Combine(root, "src", "Production", "EnviousWispr.Audio", "WindowsMicrophoneConsent.cs"),
            Path.Combine(root, "src", "Production", "EnviousWispr.Architecture.Tests", "Wave12BSunlitThemeAndPermissionsTests.cs"),
        };

        foreach (var path in targets)
        {
            var text = File.ReadAllText(path);
            Assert.DoesNotContain('\u2014', text);
            Assert.DoesNotContain('\u2013', text);
        }
    }

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "Production", "EnviousWispr.App", "EnviousWispr.App.csproj")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Repository root not found.");
    }

    private static XElement FindNamed(XContainer root, string name) =>
        root.Descendants().Single(e => (string?)e.Attribute(XName.Get("Name", XamlNamespace)) == name);

    private static XElement FindBrush(XElement dict, string key) =>
        dict.Elements().Single(e => (string?)e.Attribute(XName.Get("Key", XamlNamespace)) == key);

    private static string GetColorHex(XElement dict, string key) =>
        dict.Elements(XName.Get("Color", PresentationNamespace))
            .Single(e => (string?)e.Attribute(XName.Get("Key", XamlNamespace)) == key)
            .Value
            .Trim();

    private readonly record struct ArgbColor(byte A, byte R, byte G, byte B);

    private static ArgbColor ParseArgb(string hex)
    {
        var span = hex.AsSpan().TrimStart('#');
        if (span.Length == 6)
        {
            return new ArgbColor(
                255,
                byte.Parse(span[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                byte.Parse(span[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                byte.Parse(span[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        }

        if (span.Length == 8)
        {
            return new ArgbColor(
                byte.Parse(span[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                byte.Parse(span[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                byte.Parse(span[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                byte.Parse(span[6..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        }

        throw new FormatException($"Unsupported hex color '{hex}'.");
    }

    private static ArgbColor CompositeOver(ArgbColor top, ArgbColor bottom)
    {
        var alpha = top.A / 255.0;
        var inv = 1.0 - alpha;
        return new ArgbColor(
            255,
            (byte)Math.Round(top.R * alpha + bottom.R * inv),
            (byte)Math.Round(top.G * alpha + bottom.G * inv),
            (byte)Math.Round(top.B * alpha + bottom.B * inv));
    }

    private static double ContrastRatio(ArgbColor a, ArgbColor b)
    {
        var l1 = RelativeLuminance(a);
        var l2 = RelativeLuminance(b);
        return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
    }

    private static double RelativeLuminance(ArgbColor c)
    {
        static double Channel(byte v)
        {
            var srgb = v / 255.0;
            return srgb <= 0.03928 ? srgb / 12.92 : Math.Pow((srgb + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }
}
