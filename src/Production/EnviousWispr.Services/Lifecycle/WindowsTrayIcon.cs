using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Settings;
using Microsoft.Win32;

namespace EnviousWispr.Services.Lifecycle;

public sealed class WindowsTrayIcon : IDisposable
{
    private const int SweepFrameCount = 12;
    private const double SweepStepDegrees = 360.0 / SweepFrameCount;
    private const int SweepIntervalMs = 200; // 5 FPS processing sweep backed by cached Icon frames.

    private readonly NotifyIcon _notifyIcon;
    private readonly Icon _icon;
    private readonly SynchronizationContext _ui;
    private readonly System.Threading.Timer _sweepTimer;
    private readonly Font _menuFont;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _statusHeaderItem;
    private readonly ToolStripMenuItem _versionItem;
    private readonly ToolStripMenuItem _recordItem;
    private readonly ToolStripMenuItem _recordMeetingItem;
    private readonly ToolStripMenuItem _pasteLast;
    private readonly ToolStripMenuItem _lastPreview;
    private readonly ToolStripMenuItem _microphoneMenu;
    private readonly ToolStripMenuItem _appearanceMenu;
    private readonly ToolStripMenuItem _appearanceSystemItem;
    private readonly ToolStripMenuItem _appearanceLightItem;
    private readonly ToolStripMenuItem _appearanceDarkItem;
    private readonly ToolStripMenuItem _updateAvailableItem;
    private readonly ToolStripSeparator _updateAvailableSeparator;
    private readonly Dictionary<ToolStripMenuItem, TrayMenuGlyphKind> _itemGlyphs = [];
    private readonly Dictionary<(TrayIconState State, int SweepStep, bool ShowBadge), Icon> _iconCache = [];
    private readonly List<ToolStripItem> _overlayCardItems = [];
    private OverlayCardMenu? _overlayCardMenu;
    private bool _updateAvailable;
    private string? _availableUpdateVersion;
    private bool _showUpdateAlert = true;
    private bool _hasLastDictation;
    private TrayIconState _state = TrayIconState.Idle;
    private bool _meetingRecording;
    private string _status = string.Empty;
    private TrayIconPalette _palette = TrayIconPalette.Brand;
    private AppTheme _appTheme = AppTheme.System;
    private TrayMenuColors _menuColors = TrayMenuColors.Dark;
    private int _iconSize = 16;
    private bool _animationsAllowed;
    private double _sweepAngle;
    // Which balloon a click is about: Windows does not say, and only one of ours is up at a time.
    private bool _updateNoticeUp;
    private bool _disposed;

    public WindowsTrayIcon(string? iconPath = null)
    {
        // THE UI CONTEXT IS REQUIRED, NOT OPTIONAL, and the alternative was worse than a throw. A
        // null context meant timer ticks and system-preference callbacks running render work on
        // whatever thread Windows chose, concurrently with each other and with disposal. NotifyIcon
        // is a Windows Forms component and expects one thread. A tray icon built off the UI thread
        // is a defect in the caller, and this is the only moment it is cheap to notice.
        _ui = SynchronizationContext.Current
            ?? throw new InvalidOperationException(
                "The tray icon must be created on the UI thread: it marshals timer ticks and "
                    + "system-preference callbacks back through that thread's context.");

        // 10.5pt renders at 14px at 96 DPI, matching the design-system 14px typography floor.
        _menuFont = new Font("Segoe UI", 10.5f, FontStyle.Regular, GraphicsUnit.Point);
        _menu = new ContextMenuStrip
        {
            ShowImageMargin = true,
            ShowCheckMargin = false,
            ImageScalingSize = new Size(16, 16),
            Font = _menuFont,
            Padding = new Padding(2, 6, 2, 6),
        };

        // 1. Optional update prompt + disabled status header (engine, polish, version).
        _updateAvailableItem = CreateActionItem(
            TrayMenuFormatting.EscapeMnemonic(TrayMenuFormatting.FormatUpdateAvailableItemText(null)),
            () => CheckForUpdatesRequested?.Invoke(),
            TrayMenuGlyphKind.UpdateAvailable);
        _updateAvailableItem.Visible = false;
        _updateAvailableSeparator = new ToolStripSeparator { Visible = false };
        _menu.Items.Add(_updateAvailableItem);
        _menu.Items.Add(_updateAvailableSeparator);

        _statusHeaderItem = CreateInfoItem(
            TrayMenuFormatting.FormatStatusHeader(FinalAsrEngine.Parakeet, PolishProvider.None));
        _versionItem = CreateInfoItem(TrayMenuFormatting.FormatVersionLine(version: null));
        _menu.Items.Add(_statusHeaderItem);
        _menu.Items.Add(_versionItem);
        _menu.Items.Add(new ToolStripSeparator());

        // 2. Open EnviousWispr alone at top of interactive actions, matching Mac hierarchy.
        _menu.Items.Add(CreateActionItem(
            Loc.T("Open EnviousWispr"),
            () => ShowWindowRequested?.Invoke(),
            TrayMenuGlyphKind.OpenWindow));
        _menu.Items.Add(new ToolStripSeparator());

        // 3. Dictation & Input actions.
        _recordItem = CreateActionItem(
            TrayMenuFormatting.FormatRecordingItemText(_state),
            () => ToggleRecordingRequested?.Invoke(),
            TrayMenuGlyphKind.Microphone);
        var transcribeFile = CreateActionItem(
            Loc.T("Transcribe a File..."),
            () => TranscribeFileRequested?.Invoke(),
            TrayMenuGlyphKind.TranscribeFile);
        _recordMeetingItem = CreateActionItem(
            Loc.T("Record a meeting"),
            () => ToggleMeetingRecordingRequested?.Invoke(),
            TrayMenuGlyphKind.Meeting);

        _menu.Items.Add(_recordItem);
        _menu.Items.Add(transcribeFile);
        _menu.Items.Add(_recordMeetingItem);
        _menu.Items.Add(new ToolStripSeparator());

        // 4. Quick helpers + conditional last dictation reuse (hidden until non-empty).
        var addToDictionary = CreateActionItem(
            Loc.T("Add to Dictionary..."),
            () => AddToDictionaryRequested?.Invoke(),
            TrayMenuGlyphKind.AddToDictionary);
        _pasteLast = CreateActionItem(
            Loc.T("Paste Last Dictation"),
            () => PasteLastRequested?.Invoke(),
            TrayMenuGlyphKind.PasteLast,
            enabled: false);
        _lastPreview = CreateInfoItem(string.Empty);
        _lastPreview.Visible = false;

        _menu.Items.Add(addToDictionary);
        _menu.Items.Add(_pasteLast);
        _menu.Items.Add(_lastPreview);
        _menu.Items.Add(new ToolStripSeparator());

        // 5. Input device & appearance submenus.
        _microphoneMenu = CreateSubmenuHost(Loc.T("Microphone"), TrayMenuGlyphKind.Microphone);
        _appearanceMenu = CreateSubmenuHost(Loc.T("Appearance"), TrayMenuGlyphKind.Appearance);
        _appearanceSystemItem = CreateCheckableItem(Loc.T("System"), () => AppearanceSelected?.Invoke(AppTheme.System));
        _appearanceLightItem = CreateCheckableItem(Loc.T("Light"), () => AppearanceSelected?.Invoke(AppTheme.Light));
        _appearanceDarkItem = CreateCheckableItem(Loc.T("Dark"), () => AppearanceSelected?.Invoke(AppTheme.Dark));
        _appearanceMenu.DropDownItems.Add(_appearanceSystemItem);
        _appearanceMenu.DropDownItems.Add(_appearanceLightItem);
        _appearanceMenu.DropDownItems.Add(_appearanceDarkItem);
        UpdateAppearanceChecks();

        SetMicrophones([], selectedDeviceId: null);

        _menu.Items.Add(_microphoneMenu);
        _menu.Items.Add(_appearanceMenu);
        _menu.Items.Add(new ToolStripSeparator());

        // 6. Updates, Help Center & Quit.
        _menu.Items.Add(CreateActionItem(
            Loc.T("Check for Updates..."),
            () => CheckForUpdatesRequested?.Invoke(),
            TrayMenuGlyphKind.Updates));
        _menu.Items.Add(CreateActionItem(
            Loc.T("Help Center"),
            () => HelpCenterRequested?.Invoke(),
            TrayMenuGlyphKind.Help));
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(CreateActionItem(
            Loc.T("Quit EnviousWispr"),
            () => ExitRequested?.Invoke(),
            TrayMenuGlyphKind.Quit));

        AttachPopupLifecycle(_menu);
        AttachPopupLifecycle(_microphoneMenu.DropDown);
        AttachPopupLifecycle(_appearanceMenu.DropDown);

        // Refresh asynchronous state when opening without blocking the menu thread.
        _menu.Opening += (_, _) => HandleMenuOpening();

        _icon = LoadIcon(iconPath);
        _notifyIcon = new NotifyIcon
        {
            ContextMenuStrip = _menu,
            Icon = _icon,
            Text = Loc.T("EnviousWispr: starting"),
            Visible = true,
        };
        _notifyIcon.DoubleClick += (_, _) => ShowWindowRequested?.Invoke();
        _notifyIcon.BalloonTipClicked += (_, _) => HandleNoticeClick();

        // 5 FPS cached sweep ring saves GDI+ bitmap allocations during transcription.
        _sweepTimer = new System.Threading.Timer(_ => OnUiThread(AdvanceSweep), null,
            Timeout.Infinite, Timeout.Infinite);

        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        RefreshSystemPreferences();
    }

    public event Action? ShowWindowRequested;

    /// <summary>The user clicked the notice about a new version, and no other notice.</summary>
    public event Action? UpdateNoticeClicked;

    public event Action? ExitRequested;

    public event Action? PasteLastRequested;

    /// <summary>Open the Transcribe a File page from the tray menu.</summary>
    public event Action? TranscribeFileRequested;

    /// <summary>The menu is opening; the app refreshes the last dictation preview asynchronously.</summary>
    public event Action? LastDictationPreviewRequested;

    /// <summary>The user clicked Start Recording or Stop Recording in the tray menu.</summary>
    public event Action? ToggleRecordingRequested;

    /// <summary>The user clicked Record a meeting or Stop meeting in the tray menu.</summary>
    public event Action? ToggleMeetingRecordingRequested;

    /// <summary>The user clicked Add to Dictionary... in the tray menu.</summary>
    public event Action? AddToDictionaryRequested;

    /// <summary>The tray menu is opening and wants an updated capture device snapshot.</summary>
    public event Action? MicrophoneMenuOpeningRequested;

    /// <summary>The user selected a microphone (or <see langword="null"/> for System Default) from the Microphone submenu.</summary>
    public event Action<string?>? MicrophoneSelected;

    /// <summary>The user selected an <see cref="AppTheme"/> from the Appearance submenu.</summary>
    public event Action<AppTheme>? AppearanceSelected;

    /// <summary>The user clicked Check for Updates... in the tray menu.</summary>
    public event Action? CheckForUpdatesRequested;

    /// <summary>The user clicked Help Center in the tray menu.</summary>
    public event Action? HelpCenterRequested;

    /// <summary>The user selected an active persistent overlay card action from the top of the tray menu.</summary>
    public event Action<PillActionKind>? OverlayCardActionRequested;

    /// <summary>Surfaces active persistent overlay card choices at the top of the tray menu, or clears them when null.</summary>
    public void SetOverlayCardMenu(OverlayCardMenu? cardMenu)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _overlayCardMenu = cardMenu;
        RebuildOverlayCardMenuItems();
    }

    /// <summary>Updates Store update availability shown on the tray icon and menu.</summary>
    public void SetUpdateAvailability(bool updateAvailable, string? version = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var normalizedVersion = string.IsNullOrWhiteSpace(version) ? null : version.Trim();
        if (_updateAvailable == updateAvailable &&
            string.Equals(_availableUpdateVersion, normalizedVersion, StringComparison.Ordinal))
        {
            return;
        }

        _updateAvailable = updateAvailable;
        _availableUpdateVersion = normalizedVersion;
        _updateAvailableItem.Text = TrayMenuFormatting.EscapeMnemonic(
            TrayMenuFormatting.FormatUpdateAvailableItemText(normalizedVersion));
        _updateAvailableItem.Visible = updateAvailable;
        _updateAvailableSeparator.Visible = updateAvailable;
        PaintState();
    }

    /// <summary>Controls whether an available Store update draws the accent badge dot on the tray icon.</summary>
    public void SetShowUpdateAlert(bool showUpdateAlert)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_showUpdateAlert == showUpdateAlert)
        {
            return;
        }

        _showUpdateAlert = showUpdateAlert;
        PaintState();
    }

    /// <summary>Updates the active engine and AI polish summary shown at the top of the tray menu.</summary>
    public void SetEngineAndPolishSummary(FinalAsrEngine engine, PolishProvider polish) =>
        SetStatusHeader(TrayMenuFormatting.FormatStatusHeader(engine, polish));

    /// <summary>Updates the disabled status header text at the top of the tray menu.</summary>
    public void SetStatusHeader(string summary)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _statusHeaderItem.Text = TrayMenuFormatting.EscapeMnemonic(summary);
    }

    /// <summary>Updates the disabled version line under the status header.</summary>
    public void SetVersion(string? version)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _versionItem.Text = TrayMenuFormatting.EscapeMnemonic(TrayMenuFormatting.FormatVersionLine(version));
    }

    /// <summary>Updates the EnviousMeet record/stop tray menu item label.</summary>
    public void SetMeetingRecordingState(bool isRecording, TimeSpan elapsed)
    {
        if (_disposed)
        {
            return;
        }

        OnUiThread(() =>
        {
            if (_disposed)
            {
                return;
            }

            _recordMeetingItem.Text = isRecording
                ? Loc.Format("Stop meeting ({0})", $"{(int)elapsed.TotalMinutes:D2}:{elapsed.Seconds:D2}")
                : Loc.T("Record a meeting");
            if (_meetingRecording != isRecording)
            {
                _meetingRecording = isRecording;
                ShowHoverText();
                PaintState();
            }
        });
    }

    /// <summary>Shows the active recording shortcut beside Start/Stop Recording.</summary>
    public void SetRecordingShortcut(string? shortcut)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _recordItem.ShortcutKeyDisplayString = EnviousWispr.Core.Input.HotkeyGestureText.Readable(shortcut);
        _recordItem.ShowShortcutKeys = !string.IsNullOrEmpty(shortcut);
    }

    /// <summary>Shows the active Paste Last Dictation shortcut beside its item when configured.</summary>
    public void SetLastDictationShortcuts(string? pasteShortcut, string? copyShortcut = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _ = copyShortcut;
        _pasteLast.ShortcutKeyDisplayString = EnviousWispr.Core.Input.HotkeyGestureText.Readable(pasteShortcut);
        _pasteLast.ShowShortcutKeys = !string.IsNullOrEmpty(pasteShortcut);
    }

    /// <summary>Shows the latest dictation preview only when non-empty, hiding the row otherwise.</summary>
    public void SetLastDictationPreview(string? preview)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var available = !string.IsNullOrEmpty(preview);
        _hasLastDictation = available;
        _pasteLast.Enabled = available;
        _lastPreview.Visible = available;
        _lastPreview.Text = available
            ? $"  “{TrayMenuFormatting.EscapeMnemonic(preview!)}”"
            : string.Empty;
    }

    /// <summary>Updates the Appearance submenu checkmark and re-themes the tray popup menu.</summary>
    public void SetTheme(AppTheme theme)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _appTheme = theme;
        UpdateAppearanceChecks();
        ApplyMenuTheme();
    }

    /// <summary>Marshals an updated microphone list safely onto the tray's UI thread.</summary>
    public void SetMicrophonesAsyncSafe(IReadOnlyList<TrayMicrophoneItem> devices, string? selectedDeviceId)
    {
        if (_disposed)
        {
            return;
        }

        OnUiThread(() =>
        {
            if (!_disposed)
            {
                SetMicrophones(devices, selectedDeviceId);
            }
        });
    }

    /// <summary>Rebuilds the Microphone submenu with System Default followed by each capture device.</summary>
    public void SetMicrophones(IReadOnlyList<TrayMicrophoneItem> devices, string? selectedDeviceId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(devices);

        var previousItems = _microphoneMenu.DropDownItems.Cast<ToolStripItem>().ToArray();
        _microphoneMenu.DropDownItems.Clear();
        foreach (var existing in previousItems)
        {
            existing.Dispose();
        }

        var hasSpecificSelection = !string.IsNullOrWhiteSpace(selectedDeviceId) &&
            devices.Any(d => string.Equals(d.Id, selectedDeviceId, StringComparison.Ordinal));

        var defaultItem = CreateCheckableItem(
            Loc.T("System Default"),
            () => MicrophoneSelected?.Invoke(null));
        defaultItem.Checked = !hasSpecificSelection;
        _microphoneMenu.DropDownItems.Add(defaultItem);

        foreach (var device in devices)
        {
            if (string.IsNullOrWhiteSpace(device.Id))
            {
                continue;
            }

            var capturedId = device.Id;
            var item = CreateCheckableItem(
                TrayMenuFormatting.EscapeMnemonic(device.DisplayName),
                () => MicrophoneSelected?.Invoke(capturedId));
            item.Checked = string.Equals(capturedId, selectedDeviceId, StringComparison.Ordinal);
            _microphoneMenu.DropDownItems.Add(item);
        }
    }

    public void SetStatus(string status)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _status = status;
        ShowHoverText();
    }

    // A meeting recording is what a resting icon reports; a dictation on screen reports itself.
    private bool ShowsMeeting => _meetingRecording && _state == TrayIconState.Idle;

    private void ShowHoverText()
    {
        var text = ShowsMeeting ? Loc.T("EnviousWispr: recording a meeting") : Loc.Format("EnviousWispr: {0}", _status);
        _notifyIcon.Text = text.Length <= 127 ? text : text[..127];
    }

    /// <summary>Puts the tray icon in one state.</summary>
    public void SetState(TrayIconState state)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (state == _state)
        {
            return;
        }

        _state = state;
        _recordItem.Text = TrayMenuFormatting.FormatRecordingItemText(_state);
        _recordItem.Enabled = _state != TrayIconState.Processing;
        _itemGlyphs[_recordItem] = _state == TrayIconState.Recording
            ? TrayMenuGlyphKind.StopRecording
            : TrayMenuGlyphKind.Microphone;
        RefreshItemIcon(_recordItem, _itemGlyphs[_recordItem]);
        _sweepAngle = 0;
        ReconcileSweep();
        ShowHoverText();
        PaintState();
    }

    internal string StatusHeaderText => _statusHeaderItem.Text ?? string.Empty;

    internal string VersionText => _versionItem.Text ?? string.Empty;

    internal string RecordItemText => _recordItem.Text ?? string.Empty;

    internal bool RecordItemEnabled => _recordItem.Enabled;

    internal string RecordItemShortcut => _recordItem.ShortcutKeyDisplayString ?? string.Empty;

    internal TrayMenuThemeMode EffectiveMenuThemeMode => _menuColors.Mode;

    internal bool IsUpdateBadgeShown => _updateAvailable && _showUpdateAlert;

    internal bool IsUpdateAvailableMenuItemVisible => _updateAvailableItem.Available;

    internal string UpdateAvailableMenuItemText => _updateAvailableItem.Text ?? string.Empty;

    internal bool IsLastPreviewVisible => _lastPreview.Available;

    internal string LastPreviewText => _lastPreview.Text ?? string.Empty;

    internal bool PasteLastEnabled => _pasteLast.Enabled;

    internal int CachedIconCount => _iconCache.Count;

    internal static int SweepTimerIntervalMs => SweepIntervalMs;

    internal IReadOnlyList<string> VisibleMenuItemTexts =>
        _menu.Items
            .Cast<ToolStripItem>()
            .Where(item => item is not ToolStripSeparator && item.Available)
            .Select(item => item.Text ?? string.Empty)
            .ToArray();

    internal bool TryInvokeMenuItemForTest(string exactText)
    {
        var item = _menu.Items
            .OfType<ToolStripMenuItem>()
            .FirstOrDefault(candidate =>
                candidate.Available &&
                candidate.Enabled &&
                string.Equals(candidate.Text, exactText, StringComparison.Ordinal));
        if (item is null)
        {
            return false;
        }

        item.PerformClick();
        return true;
    }

    internal IReadOnlyList<(string Text, bool Checked)> MicrophoneMenuItems =>
        _microphoneMenu.DropDownItems
            .OfType<ToolStripMenuItem>()
            .Select(item => (item.Text ?? string.Empty, item.Checked))
            .ToArray();

    internal IReadOnlyList<(string Text, bool Checked)> AppearanceMenuItems =>
        _appearanceMenu.DropDownItems
            .OfType<ToolStripMenuItem>()
            .Select(item => (item.Text ?? string.Empty, item.Checked))
            .ToArray();

    internal void SimulateMenuOpeningForTest() => HandleMenuOpening();

    private void HandleMenuOpening()
    {
        if (_disposed)
        {
            return;
        }

        _pasteLast.Enabled = _hasLastDictation;
        _lastPreview.Visible = _hasLastDictation;
        ApplyMenuTheme();
        LastDictationPreviewRequested?.Invoke();
        MicrophoneMenuOpeningRequested?.Invoke();
    }

    private void UpdateAppearanceChecks()
    {
        _appearanceSystemItem.Checked = _appTheme == AppTheme.System;
        _appearanceLightItem.Checked = _appTheme == AppTheme.Light;
        _appearanceDarkItem.Checked = _appTheme == AppTheme.Dark;
    }

    private void ApplyMenuTheme()
    {
        var (systemUsesLight, appsUseLight) = ReadPersonalizeThemeFlags();
        var mode = TrayMenuThemeResolver.Resolve(
            _appTheme,
            SystemInformation.HighContrast,
            systemUsesLight,
            appsUseLight);
        _menuColors = TrayMenuColors.For(mode);

        var renderer = new FluentTrayMenuRenderer(_menuColors);
        ApplyThemeToDropDown(_menu, renderer);
        ApplyThemeToDropDown(_microphoneMenu.DropDown, renderer);
        ApplyThemeToDropDown(_appearanceMenu.DropDown, renderer);

        foreach (var (item, kind) in _itemGlyphs)
        {
            RefreshItemIcon(item, kind);
        }
    }

    private void RefreshItemIcon(ToolStripMenuItem item, TrayMenuGlyphKind kind)
    {
        var color = kind == TrayMenuGlyphKind.UpdateAvailable
            ? _palette.ResolveUpdateBadgeColor()
            : _menuColors.TextSecondary;
        var previous = item.Image;
        item.Image = FluentTrayMenuIcons.CreateIcon(kind, color);
        previous?.Dispose();
    }

    private void ApplyThemeToDropDown(ToolStripDropDown dropDown, FluentTrayMenuRenderer renderer)
    {
        dropDown.Renderer = renderer;
        dropDown.BackColor = _menuColors.Background;
        dropDown.ForeColor = _menuColors.TextPrimary;
        if (dropDown.IsHandleCreated)
        {
            FluentTrayMenuRenderer.ApplyWindowFrameAttributes(dropDown.Handle, _menuColors);
        }
    }

    private void AttachPopupLifecycle(ToolStripDropDown dropDown)
    {
        dropDown.HandleCreated += (_, _) =>
        {
            if (!_disposed && dropDown.IsHandleCreated)
            {
                FluentTrayMenuRenderer.ApplyWindowFrameAttributes(dropDown.Handle, _menuColors);
            }
        };
        dropDown.Opening += (_, _) =>
        {
            if (!_disposed && dropDown.IsHandleCreated)
            {
                FluentTrayMenuRenderer.ApplyWindowFrameAttributes(dropDown.Handle, _menuColors);
            }
        };
    }

    private static ToolStripMenuItem CreateInfoItem(string text) => new(text)
    {
        Enabled = false,
        Padding = new Padding(8, 5, 8, 5),
        Margin = new Padding(0, 1, 0, 1),
    };

    private ToolStripMenuItem CreateActionItem(
        string text,
        Action onClick,
        TrayMenuGlyphKind glyph,
        bool enabled = true)
    {
        var item = new ToolStripMenuItem(text, image: null, (_, _) => onClick())
        {
            Enabled = enabled,
            Padding = new Padding(8, 5, 8, 5),
            Margin = new Padding(0, 1, 0, 1),
        };
        _itemGlyphs[item] = glyph;
        return item;
    }

    private static ToolStripMenuItem CreateCheckableItem(string text, Action onClick) =>
        new(text, image: null, (_, _) => onClick())
        {
            Padding = new Padding(4, 5, 8, 5),
            Margin = new Padding(0, 1, 0, 1),
        };

    private ToolStripMenuItem CreateSubmenuHost(string text, TrayMenuGlyphKind glyph)
    {
        var item = new ToolStripMenuItem(text)
        {
            Padding = new Padding(8, 5, 8, 5),
            Margin = new Padding(0, 1, 0, 1),
        };
        _itemGlyphs[item] = glyph;
        if (item.DropDown is ToolStripDropDownMenu dropDownMenu)
        {
            dropDownMenu.ShowImageMargin = false;
            dropDownMenu.ShowCheckMargin = true;
            dropDownMenu.Font = _menuFont;
            dropDownMenu.Padding = new Padding(2, 6, 2, 6);
        }

        return item;
    }

    /// <summary>Re-reads what the user has asked Windows for, and redraws to match.</summary>
    private void RefreshSystemPreferences()
    {
        _animationsAllowed = SystemAnimationsAreOn();
        var (systemUsesLight, _) = ReadPersonalizeThemeFlags();
        _palette = SystemInformation.HighContrast
            ? TrayIconPalette.ForSystem(SystemColors.WindowText)
            : TrayIconPalette.ForTaskbar(systemUsesLight ?? false);
        _iconSize = Math.Max(16, GetSystemMetricsForDpi(SmallIconWidth, GetDpiForSystem()));
        InvalidateIconCache();
        ApplyMenuTheme();
        ReconcileSweep();
        PaintState();
    }

    internal static (bool? SystemUsesLightTheme, bool? AppsUseLightTheme) ReadPersonalizeThemeFlags()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                writable: false);
            if (key is null)
            {
                return (null, null);
            }

            return (
                ReadDwordBool(key.GetValue("SystemUsesLightTheme")),
                ReadDwordBool(key.GetValue("AppsUseLightTheme")));
        }
        catch
        {
            return (null, null);
        }
    }

    private static bool? ReadDwordBool(object? raw) => raw switch
    {
        int value => value != 0,
        _ => null,
    };

    private void ReconcileSweep()
    {
        var running = _state == TrayIconState.Processing && _animationsAllowed;
        _sweepTimer.Change(
            running ? TimeSpan.FromMilliseconds(SweepIntervalMs) : Timeout.InfiniteTimeSpan,
            running ? TimeSpan.FromMilliseconds(SweepIntervalMs) : Timeout.InfiniteTimeSpan);
    }

    private void AdvanceSweep()
    {
        if (_state != TrayIconState.Processing || !_animationsAllowed)
        {
            return;
        }

        _sweepAngle = (_sweepAngle + SweepStepDegrees) % 360.0;
        PaintState();
    }

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e) =>
        OnUiThread(RefreshSystemPreferences);

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) =>
        OnUiThread(RefreshSystemPreferences);

    private void OnUiThread(Action work) => _ui.Post(_ => RunIfAlive(work), state: null);

    private void RunIfAlive(Action work)
    {
        if (_disposed)
        {
            return;
        }

        work();
    }

    private void RebuildOverlayCardMenuItems()
    {
        foreach (var existing in _overlayCardItems)
        {
            _menu.Items.Remove(existing);
            existing.Dispose();
        }

        _overlayCardItems.Clear();

        if (_overlayCardMenu is not { } card || card.Choices.Count == 0)
        {
            return;
        }

        var insertionIndex = 0;
        var header = CreateInfoItem(TrayMenuFormatting.EscapeMnemonic(card.Title));
        _overlayCardItems.Add(header);
        _menu.Items.Insert(insertionIndex++, header);

        foreach (var choice in card.Choices)
        {
            var capturedAction = choice.Action;
            var item = new ToolStripMenuItem(
                TrayMenuFormatting.EscapeMnemonic(choice.Title),
                image: null,
                (_, _) => OverlayCardActionRequested?.Invoke(capturedAction))
            {
                Padding = new Padding(8, 5, 8, 5),
                Margin = new Padding(0, 1, 0, 1),
            };
            _overlayCardItems.Add(item);
            _menu.Items.Insert(insertionIndex++, item);
        }

        var separator = new ToolStripSeparator();
        _overlayCardItems.Add(separator);
        _menu.Items.Insert(insertionIndex, separator);
        ApplyMenuTheme();
    }

    private void PaintState()
    {
        var step = _state == TrayIconState.Processing
            ? ((int)Math.Round(_sweepAngle / SweepStepDegrees) % SweepFrameCount + SweepFrameCount) % SweepFrameCount
            : 0;
        var showBadge = _updateAvailable && _showUpdateAlert;
        var shown = ShowsMeeting ? TrayIconState.Meeting : _state;
        var key = (shown, step, showBadge);

        if (!_iconCache.TryGetValue(key, out var icon))
        {
            var angle = step * SweepStepDegrees;
            using var frame = TrayIconRenderer.Render(
                shown,
                _iconSize,
                _palette,
                angle,
                showUpdateBadge: showBadge);
            var handle = frame.GetHicon();
            try
            {
                using var fresh = Icon.FromHandle(handle);
                icon = (Icon)fresh.Clone();
            }
            finally
            {
                DestroyIcon(handle);
            }

            _iconCache[key] = icon;
        }

        _notifyIcon.Icon = icon;
    }

    private void InvalidateIconCache()
    {
        _notifyIcon.Icon = _icon;
        foreach (var cached in _iconCache.Values)
        {
            cached.Dispose();
        }

        _iconCache.Clear();
    }

    private static bool SystemAnimationsAreOn()
    {
        var enabled = 0;
        return SystemParametersInfo(ClientAreaAnimation, 0, ref enabled, 0) && enabled != 0;
    }

    public void ShowBackgroundNotice()
    {
        _updateNoticeUp = false;
        _notifyIcon.ShowBalloonTip(
            2500,
            Loc.T("EnviousWispr is still ready"),
            Loc.T("Use the tray icon to reopen settings. Push-to-talk keeps working in the background."),
            ToolTipIcon.Info);
    }

    /// <summary>Says once that a new version is available; a click on it raises <see cref="UpdateNoticeClicked"/>.</summary>
    public void ShowUpdateNotice(string title, string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (_disposed)
        {
            return;
        }

        _updateNoticeUp = true;
        _notifyIcon.ShowBalloonTip(5000, title, text, ToolTipIcon.Info);
    }

    /// <summary>What a click on a notice of this icon does: nothing, unless the last one was about a new version.</summary>
    internal void HandleNoticeClick()
    {
        if (_updateNoticeUp && !_disposed)
        {
            _updateNoticeUp = false;
            UpdateNoticeClicked?.Invoke();
        }
    }

    /// <summary>Displays a warning balloon tip when a tray-initiated action could not complete.</summary>
    public void ShowWarningNotice(string title, string message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        if (_disposed)
        {
            return;
        }

        _updateNoticeUp = false;
        _notifyIcon.ShowBalloonTip(3500, title, message, ToolTipIcon.Warning);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        _sweepTimer.Dispose();
        _overlayCardItems.Clear();
        _notifyIcon.Visible = false;
        _notifyIcon.Icon = null;
        _notifyIcon.Dispose();
        foreach (var item in _itemGlyphs.Keys)
        {
            var img = item.Image;
            item.Image = null;
            img?.Dispose();
        }

        _itemGlyphs.Clear();
        foreach (var cached in _iconCache.Values)
        {
            cached.Dispose();
        }

        _iconCache.Clear();
        _menu.Dispose();
        _menuFont.Dispose();
        _icon.Dispose();
    }

    private static Icon LoadIcon(string? iconPath)
    {
        if (!string.IsNullOrWhiteSpace(iconPath) && File.Exists(iconPath))
        {
            return new Icon(iconPath);
        }

        return Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ??
            (Icon)SystemIcons.Application.Clone();
    }

    private const uint ClientAreaAnimation = 0x1042;
    private const int SmallIconWidth = 49;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint handle);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(
        uint action, uint param, ref int value, uint update);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();
}
