using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using EnviousWispr.Core.Meetings;

namespace EnviousWispr.Services.Meetings;

/// <summary>
/// Bounded fail-open reader inspecting active call UI controls (UI Automation) and optional
/// per-process capture session mute state. Any error, timeout, or ambiguity returns
/// <see cref="CallSelfMuteReading.Unavailable"/> so the microphone is never silenced silently.
/// It also says whether a call window shows the button that leaves a joined call.
/// </summary>
public sealed class WindowsCallMuteReader : ICallMuteReader
{
    private const string UatEnvironmentVariable = "ENVIOUSWISPR_UAT_MEETING_MUTE";
    private const int MaxUiaNodesVisited = 400;
    private const int MaxUiaDepth = 9;
    private const string TeamsMuteButtonId = "microphone-button";
    // Teams in a browser names it this for a personal account; a work account may keep the app's id.
    private const string TeamsWebMuteButtonId = "mic-button";
    private const string TeamsLeaveButtonId = "hangup-button";
    private static readonly TimeSpan LiveReadBudget = TimeSpan.FromMilliseconds(220);
    private static readonly TimeSpan ZoomReadBudget = TimeSpan.FromMilliseconds(250);
    // A first search of a large meeting runs on after the read has answered "unknown".
    private static readonly TimeSpan ZoomSearchBudget = TimeSpan.FromSeconds(2);

    // Zoom's own words for the user's "mute my audio" and "unmute my audio" buttons, from the translation files
    // of its Mac app (7.2.5). Chinese is left out because its unmute word is the bare "unmute" that other rows'
    // buttons carry too, and Dutch because its unmute word reads "turn audio on": unknown words record.
    private static readonly string[] ZoomTranslatedUnmuteMyAudio =
    [
        "Stummschaltung für Audio aufheben", "Reactivar mi audio", "Rétablir mon audio", "Bunyikan audio saya",
        "Attiva il mio audio", "自分のオーディオをミュート解除する", "내 오디오 음소거 해제", "Wyłącz wyciszenie mojego dźwięku",
        "Ative meu áudio", "Включить мой звук", "Aktivera mitt ljud", "Sesimi aç", "Bỏ tắt tiếng âm thanh của tôi",
    ];

    private static readonly string[] ZoomTranslatedMuteMyAudio =
    [
        "Mein Audio stummschalten", "Silenciar mi audio", "Couper mon audio", "Bisukan audio saya",
        "Disattiva il mio audio", "自分のオーディオをミュートする", "내 오디오 음소거", "Wycisz mój dźwięk",
        "Desative meu áudio", "Выключить мой звук", "Inaktivera mitt ljud", "Sesimi kapat", "Tắt tiếng âm thanh của tôi",
    ];

    // The user's own mute button on each service's web page, in the words read live. Anything else records.
    private static readonly Dictionary<string, (string[] Muted, string[] Unmuted)> BrowserMuteLabels =
        new(StringComparer.Ordinal)
        {
            ["Google Meet"] = (["turn on microphone"], ["turn off microphone"]),
            ["Zoom"] = (["unmute my microphone", "unmute my audio"], ["mute my microphone", "mute my audio"]),
            ["Slack"] = (["unmute microphone"], ["mute microphone"]),
        };

    private readonly ICaptureSessionSource _captureSource;
    private readonly ICaptureSessionMuteProbe? _captureMuteProbe;
    private readonly TimeProvider _timeProvider;
    private readonly Func<IReadOnlyList<WindowsVisibleWindowSource.EnumeratedWindowInfo>> _visibleWindows;
    private readonly Func<IntPtr, bool, CallSelfMuteState>? _inspectWindow;
    private readonly TimeSpan _readBudget;
    private readonly ZoomAppMuteButton? _zoomApp;
    private readonly Func<IntPtr, string, bool?> _showsSlackHuddle;
    private int _zoomReadInFlight;
    private int _staReadInFlight;
    private int _buttonReadInFlight;

    // Nothing waits for this read, so it may take longer than a mute read.
    private static readonly TimeSpan ButtonReadBudget = TimeSpan.FromSeconds(2);

    public WindowsCallMuteReader(
        ICaptureSessionSource captureSource,
        ICaptureSessionMuteProbe? captureMuteProbe = null,
        TimeProvider? timeProvider = null)
        : this(captureSource, captureMuteProbe, timeProvider, visibleWindows: null, inspectWindow: null, zoomWindows: new NativeZoomWindows())
    {
    }

    internal WindowsCallMuteReader(
        ICaptureSessionSource captureSource,
        ICaptureSessionMuteProbe? captureMuteProbe,
        TimeProvider? timeProvider,
        Func<IReadOnlyList<WindowsVisibleWindowSource.EnumeratedWindowInfo>>? visibleWindows,
        Func<IntPtr, bool, CallSelfMuteState>? inspectWindow,
        TimeSpan? readBudget = null,
        IZoomWindows? zoomWindows = null,
        Func<IntPtr, string, bool?>? showsSlackHuddle = null)
    {
        _showsSlackHuddle = showsSlackHuddle ?? SlackHuddlePage.Shared.Shows;
        _captureSource = captureSource ?? throw new ArgumentNullException(nameof(captureSource));
        _captureMuteProbe = captureMuteProbe;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _visibleWindows = visibleWindows ?? WindowsVisibleWindowSource.EnumerateNativeVisibleWindows;
        _inspectWindow = inspectWindow;
        _readBudget = readBudget ?? LiveReadBudget;
        _zoomApp = zoomWindows is null ? null : new ZoomAppMuteButton(zoomWindows, _timeProvider);
    }

    public async Task<CallSelfMuteReading> ReadSelfMuteAsync(
        DetectedCallSignal? activeCall,
        CancellationToken cancellationToken = default)
    {
        var nowUtc = _timeProvider.GetUtcNow();
        if (TryReadUatOverride(activeCall?.AppName, nowUtc, out var uatReading))
        {
            return uatReading;
        }

        if (activeCall is null || !OperatingSystem.IsWindows())
        {
            return CallSelfMuteReading.Unavailable(activeCall?.AppName, nowUtc);
        }

        IReadOnlyList<ActiveCaptureProcess> onMicrophone;
        try
        {
            onMicrophone = await _captureSource.GetActiveCaptureProcessesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            return CallSelfMuteReading.Unavailable(activeCall.AppName, _timeProvider.GetUtcNow());
        }

        var state = await ReadProgramAsync(activeCall, onMicrophone, cancellationToken).ConfigureAwait(false);
        if (state == CallSelfMuteState.Muted)
        {
            // Muted in one call says nothing about another: every call program and browser holding the
            // microphone has to show it, or the voice is recorded.
            foreach (var other in OtherProgramsOnMicrophone(activeCall, onMicrophone))
            {
                state = await ReadProgramAsync(other, onMicrophone, cancellationToken).ConfigureAwait(false);
                if (state != CallSelfMuteState.Muted)
                {
                    break;
                }
            }
        }

        return state == CallSelfMuteState.Unknown
            ? CallSelfMuteReading.Unavailable(activeCall.AppName, _timeProvider.GetUtcNow())
            : new CallSelfMuteReading(state, activeCall.AppName, _timeProvider.GetUtcNow(), CanSeeMuteState: true);
    }

    private static IEnumerable<DetectedCallSignal> OtherProgramsOnMicrophone(
        DetectedCallSignal active,
        IReadOnlyList<ActiveCaptureProcess> onMicrophone) =>
        onMicrophone
            .Select(capture => (capture, role: CallAppCatalog.ClassifyProcess(capture.ProcessName, out var app), app))
            .Where(entry => entry.role != CallAppRole.Ignore)
            .Select(entry => new DetectedCallSignal(
                entry.app ?? string.Empty,
                CallAppCatalog.NormalizeProcessName(entry.capture.ProcessName),
                IsBrowser: entry.role == CallAppRole.Browser,
                entry.capture.ProcessId))
            // By program file, not by app name: two editions of one call app each have their own button.
            .Where(program => !string.Equals(program.ProcessName, active.ProcessName, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(program => program.ProcessName.ToUpperInvariant());

    private async Task<CallSelfMuteState> ReadProgramAsync(
        DetectedCallSignal program,
        IReadOnlyList<ActiveCaptureProcess> onMicrophone,
        CancellationToken cancellationToken)
    {
        // A browser holding the microphone twice has two users of it, and one call window cannot speak for both.
        if (program.IsBrowser && onMicrophone.Count(capture => string.Equals(
                CallAppCatalog.NormalizeProcessName(capture.ProcessName),
                program.ProcessName,
                StringComparison.OrdinalIgnoreCase)) != 1)
        {
            return CallSelfMuteState.Unknown;
        }

        // The Zoom app gives UI Automation no buttons, and walking its windows usually takes that read's whole time
        // limit, so the older interface is asked first.
        if (!program.IsBrowser && program.AppName == "Zoom" && _zoomApp is not null)
        {
            var zoomState = await ReadZoomAppAsync(_zoomApp, cancellationToken).ConfigureAwait(false);
            if (zoomState != CallSelfMuteState.Unknown)
            {
                return zoomState;
            }
        }

        var uiaState = await ReadViaUiAutomationAsync(program, cancellationToken).ConfigureAwait(false);
        if (uiaState != CallSelfMuteState.Unknown)
        {
            return uiaState;
        }

        // Only treat per-app WASAPI capture mute == true as Muted (unmuted WASAPI cannot distinguish internal DSP mute).
        if (!program.IsBrowser && _captureMuteProbe is not null)
        {
            try
            {
                var sessionMuted = await _captureMuteProbe
                    .TryReadProcessCaptureMuteAsync(program.ProcessId, cancellationToken)
                    .ConfigureAwait(false);
                if (sessionMuted == true)
                {
                    return CallSelfMuteState.Muted;
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
            {
            }
        }

        return CallSelfMuteState.Unknown;
    }

    /// <summary>
    /// True only when the call's window shows the button that leaves a joined call, which the screen before
    /// joining does not have. Teams is known by the button's id, the same in every language. Any error, timeout
    /// or doubt answers false.
    /// </summary>
    public async Task<bool> ShowsLeaveButtonAsync(
        DetectedCallSignal call,
        CancellationToken cancellationToken = default) =>
        await ReadLeaveButtonAsync(call, cancellationToken).ConfigureAwait(false) == true;

    /// <summary>The same with its doubt: false only when windows were read and none shows it, null when that cannot be told.</summary>
    public async Task<bool?> ReadLeaveButtonAsync(
        DetectedCallSignal call,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (!OperatingSystem.IsWindows() || Interlocked.CompareExchange(ref _buttonReadInFlight, 1, 0) != 0)
        {
            return null;
        }

        var answer = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            bool? found = null;
            try
            {
                // A Teams page can be a call by its address alone, with no window title that says so. Only then is
                // every window of that browser asked. With call titles about, the button must be in the one
                // matched: another meeting's button says nothing about this one.
                var own = _visibleWindows()
                    .Where(window => string.Equals(
                        CallAppCatalog.NormalizeProcessName(window.ProcessName),
                        call.ProcessName,
                        StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var windows = call is { IsBrowser: true, AppName: "Microsoft Teams" } &&
                    own.All(window => CallAppCatalog.ClassifyBrowserWindowTitle(window.Title) is null)
                        ? own.Select(window => window.Hwnd)
                        : FindMatchingCallWindowHandles(call);
                var asked = windows.ToList();
                found = asked.Count == 0 ? null : asked.Any(window => HasLeaveButton(window, call.AppName));
            }
            catch
            {
            }
            finally
            {
                Interlocked.Exchange(ref _buttonReadInFlight, 0);
                answer.TrySetResult(found);
            }
        })
        {
            IsBackground = true,
            Name = "EnviousWispr-CallButtonReader",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        try
        {
            return await answer.Task.WaitAsync(ButtonReadBudget, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
        {
            return null;
        }
    }

    private static bool HasLeaveButton(IntPtr window, string appName)
    {
        var root = AutomationElement.FromHandle(window);
        if (appName == "Microsoft Teams")
        {
            return root.FindFirst(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, "hangup-button")) is not null;
        }

        var names = root
            .FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button))
            .Cast<AutomationElement>()
            .Select(button => button.Current.Name)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToList();
        return names.Any(name => IsBrowserLeaveCallLabel(name, appName)) && !names.Any(IsBrowserPreJoinLabel);
    }

    public static bool TryReadUatOverride(
        string? appName,
        DateTimeOffset nowUtc,
        out CallSelfMuteReading reading)
    {
        var raw = Environment.GetEnvironmentVariable(UatEnvironmentVariable)?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            reading = default!;
            return false;
        }

        var resolvedApp = string.IsNullOrWhiteSpace(appName) ? "Zoom" : appName.Trim();
        if (string.Equals(raw, "muted", StringComparison.OrdinalIgnoreCase))
        {
            reading = new CallSelfMuteReading(CallSelfMuteState.Muted, resolvedApp, nowUtc, CanSeeMuteState: true);
            return true;
        }

        if (string.Equals(raw, "unmuted", StringComparison.OrdinalIgnoreCase))
        {
            reading = new CallSelfMuteReading(CallSelfMuteState.Unmuted, resolvedApp, nowUtc, CanSeeMuteState: true);
            return true;
        }

        if (string.Equals(raw, "cannot-see", StringComparison.OrdinalIgnoreCase))
        {
            reading = CallSelfMuteReading.Unavailable(resolvedApp, nowUtc);
            return true;
        }

        reading = default!;
        return false;
    }

    /// <summary>
    /// Classifies an accessible button label strictly; ignores ambiguous, participant-targeting,
    /// deafen, or system-speaker controls so unknown labels always fail open.
    /// </summary>
    public static CallSelfMuteState ClassifyControlLabel(string? controlName)
    {
        if (string.IsNullOrWhiteSpace(controlName))
        {
            return CallSelfMuteState.Unknown;
        }

        var normalized = StripTrailingShortcutHint(controlName);
        if (string.IsNullOrEmpty(normalized))
        {
            return CallSelfMuteState.Unknown;
        }

        // Whole words of Zoom's own go first: "Rétablir" carries "tab".
        if (ZoomTranslatedUnmuteMyAudio.Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            return CallSelfMuteState.Muted;
        }

        if (ZoomTranslatedMuteMyAudio.Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            return CallSelfMuteState.Unmuted;
        }

        if (ContainsIgnoreCase(normalized, "everyone") ||
            ContainsIgnoreCase(normalized, "all") ||
            ContainsIgnoreCase(normalized, "participant") ||
            ContainsIgnoreCase(normalized, "deafen") ||
            ContainsIgnoreCase(normalized, "ask to") ||
            ContainsIgnoreCase(normalized, "speaker") ||
            ContainsIgnoreCase(normalized, "tab") ||
            ContainsIgnoreCase(normalized, "site"))
        {
            return CallSelfMuteState.Unknown;
        }

        if (EqualsAny(
                normalized,
                "unmute",
                "unmute mic",
                "unmute my mic",
                "unmute microphone",
                "unmute my microphone",
                "unmute my audio",
                "unmute audio",
                "turn on microphone",
                "microphone off",
                "microphone is muted",
                "audio is muted"))
        {
            return CallSelfMuteState.Muted;
        }

        if (EqualsAny(
                normalized,
                "mute",
                "mute mic",
                "mute my mic",
                "mute microphone",
                "mute my microphone",
                "mute my audio",
                "mute audio",
                "turn off microphone",
                "microphone on"))
        {
            return CallSelfMuteState.Unmuted;
        }

        return CallSelfMuteState.Unknown;
    }

    /// <summary>
    /// Evaluates accessible controls collected from a single window; browser windows require live
    /// hangup/leave evidence and reject pre-join lobby screens so background calls are never muted.
    /// </summary>
    public static CallSelfMuteState EvaluateWindowControls(
        bool isBrowserWindow,
        IEnumerable<(bool IsButtonOrCheckBox, string? Label)> controls)
    {
        ArgumentNullException.ThrowIfNull(controls);

        var foundState = CallSelfMuteState.Unknown;
        var matchCount = 0;
        var hasActiveLeaveControl = false;
        var hasPreJoinControl = false;

        foreach (var (isButtonOrCheckBox, label) in controls)
        {
            if (!isButtonOrCheckBox || string.IsNullOrWhiteSpace(label))
            {
                continue;
            }

            if (isBrowserWindow)
            {
                if (IsBrowserPreJoinLabel(label))
                {
                    hasPreJoinControl = true;
                }
                else if (IsBrowserLeaveCallLabel(label, appName: null))
                {
                    hasActiveLeaveControl = true;
                }
            }

            var labelState = ClassifyControlLabel(label);
            if (labelState != CallSelfMuteState.Unknown)
            {
                matchCount++;
                if (foundState == CallSelfMuteState.Unknown)
                {
                    foundState = labelState;
                }
                else if (foundState != labelState || matchCount > 2)
                {
                    return CallSelfMuteState.Unknown;
                }
            }
        }

        if (isBrowserWindow && (hasPreJoinControl || !hasActiveLeaveControl))
        {
            return CallSelfMuteState.Unknown;
        }

        return foundState;
    }

    private static bool IsBrowserLeaveCallLabel(string label, string? appName)
    {
        var normalized = StripTrailingShortcutHint(label);
        // The host of a Zoom meeting has "End" where everyone else has "Leave".
        if (appName == "Zoom" && EqualsAny(normalized, "end"))
        {
            return true;
        }

        return EqualsAny(
            normalized,
            "leave",
            "leave call",
            "leave meeting",
            "leave huddle",
            "leave room",
            "hang up",
            "end call",
            "disconnect");
    }

    private static bool IsBrowserPreJoinLabel(string label)
    {
        var normalized = StripTrailingShortcutHint(label);
        return EqualsAny(
            normalized,
            "join now",
            "ask to join",
            "join meeting",
            "join call",
            "enter waiting room");
    }

    // Its own thread and time limit: a Zoom that stops answering holds one thread, and recording goes on.
    private async Task<CallSelfMuteState> ReadZoomAppAsync(ZoomAppMuteButton zoomApp, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested ||
            Interlocked.CompareExchange(ref _zoomReadInFlight, 1, 0) != 0)
        {
            return CallSelfMuteState.Unknown;
        }

        var answer = new TaskCompletionSource<CallSelfMuteState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var result = CallSelfMuteState.Unknown;
            try
            {
                using var repeat = new CancellationTokenSource(ZoomReadBudget);
                using var search = new CancellationTokenSource(ZoomSearchBudget);
                result = zoomApp.Read(repeat.Token, search.Token);
            }
            catch
            {
            }
            finally
            {
                Interlocked.Exchange(ref _zoomReadInFlight, 0);
                answer.TrySetResult(result);
            }
        })
        {
            IsBackground = true,
            Name = "EnviousWispr-ZoomMuteReader",
        };
        if (OperatingSystem.IsWindows())
        {
            thread.SetApartmentState(ApartmentState.STA);
        }

        try
        {
            thread.Start();
        }
        catch
        {
            Interlocked.Exchange(ref _zoomReadInFlight, 0);
            return CallSelfMuteState.Unknown;
        }

        try
        {
            return await answer.Task.WaitAsync(ZoomReadBudget + TimeSpan.FromMilliseconds(40), cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            return CallSelfMuteState.Unknown;
        }
    }

    private async Task<CallSelfMuteState> ReadViaUiAutomationAsync(
        DetectedCallSignal activeCall,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested ||
            Interlocked.CompareExchange(ref _staReadInFlight, 1, 0) != 0)
        {
            return CallSelfMuteState.Unknown;
        }

        var tcs = new TaskCompletionSource<CallSelfMuteState>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budgetCts.CancelAfter(_readBudget);
        var budgetToken = budgetCts.Token;

        var thread = new Thread(() =>
        {
            var result = CallSelfMuteState.Unknown;
            try
            {
                result = InspectCallWindowsOnSta(activeCall, budgetToken);
            }
            catch
            {
            }
            finally
            {
                // Free before the answer is out: the next program's read may follow at once.
                Interlocked.Exchange(ref _staReadInFlight, 0);
                tcs.TrySetResult(result);
            }
        })
        {
            IsBackground = true,
            Name = "EnviousWispr-CallMuteReader",
        };
        if (OperatingSystem.IsWindows())
        {
            thread.SetApartmentState(ApartmentState.STA);
        }

        try
        {
            thread.Start();
        }
        catch
        {
            Interlocked.Exchange(ref _staReadInFlight, 0);
            return CallSelfMuteState.Unknown;
        }

        try
        {
            return await tcs.Task.WaitAsync(_readBudget + TimeSpan.FromMilliseconds(40), cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            return CallSelfMuteState.Unknown;
        }
    }

    private CallSelfMuteState InspectCallWindowsOnSta(
        DetectedCallSignal activeCall,
        CancellationToken cancellationToken)
    {
        var candidates = FindMatchingCallWindowHandles(activeCall);
        if (candidates.Count == 0)
        {
            return CallSelfMuteState.Unknown;
        }

        var observed = CallSelfMuteState.Unknown;
        var deadlineTicks = Stopwatch.GetTimestamp() +
            (long)(_readBudget.TotalSeconds * Stopwatch.Frequency);

        foreach (var hwnd in candidates)
        {
            if (cancellationToken.IsCancellationRequested || Stopwatch.GetTimestamp() >= deadlineTicks)
            {
                return CallSelfMuteState.Unknown;
            }

            var windowState = _inspectWindow is not null
                ? _inspectWindow(hwnd, activeCall.IsBrowser)
                : (activeCall.IsTeamsApp ? ReadTeamsAppButton(hwnd)
                    : activeCall.IsBrowser && activeCall.AppName == "Microsoft Teams" ? ReadTeamsBrowserButton(hwnd)
                    : activeCall.IsBrowser && BrowserMuteLabels.ContainsKey(activeCall.AppName)
                        ? ReadBrowserPageButton(hwnd, activeCall.AppName)
                    : null) ??
                  InspectSingleWindowBfs(hwnd, activeCall.IsBrowser, deadlineTicks, cancellationToken);
            if (windowState == CallSelfMuteState.Unknown)
            {
                continue;
            }

            if (observed == CallSelfMuteState.Unknown)
            {
                observed = windowState;
            }
            else if (observed != windowState)
            {
                // Conflicting states across windows must fail open.
                return CallSelfMuteState.Unknown;
            }
        }

        return observed;
    }

    /// <summary>
    /// What the mute button of a joined call in the Teams app says, or null when this window has none. The app
    /// keeps it deeper than the walk goes, but under an id of its own (#914).
    /// </summary>
    private static CallSelfMuteState? ReadTeamsAppButton(IntPtr hwnd)
    {
        try
        {
            var button = AutomationElement.FromHandle(hwnd).FindFirst(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, TeamsMuteButtonId));
            return button is null ? null : ClassifyControlLabel(button.Current.Name);
        }
        catch (ElementNotAvailableException)
        {
            return null;
        }
    }

    /// <summary>
    /// The same for a Teams page in a browser, which the walk does not reach either. Null when the window has no
    /// mute button. The button counts only alone and beside the leave button, which a joined call has.
    /// </summary>
    private static CallSelfMuteState? ReadTeamsBrowserButton(IntPtr hwnd)
    {
        try
        {
            // One search that brings the id and name back with it: nothing is asked of an element afterwards.
            var request = new CacheRequest();
            request.Add(AutomationElement.AutomationIdProperty);
            request.Add(AutomationElement.NameProperty);
            var ids = new[] { TeamsWebMuteButtonId, TeamsMuteButtonId, TeamsLeaveButtonId }
                .Select(id => (Condition)new PropertyCondition(AutomationElement.AutomationIdProperty, id))
                .ToArray();
            List<AutomationElement> found;
            using (request.Activate())
            {
                found = AutomationElement.FromHandle(hwnd)
                    .FindAll(TreeScope.Descendants, new OrCondition(ids))
                    .Cast<AutomationElement>()
                    .ToList();
            }

            var mute = found.Where(element => element.Cached.AutomationId != TeamsLeaveButtonId).ToList();
            if (mute.Count == 0)
            {
                return null;
            }

            return mute.Count == 1 && found.Count > 1
                ? ClassifyControlLabel(mute[0].Cached.Name)
                : CallSelfMuteState.Unknown;
        }
        catch (Exception exception) when (exception is ElementNotAvailableException or InvalidOperationException or COMException)
        {
            return CallSelfMuteState.Unknown;
        }
    }

    /// <summary>
    /// What the mute button of a joined Meet, Zoom or Slack call in a browser says. Their pages keep it deeper than
    /// the walk goes, so the whole page is searched, as the Mac app does for Meet: only the service's own words
    /// count, and only on a single button.
    /// </summary>
    private static CallSelfMuteState ReadBrowserPageButton(IntPtr hwnd, string appName)
    {
        try
        {
            var request = new CacheRequest();
            request.Add(AutomationElement.NameProperty);
            var buttons = new OrCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox));
            List<string> names;
            using (request.Activate())
            {
                names = AutomationElement.FromHandle(hwnd)
                    .FindAll(TreeScope.Descendants, buttons)
                    .Cast<AutomationElement>()
                    .Select(element => element.Cached.Name)
                    .ToList();
            }

            return EvaluateBrowserPage(appName, names);
        }
        catch (Exception exception) when (exception is ElementNotAvailableException or InvalidOperationException or COMException)
        {
            return CallSelfMuteState.Unknown;
        }
    }

    /// <summary>The same decision over the names of a page's buttons.</summary>
    internal static CallSelfMuteState EvaluateBrowserPage(string appName, IReadOnlyList<string> buttonNames)
    {
        if (!BrowserMuteLabels.TryGetValue(appName, out var labels))
        {
            return CallSelfMuteState.Unknown;
        }

        var names = buttonNames.Where(name => !string.IsNullOrWhiteSpace(name)).ToList();
        if (names.Any(IsBrowserPreJoinLabel) || !names.Any(name => IsBrowserLeaveCallLabel(name, appName)))
        {
            return CallSelfMuteState.Unknown;
        }

        var own = names
            .Select(StripTrailingShortcutHint)
            .Where(name => EqualsAny(name, labels.Muted) || EqualsAny(name, labels.Unmuted))
            .ToList();
        if (own.Count != 1)
        {
            return CallSelfMuteState.Unknown;
        }

        return EqualsAny(own[0], labels.Muted) ? CallSelfMuteState.Muted : CallSelfMuteState.Unmuted;
    }

    private static CallSelfMuteState InspectSingleWindowBfs(
        IntPtr hwnd,
        bool isBrowserWindow,
        long deadlineTicks,
        CancellationToken cancellationToken)
    {
        AutomationElement? root;
        try
        {
            root = AutomationElement.FromHandle(hwnd);
        }
        catch
        {
            return CallSelfMuteState.Unknown;
        }

        if (root is null)
        {
            return CallSelfMuteState.Unknown;
        }

        var walker = TreeWalker.ControlViewWalker;
        var queue = new Queue<(AutomationElement Element, int Depth)>();
        queue.Enqueue((root, 0));
        var visited = 0;
        var controls = new List<(bool IsButtonOrCheckBox, string? Label)>(64);

        while (queue.Count > 0 && visited < MaxUiaNodesVisited)
        {
            if (cancellationToken.IsCancellationRequested ||
                ((visited & 15) == 0 && Stopwatch.GetTimestamp() >= deadlineTicks))
            {
                return CallSelfMuteState.Unknown;
            }

            var (current, depth) = queue.Dequeue();
            visited++;

            try
            {
                var controlType = current.Current.ControlType;
                var isButtonOrCheckBox = controlType == ControlType.Button || controlType == ControlType.CheckBox;
                if (isButtonOrCheckBox)
                {
                    controls.Add((true, current.Current.Name));
                }

                if (depth >= MaxUiaDepth)
                {
                    continue;
                }

                var child = walker.GetFirstChild(current);
                while (child is not null && visited + queue.Count < MaxUiaNodesVisited)
                {
                    queue.Enqueue((child, depth + 1));
                    child = walker.GetNextSibling(child);
                }
            }
            catch (Exception exception) when (exception is ElementNotAvailableException or InvalidOperationException or COMException)
            {
            }
        }

        return EvaluateWindowControls(isBrowserWindow, controls);
    }

    private List<IntPtr> FindMatchingCallWindowHandles(DetectedCallSignal activeCall)
    {
        var windows = _visibleWindows();
        if (activeCall.IsBrowser)
        {
            // Other windows of the browser do not matter; a second window that looks like a call does.
            // A Slack huddle's window has no word of a huddle in its title, so its page is asked. One that cannot
            // be ruled out counts: beside another call it may be the one the person is speaking in.
            var calls = windows
                .Where(window => string.Equals(
                    CallAppCatalog.NormalizeProcessName(window.ProcessName),
                    activeCall.ProcessName,
                    StringComparison.OrdinalIgnoreCase))
                .Select(window => (window.Hwnd, app: CallAppCatalog.ClassifyBrowserWindowTitle(window.Title) ??
                    (CallAppCatalog.MayBeSlackHuddleWindow(window.Title) &&
                     _showsSlackHuddle(window.Hwnd, window.Title) != false
                        ? "Slack"
                        : null)))
                .Where(window => window.app is not null)
                .ToList();
            return calls.Count == 1 &&
                   (activeCall.AppName.Length == 0 || string.Equals(calls[0].app, activeCall.AppName, StringComparison.Ordinal))
                ? [calls[0].Hwnd]
                : [];
        }

        var exactPidResults = new List<IntPtr>();
        var fallbackResults = new List<IntPtr>();
        foreach (var window in windows)
        {
            var processName = CallAppCatalog.NormalizeProcessName(window.ProcessName);
            if (activeCall.ProcessId > 0 && window.Pid == activeCall.ProcessId)
            {
                exactPidResults.Add(window.Hwnd);
            }
            else if (string.Equals(processName, activeCall.ProcessName, StringComparison.OrdinalIgnoreCase) ||
                     (CallAppCatalog.ClassifyProcess(processName, out var friendlyName) == CallAppRole.CallApp &&
                      string.Equals(friendlyName, activeCall.AppName, StringComparison.Ordinal)))
            {
                fallbackResults.Add(window.Hwnd);
            }
        }

        return exactPidResults.Count > 0 ? exactPidResults : fallbackResults;
    }

    private static string StripTrailingShortcutHint(string input)
    {
        var trimmed = input.Trim();
        var openParen = trimmed.LastIndexOf('(');
        if (openParen > 0 && trimmed.EndsWith(')'))
        {
            trimmed = trimmed[..openParen].TrimEnd();
        }

        var commaIndex = trimmed.IndexOf(',', StringComparison.Ordinal);
        if (commaIndex > 0)
        {
            var prefix = trimmed[..commaIndex].Trim();
            if (prefix.Length > 0)
            {
                trimmed = prefix;
            }
        }

        return trimmed;
    }

    private static bool EqualsAny(string value, params string[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (string.Equals(value, candidate, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsIgnoreCase(string haystack, string needle) =>
        haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);
}
