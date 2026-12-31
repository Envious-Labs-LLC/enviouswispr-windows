using System.Runtime.InteropServices;
using EnviousWispr.App.Controls;
using EnviousWispr.App.Services;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.Win32;
using Windows.System;
using Windows.UI.ViewManagement;

namespace EnviousWispr.App;

public sealed partial class MainWindow
{
    private void SetOnboardingReliabilityNotice(string title, string message)
    {
        _pendingOnboardingReliabilityNotice = (title, message);
        if (OnboardingReliabilityInfoBar is not null)
        {
            OnboardingReliabilityInfoBar.Title = title;
            OnboardingReliabilityInfoBar.Message = message;
            OnboardingReliabilityInfoBar.IsOpen = true;
        }
    }

    public void SetReliabilityNotice(string title, string message, bool isError = false) =>
        ShowMessage(
            title,
            message,
            isError ? InfoBarSeverity.Error : InfoBarSeverity.Warning);

    // Set on a start that could not read the saved files: every change made on it is refused.
    private readonly string? _whyNotSaved;
    private bool _explainedNotSaved;

    /// <summary>Says why a change is not saved, once per start. Null when this start saves, or it was already said.</summary>
    internal string? ExplainNotSaved()
    {
        if (_explainedNotSaved || _whyNotSaved is not { } why)
        {
            return null;
        }

        _explainedNotSaved = true;
        ShowMessage(SavedFilesCopy.NotSavedTitle, why, InfoBarSeverity.Error);
        return why;
    }

    /// <summary>True when this refusal comes from a start that cannot save and the reason was shown just now.</summary>
    private bool ExplainedNotSaved(SettingsSaveRefusal? refusal) =>
        refusal is SettingsSaveRefusal.StorageUnavailable && ExplainNotSaved() is not null;

    private string DescribeRefusal(SettingsSaveRefusal? refusal) =>
        refusal is SettingsSaveRefusal.StorageUnavailable && _whyNotSaved is { } why
            ? why
            : SettingsSaveRefusalCopy.Describe(refusal);

    private static void ApplySegmentButtonState(Button? button, bool selected)
    {
        if (button is null)
        {
            return;
        }

        ApplyChosenState(
            button,
            selected,
            (Style)Application.Current.Resources["BrandSegmentedActiveButtonStyle"],
            (Style)Application.Current.Resources["BrandSegmentedButtonStyle"]);
    }

    /// <summary>Draws which button of a row is chosen, and says it: a style is nothing to a screen reader.</summary>
    internal static void ApplyChosenState(Button button, bool chosen, Style? chosenStyle, Style? otherStyle)
    {
        button.Style = chosen ? chosenStyle : otherStyle;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(button, chosen ? Loc.T("Selected") : string.Empty);
    }

    private bool _isContentDialogOpen;

    /// <summary>Shows a modal ContentDialog sequentially so rapid clicks or hotkeys never collide with COMException.</summary>
    internal async Task<ContentDialogResult?> TryShowContentDialogAsync(ContentDialog dialog)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        if (_session.Closing || _shuttingDownProductWindows || _isContentDialogOpen)
        {
            return null;
        }

        _isContentDialogOpen = true;
        try
        {
            BrandDialog.Apply(dialog, WindowRoot.ActualTheme);
            return await dialog.ShowAsync().AsTask().ConfigureAwait(true);
        }
        catch (COMException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        finally
        {
            _isContentDialogOpen = false;
        }
    }

    /// <summary>Asks before something that cannot be undone.</summary>
    private async Task<bool> ConfirmAsync(string title, string body, string confirmLabel, string? closeLabel = null)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = title,
            Content = body,
            PrimaryButtonText = confirmLabel,
            PrimaryButtonStyle = (Style)Application.Current.Resources["BrandDestructiveButtonStyle"],
            CloseButtonText = closeLabel ?? Loc.T("Keep them"),
            DefaultButton = ContentDialogButton.Close,
        };

        return await TryShowContentDialogAsync(dialog).ConfigureAwait(true) == ContentDialogResult.Primary;
    }

    /// <summary>
    /// Hides a section's eyebrow when it merely repeats the page title above it.
    /// </summary>
    /// <remarks>
    /// On a page showing ONE section the small-caps eyebrow sits a few pixels under the page
    /// title saying the same word: "Sounds" over "SOUNDS". Splitting the pages made this worse,
    /// because most pages now show exactly one section. Where the eyebrow does real work -
    /// Transcription shows an engine section and a cleanup section - it stays.
    ///
    /// Shared by BOTH pages. The first version lived inside the settings page only, so Open Source
    /// Licenses kept showing "OPEN SOURCE LICENSES" under "Open Source Licenses" - the exact case
    /// the rule was written for, on the one page the rule never ran. Only an EXACT match collapses:
    /// Permissions shows "PERMISSIONS AND PRIVACY" and Updates shows "UPDATES" under "Check for
    /// Updates", and neither is a repeat.
    /// </remarks>
    private static void CollapseEyebrowThatRepeatsTheTitle(
        Border[] allSections, Border[] visibleSections, string title)
    {
        foreach (var candidate in allSections)
        {
            var eyebrow = EyebrowOf(candidate);
            var row = EyebrowRowOf(candidate);
            if (eyebrow is null || row is null)
            {
                continue;
            }

            var redundant = visibleSections.Length == 1
                && ReferenceEquals(candidate, visibleSections[0])
                && string.Equals(eyebrow.Text, title, StringComparison.OrdinalIgnoreCase);
            row.Visibility = redundant ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    /// <summary>
    /// The eyebrow of a section card: by construction the first TextBlock inside it.
    /// </summary>
    /// <remarks>
    /// Read from the STRUCTURE rather than from a name on each of the fifteen eyebrows, so a
    /// section added later behaves the same without anyone wiring it up. Returns null rather than
    /// throwing if a card is ever built differently - a missing eyebrow is not worth a crash.
    /// </remarks>
    private static TextBlock? EyebrowOf(Border section) =>
        EyebrowRowOf(section)?.Children.OfType<TextBlock>().FirstOrDefault();

    /// <summary>
    /// The whole eyebrow row of a section card: its accent glyph and its label together.
    /// </summary>
    /// <remarks>
    /// COLLAPSING THE LABEL ALONE WOULD LEAVE THE GLYPH BEHIND. An eyebrow that repeats the page
    /// title is hidden, and once the eyebrow became two things rather than one, hiding the text
    /// would have left a small accent mark floating above the card with nothing beside it.
    /// </remarks>
    private static StackPanel? EyebrowRowOf(Border section) =>
        section.Child is StackPanel panel
            ? panel.Children.OfType<StackPanel>().FirstOrDefault(row =>
                row.Orientation == Orientation.Horizontal &&
                row.Children.OfType<TextBlock>().Any())
            : null;

    /// <summary>The vertical card-based choice lists.</summary>
    private ItemsControl[] ChoiceLists() =>
    [
        PolishProviderComboBox,
    ];

    /// <summary>
    /// Moves the choice with the arrow keys, the way a Windows radio group does.
    /// </summary>
    /// <remarks>
    /// Written by hand because the framework does not supply it here. Replacing RadioButtons with
    /// an ItemsControl fixed card widths and took the group's keyboard behaviour with it, and two
    /// attempts to get it back from a property failed: TabFocusNavigation="Once" gave the single
    /// tab stop and nothing to move within the group, then XYFocusKeyboardNavigation="Enabled"
    /// changed nothing at all - it governs directional/gamepad navigation, not arrow keys inside a
    /// radio group, which RadioButtons supplies through its own key handling.
    ///
    /// Both were verified INERT on the running app rather than assumed: with focus resting on a
    /// non-selected card, Down and Up moved nothing, while the same synthetic arrow injection
    /// moved the navigation list in the same binary. So focus can sit on these cards; the keys
    /// were simply never routed between them.
    ///
    /// Arrowing CHANGES the selection, which is what a Windows radio group does and what
    /// RadioButtons did here before. Left and Right are included because a user reaching for
    /// either is reaching for the same thing.
    /// </remarks>

    private void ChoiceListKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is not ItemsControl list
            || list.ItemsSource is not SelectableChoiceOption[] choices
            || choices.Length == 0)
        {
            return;
        }

        var delta = e.Key switch
        {
            VirtualKey.Down or VirtualKey.Right => 1,
            VirtualKey.Up or VirtualKey.Left => -1,
            _ => 0,
        };
        if (delta == 0)
        {
            return;
        }

        // Handled either way once an arrow reaches a choice list: at the ends the key does
        // nothing here, and letting it bubble would move focus out of the group, which is the
        // one thing a radio group's arrow keys must never do.
        e.Handled = true;

        var next = Math.Clamp(SelectedIndexOf(choices) + delta, 0, choices.Length - 1);
        if (choices[next].IsSelected)
        {
            return;
        }

        SelectChoice(choices, next);
        FindDescendant<RadioButton>(list.ContainerFromIndex(next) as DependencyObject)
            ?.Focus(FocusState.Keyboard);
    }

    /// <summary>First descendant of the requested type, or null.</summary>
    private static T? FindDescendant<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root is null)
        {
            return null;
        }

        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                return match;
            }

            if (FindDescendant<T>(child) is { } deeper)
            {
                return deeper;
            }
        }

        return null;
    }

    internal void ListSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_shuttingDownProductWindows || _session.Closing)
        {
            return;
        }

        UpdateSelectionDependentButtons();
    }

    internal static void UpdateListAndEmptyStateVisibility(
        ListView list,
        FrameworkElement emptyState,
        int itemCount)
    {
        list.Visibility = itemCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        emptyState.Visibility = itemCount == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Sets a live region's text and visibility, and announces once if anything changed.</summary>
    /// <remarks>
    /// ONE CALL, BECAUSE TWO CALLS ANNOUNCE TWICE. Separate text and visibility helpers each raised,
    /// so showing a region and then filling it announced the OLD or empty text first and the new text
    /// second - the alias suggestion status and the speed check both did exactly that. Reassigning
    /// the same visibility announced again for no change at all.
    ///
    /// RAISED ONLY WHEN THE FINAL STATE IS VISIBLE AND SOMETHING ACTUALLY MOVED. Announcing text
    /// nobody can see is noise, and announcing an unchanged region is noise that repeats.
    ///
    /// IT HAS TO BE A CONTROL WITH A PEER. WinUI creates no automation peer for a Border or a Panel,
    /// so a live region declared on one has nothing to raise through and the raise silently does
    /// nothing. TextBlock has one.
    /// </remarks>
    internal static void SetLiveRegion(TextBlock region, string text, Visibility visibility)
    {
        var textChanged = !string.Equals(region.Text, text, StringComparison.Ordinal);
        var becameVisible = region.Visibility != visibility && visibility == Visibility.Visible;

        region.Text = text;
        region.Visibility = visibility;

        if (visibility == Visibility.Visible && (textChanged || becameVisible) && IsOnAVisiblePage(region))
        {
            var peer = FrameworkElementAutomationPeer.FromElement(region)
                ?? FrameworkElementAutomationPeer.CreatePeerForElement(region);
            peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
    }

    /// <summary>Shows or hides one of the history cards.</summary>
    /// <remarks>
    /// A HELPER SO THE LIVE REGIONS ARE NOT WRITTEN DIRECTLY. HistoryList is a live region and its
    /// visibility changes on every refresh; assigning it in place forced the gate to grant that
    /// region a blanket exemption, which then excused any other direct write to it anywhere in the
    /// file. Going through here means the gate needs no exemption at all.
    /// </remarks>
    private static void ShowCard(FrameworkElement card, bool show) =>
        card.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Announces a region that carries its own words, rather than being assigned them.</summary>
    /// <remarks>
    /// FOR THE CARDS THAT ALREADY SAY IT. A history card's title is fixed in markup - "No dictations
    /// yet" never changes - so there is nothing to assign and nothing for the atomic setter to
    /// compare. What changes is which card is showing, and that is the news.
    /// </remarks>
    /// <returns>True when the announcement was actually raised.</returns>
    private static bool AnnounceLiveRegion(FrameworkElement region)
    {
        if (!IsOnAVisiblePage(region))
        {
            return false;
        }

        var peer = FrameworkElementAutomationPeer.FromElement(region)
            ?? FrameworkElementAutomationPeer.CreatePeerForElement(region);
        if (peer is null)
        {
            return false;
        }

        peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        return true;
    }

    /// <summary>Whether every ancestor of a region is showing, not just the region itself.</summary>
    /// <remarks>
    /// A VISIBLE CONTROL ON A COLLAPSED PAGE IS NOT VISIBLE. Every settings page in this window is
    /// built once and collapsed until it is chosen, so history finishing its load while the user is
    /// on Home announced "History loaded" from a page nobody was looking at. The control's own
    /// Visibility says nothing about that.
    ///
    /// PARENTS, NOT IsOffscreen. A status scrolled out of its own viewport is still on the page the
    /// user is reading and should still announce; a status on a collapsed page should not. Those are
    /// different questions and only the first one is about ancestry.
    /// </remarks>
    private static bool IsOnAVisiblePage(DependencyObject region)
    {
        for (var node = region; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is UIElement { Visibility: Visibility.Collapsed })
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Sets a live region's text, leaving its visibility alone.</summary>
    private static void SetLiveText(TextBlock region, string text) =>
        SetLiveRegion(region, text, region.Visibility);

    /// <summary>Shows or hides a live region without changing its words.</summary>
    /// <remarks>
    /// A REGION THAT DISAPPEARS IS NOT ANNOUNCED, which is why this defers to the same setter: the
    /// raise happens only when the final state is visible. Hiding something is not news.
    /// </remarks>
    private static void SetLiveVisibility(TextBlock region, Visibility visibility) =>
        SetLiveRegion(region, region.Text, visibility);

    /// <summary>What every surface says about settings that freeze when a recording starts.</summary>
    /// <remarks>
    /// ONE STRING, LIKE macOS'S OWN `SettingsCopy`, because it appeared in two places and the two
    /// were already different - a banner and an inline helper line saying the same thing in
    /// different words is how a user decides one of them means something else.
    /// </remarks>
    private const string FrozenPerRecordingCopy =
        "Changes made during a recording apply to the next recording.";

    private void ShowMessage(string title, string message, InfoBarSeverity severity) =>
        ShowMessage(title, message, severity, offer: null);

    /// <summary>Shows one message, optionally carrying the one thing the user can do about it.</summary>
    /// <remarks>
    /// THE BUTTON IS CLEARED ON EVERY MESSAGE, INCLUDING THE ONES THAT DO NOT WANT ONE. An action
    /// left on the bar belongs to a message that has gone, and this app has already been bitten by
    /// exactly that shape - a "Snippet removed" confirmation that stayed visible across four other
    /// pages, reading as a message about wherever the user now was. A stale BUTTON is worse than a
    /// stale sentence, because pressing it does something.
    /// </remarks>
    private void ShowMessage(
        string title, string message, InfoBarSeverity severity, ImportConflictOffer? offer)
    {
        var changed = OperationInfoBar.Title != title || OperationInfoBar.Message != message;
        OperationInfoBar.Title = title;
        OperationInfoBar.Message = message;
        OperationInfoBar.Severity = severity;
        OperationInfoBar.ActionButton = offer is null ? null : BuildOfferButton(offer);
        var wasAlreadyOpen = OperationInfoBar.IsOpen;
        OperationInfoBar.IsOpen = true;
        if (!wasAlreadyOpen)
        {
            PlayNotificationEntrance();
        }
        else if (changed)
        {
            // The bar reads itself out only as it opens, so a second message on an open bar is said here (#660).
            Speak(OperationInfoBar, $"{title}. {message}");
        }
    }

    /// <summary>
    /// Animates notification arrival across the banner and visible Row-1 page using GPU render
    /// transforms and opacity so Row-0 expansion glides smoothly without one-frame page jumps or
    /// per-frame dependent layout passes.
    /// </summary>
    private const double NotificationEntranceOffsetPixels = -10;
    private const int NotificationEntranceMilliseconds = 180;
    private bool _pendingNotificationEntrance;
    private Storyboard? _notificationEntranceStoryboard;
    private FrameworkElement? _notificationAnimatedPage;
    private TranslateTransform? _notificationAnimatedPageTransform;

    private void InitializeNotificationEntrance()
    {
        if (OperationInfoBar is not null)
        {
            OperationInfoBar.SizeChanged += OperationInfoBar_SizeChanged;
            OperationInfoBar.CloseButtonClick += (_, _) => CancelNotificationEntrance();
        }
    }

    private void PlayNotificationEntrance()
    {
        CancelNotificationEntrance();

        if (!_animationsEnabled || !AppWindow.IsVisible || OperationInfoBar is null)
        {
            _pendingNotificationEntrance = false;
            if (OperationInfoBar is not null)
            {
                OperationInfoBar.Opacity = 1;
                OperationInfoBar.RenderTransform = null;
            }

            return;
        }

        if (OperationInfoBar.ActualHeight > 0)
        {
            BeginNotificationEntranceStoryboard(OperationInfoBar.ActualHeight + OperationInfoBar.Margin.Bottom);
            return;
        }

        _pendingNotificationEntrance = true;
        OperationInfoBar.Opacity = 0;
    }

    private void OperationInfoBar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_pendingNotificationEntrance || e.NewSize.Height <= 0 || _shuttingDownProductWindows)
        {
            return;
        }

        _pendingNotificationEntrance = false;
        if (!_animationsEnabled || OperationInfoBar is null || !OperationInfoBar.IsOpen)
        {
            if (OperationInfoBar is not null)
            {
                OperationInfoBar.Opacity = 1;
            }

            return;
        }

        BeginNotificationEntranceStoryboard(e.NewSize.Height + OperationInfoBar.Margin.Bottom);
    }

    private void BeginNotificationEntranceStoryboard(double rowDisplacement)
    {
        if (OperationInfoBar is null)
        {
            return;
        }

        var duration = new Duration(TimeSpan.FromMilliseconds(NotificationEntranceMilliseconds));
        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };

        var barOffset = new TranslateTransform { Y = NotificationEntranceOffsetPixels };
        OperationInfoBar.RenderTransform = barOffset;
        OperationInfoBar.Opacity = 0;

        var slideBar = new DoubleAnimation
        {
            To = 0,
            Duration = duration,
            EasingFunction = easing,
        };
        Storyboard.SetTarget(slideBar, barOffset);
        Storyboard.SetTargetProperty(slideBar, "Y");

        var fadeBar = new DoubleAnimation { To = 1, Duration = duration };
        Storyboard.SetTarget(fadeBar, OperationInfoBar);
        Storyboard.SetTargetProperty(fadeBar, "Opacity");

        var storyboard = new Storyboard();
        storyboard.Children.Add(slideBar);
        storyboard.Children.Add(fadeBar);

        var activePage = FindVisibleContentRowPage();
        if (activePage is not null && rowDisplacement > 0)
        {
            var pageOffset = new TranslateTransform { Y = -rowDisplacement };
            activePage.RenderTransform = pageOffset;
            _notificationAnimatedPage = activePage;
            _notificationAnimatedPageTransform = pageOffset;

            var slidePage = new DoubleAnimation
            {
                To = 0,
                Duration = duration,
                EasingFunction = easing,
            };
            Storyboard.SetTarget(slidePage, pageOffset);
            Storyboard.SetTargetProperty(slidePage, "Y");
            storyboard.Children.Add(slidePage);
        }

        storyboard.Completed += (_, _) =>
        {
            if (ReferenceEquals(_notificationEntranceStoryboard, storyboard))
            {
                _notificationEntranceStoryboard = null;
            }

            ResetNotificationEntranceVisuals();
        };

        _notificationEntranceStoryboard = storyboard;
        storyboard.Begin();
    }

    private void CancelNotificationEntrance()
    {
        _pendingNotificationEntrance = false;
        if (_notificationEntranceStoryboard is { } activeStoryboard)
        {
            _notificationEntranceStoryboard = null;
            activeStoryboard.Stop();
        }

        ResetNotificationEntranceVisuals();
    }

    private void ResetNotificationEntranceVisuals()
    {
        if (OperationInfoBar is not null)
        {
            OperationInfoBar.Opacity = 1;
            OperationInfoBar.RenderTransform = null;
        }

        var page = _notificationAnimatedPage;
        var expectedTransform = _notificationAnimatedPageTransform;
        _notificationAnimatedPage = null;
        _notificationAnimatedPageTransform = null;
        if (page is not null && ReferenceEquals(page.RenderTransform, expectedTransform))
        {
            page.RenderTransform = null;
        }
    }

    private FrameworkElement? FindVisibleContentRowPage()
    {
        if (MainContentGrid is null)
        {
            return null;
        }

        foreach (var child in MainContentGrid.Children)
        {
            if (child is FrameworkElement element
                && !ReferenceEquals(element, OperationInfoBar)
                && Grid.GetRow(element) == 1
                && element.Visibility == Visibility.Visible)
            {
                return element;
            }
        }

        return null;
    }

    /// <summary>
    /// Colours the Minimize, Maximize and Close glyphs for the theme actually on screen.
    /// </summary>
    /// <remarks>
    /// WINDOWS DRAWS THESE, NOT XAML, so setting RequestedTheme on the content does not reach them.
    /// They follow the MACHINE's theme unless told otherwise, which is invisible while the two
    /// agree and produces white glyphs on a near-white titlebar the moment a user picks Light on a
    /// machine set to Dark: 1.11:1, against the 3:1 a control glyph needs. The window offers no
    /// visible way to close it.
    ///
    /// The colour comes from the same token the window's text uses, read off a zero-size swatch
    /// bound to it, so there is exactly one definition of "the primary text colour in this theme".
    ///
    /// Backgrounds stay transparent so the buttons sit on the titlebar rather than on plates of
    /// their own; only hover and pressed take a wash, which is the Windows behaviour. Inactive
    /// glyphs are dimmed rather than recoloured, because a dimmed caption button is how Windows
    /// says the window is not focused, and that signal is worth keeping.
    /// </remarks>
    private void ApplyCaptionButtonColors()
    {
        if (ThemeColorProbe.Background is not SolidColorBrush probe)
        {
            return;
        }

        var glyph = probe.Color;
        var wash = WindowRoot.ActualTheme == ElementTheme.Dark ? (byte)0x20 : (byte)0x14;
        var titleBar = AppWindow.TitleBar;
        titleBar.ButtonForegroundColor = glyph;
        titleBar.ButtonHoverForegroundColor = glyph;
        titleBar.ButtonPressedForegroundColor = glyph;
        titleBar.ButtonInactiveForegroundColor = Windows.UI.Color.FromArgb(0x9B, glyph.R, glyph.G, glyph.B);
        titleBar.ButtonBackgroundColor = Windows.UI.Color.FromArgb(0, 0, 0, 0);
        titleBar.ButtonInactiveBackgroundColor = Windows.UI.Color.FromArgb(0, 0, 0, 0);
        titleBar.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(wash, glyph.R, glyph.G, glyph.B);
        titleBar.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(
            (byte)(wash + 0x10),
            glyph.R,
            glyph.G,
            glyph.B);
    }

    /// <summary>
    /// Keeps the title bar's right padding as wide as Windows' Minimize, Maximize and Close buttons.
    /// </summary>
    /// <remarks>
    /// WinUI's TitleBar gives that column AppWindow.TitleBar.RightInset, which is in screen pixels, as if it were in
    /// layout units, and reads it only when it builds itself (microsoft-ui-xaml #10344). So above 100% scaling the
    /// gap is too wide, and a window that is minimised while it starts keeps the small value Windows reports then,
    /// which puts Dictate over Minimize. This writes the number the control should have, once it has loaded and on
    /// every change of its XamlRoot, which restoring the window raises. A WinUI that repairs this writes the same
    /// number (microsoft-ui-xaml pull request 13419), so writing it here as well changes nothing.
    /// </remarks>
    private void KeepTitleBarClearOfCaptionButtons() =>
        AppTitleBar.Loaded += (_, _) =>
        {
            FitTitleBarToCaptionButtons();
            AppTitleBar.XamlRoot.Changed += (_, _) => FitTitleBarToCaptionButtons();
        };

    private void FitTitleBarToCaptionButtons()
    {
        // A minimised window reports another, smaller inset.
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized })
        {
            return;
        }

        var inset = AppWindow.TitleBar.RightInset;
        var scale = AppTitleBar.XamlRoot?.RasterizationScale ?? 0;
        if (inset <= 0 || scale <= 0 || VisualTreeHelper.GetChildrenCount(AppTitleBar) == 0 ||
            VisualTreeHelper.GetChild(AppTitleBar, 0) is not FrameworkElement template ||
            template.FindName("RightPaddingColumn") is not ColumnDefinition column)
        {
            return;
        }

        column.Width = new GridLength(inset / scale);

        // The clickable holes under the buttons are in screen pixels: a new scale moves them even when the
        // width stays the same number, and WinUI measures them again only when the title bar changes size.
        AppTitleBar.RecomputeDragRegions();
    }

    /// <summary>
    /// Puts the Windows 11 material behind the two cards, in place of a flat painted canvas.
    /// </summary>
    /// <remarks>
    /// Mica is the single loudest "this is a Windows 11 app" signal there is - Settings, Photos and
    /// Terminal all sit on it - and its absence is most of why this window read as a form.
    ///
    /// THE ORDER IS THE WHOLE THING. The canvas brush paints OVER the material, so it has to be
    /// cleared; but clearing it on a machine where Mica is unavailable leaves a window with no
    /// background at all. So the brush is cleared only AFTER the backdrop is actually assigned, and
    /// the unsupported path changes nothing and needs no fallback of its own.
    ///
    /// Mica follows the window content's theme, and ApplyTheme sets RequestedTheme on exactly that
    /// element, so the light and dark materials follow the user's choice without a second switch.
    /// </remarks>
    private void TryUseMicaBackdrop()
    {
        if (!MicaController.IsSupported())
        {
            SystemBackdrop = null;
            return;
        }

        if (SystemBackdrop is not MicaBackdrop)
        {
            SystemBackdrop = new MicaBackdrop { Kind = MicaKind.Base };
        }
    }

    private const uint SunlitWmSysColorChange = 0x0015;
    private const uint SunlitWmSettingChange = 0x001A;
    private const uint SunlitWmNcDestroy = 0x0082;
    private const uint SunlitWmThemeChanged = 0x031A;
    private const nuint SunlitSubclassId = 0x45573336;
    private const string WindowsPersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    private delegate nint SunlitSubclassProc(
        nint hWnd, uint uMsg, nint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData);

    private UISettings? _backdropUiSettings;
    private nint _sunlitSubclassedHwnd;
    private SunlitSubclassProc? _sunlitSubclassProc;

    private void InitializeSunlitThemeObserver()
    {
        if (_sunlitSubclassedHwnd != 0)
        {
            return;
        }

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (hwnd == 0)
        {
            return;
        }

        _sunlitSubclassProc = OnSunlitWindowMessage;
        if (SetWindowSubclass(hwnd, _sunlitSubclassProc, SunlitSubclassId, 0))
        {
            _sunlitSubclassedHwnd = hwnd;
        }
        else
        {
            _sunlitSubclassProc = null;
        }
    }

    private void DisposeSunlitThemeObserver()
    {
        if (_sunlitSubclassedHwnd == 0 || _sunlitSubclassProc is null)
        {
            _sunlitSubclassedHwnd = 0;
            _sunlitSubclassProc = null;
            return;
        }

        _ = RemoveWindowSubclass(_sunlitSubclassedHwnd, _sunlitSubclassProc, SunlitSubclassId);
        _sunlitSubclassedHwnd = 0;
        _sunlitSubclassProc = null;
    }

    private nint OnSunlitWindowMessage(
        nint hWnd, uint uMsg, nint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData)
    {
        if (uMsg is SunlitWmSettingChange or SunlitWmThemeChanged or SunlitWmSysColorChange)
        {
            EnqueueApplySunlitBackdrop();
        }
        else if (uMsg == SunlitWmNcDestroy && _sunlitSubclassProc is not null)
        {
            _ = RemoveWindowSubclass(hWnd, _sunlitSubclassProc, uIdSubclass);
            _sunlitSubclassedHwnd = 0;
            _sunlitSubclassProc = null;
        }

        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    private void EnqueueApplySunlitBackdrop()
    {
        if (_shuttingDownProductWindows)
        {
            return;
        }

        DispatcherQueue?.TryEnqueue(() =>
        {
            if (!_shuttingDownProductWindows)
            {
                ApplySunlitBackdrop();
            }
        });
    }

    private bool TryReadAdvancedEffectsEnabled()
    {
        try
        {
            return (_backdropUiSettings ??= new UISettings()).AdvancedEffectsEnabled;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or PlatformNotSupportedException)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(WindowsPersonalizeKey);
                if (key?.GetValue("EnableTransparency") is int enabled)
                {
                    return enabled != 0;
                }
            }
            catch (Exception regEx) when (regEx is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
            }

            return true;
        }
    }

    /// <summary>
    /// Applies the Sunlit Light Theme gradient wash behind pages strictly in Light mode when transparency
    /// and standard contrast are active, falling back cleanly to solid Light or untouched Dark/HighContrast.
    /// </summary>
    private void ApplySunlitBackdrop()
    {
        if (WindowRoot is null)
        {
            return;
        }

        var isLightTheme = WindowRoot.ActualTheme == ElementTheme.Light;
        var advancedEffectsEnabled = TryReadAdvancedEffectsEnabled();
        var highContrastEnabled = ThemeResourceLookup.IsHighContrastActive()
            || SunlitThemePresentation.ParseFlagEnvironmentVariable(
                Environment.GetEnvironmentVariable(SunlitThemePresentation.HighContrastEnvVar));
        var forceReduceTransparency = SunlitThemePresentation.ParseFlagEnvironmentVariable(
            Environment.GetEnvironmentVariable(SunlitThemePresentation.ReduceTransparencyEnvVar));

        var plan = SunlitThemePresentation.Resolve(
            isLightTheme: isLightTheme,
            advancedEffectsEnabled: advancedEffectsEnabled,
            highContrastEnabled: highContrastEnabled,
            forceReduceTransparency: forceReduceTransparency);

        var isSunlit = plan.IsSunlitActive;
        WindowRoot.Background = isSunlit
            ? ResolveWindowThemeBrush("BrandSunlitPageBaseBrush")
            : ResolveWindowThemeBrush("BrandWindowBgBrush");
        if (SunlitBackdropLayer is not null)
        {
            SunlitBackdropLayer.Visibility = isSunlit ? Visibility.Visible : Visibility.Collapsed;
        }

        if (SidebarFloatingCard is not null)
        {
            SidebarFloatingCard.Background = ResolveWindowThemeBrush("BrandSidebarBgBrush");
            SidebarFloatingCard.Opacity = isSunlit ? 0.56 : 1.0;
        }

        if (ProductNavigation is not null &&
            ProductNavigation.Resources.TryGetValue("NavigationViewContentBackground", out var navContentBg) &&
            navContentBg is SolidColorBrush contentBrush)
        {
            contentBrush.Opacity = isSunlit ? 0.42 : 1.0;
        }

        if (HistoryPage is not null)
        {
            HistoryPage.Background = isSunlit ? null : ResolveWindowThemeBrush("BrandPageBgBrush");
        }

        if (IsOnboardingLoaded && OnboardingSunlitQuietLayer is not null)
        {
            OnboardingSunlitQuietLayer.Visibility = isSunlit ? Visibility.Visible : Visibility.Collapsed;
        }

        if (IsOnboardingLoaded && OnboardingFooter is not null)
        {
            OnboardingFooter.Background = isSunlit ? null : ResolveWindowThemeBrush("BrandOnboardingCanvasBgBrush");
        }
    }

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(
        nint hWnd, SunlitSubclassProc pfnSubclass, nuint uIdSubclass, nuint dwRefData);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(
        nint hWnd, SunlitSubclassProc pfnSubclass, nuint uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(
        nint hWnd, uint uMsg, nint wParam, nint lParam);

    private static string? NullIfBlank(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}
