using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Services.Input;

namespace EnviousWispr.Services.Meetings;

/// <summary>
/// Pure accessible snapshot node representing a bounded UI Automation element inside a
/// confirmed Google Voice browser document.
/// </summary>
public sealed record GoogleVoiceUiNode(
    string RoleOrControlType,
    string? Name = null,
    string? ClassTokens = null,
    string? AutomationId = null,
    IReadOnlyList<GoogleVoiceUiNode>? Children = null);

/// <summary>
/// Bounded, fail-open UI Automation reader for active Google Voice web call panels.
/// Enforces single-flight execution, external timeout &lt;= 250ms, hung-window prechecks,
/// node/depth caps, multi-page ambiguity rejection, and live dictation preemption.
/// </summary>
public sealed class WindowsGoogleVoiceCallerReader : IGoogleVoiceCallerReader
{
    public const string UatEnvironmentVariable = "ENVIOUSWISPR_UAT_GOOGLE_VOICE_CALLER";
    public const int MaxChromeUiaNodes = 350;
    public const int MaxChromeUiaDepth = 8;
    public const int MaxPanelUiaNodes = 450;
    public const int MaxPanelUiaDepth = 16;

    public static readonly TimeSpan DefaultInternalBudget = TimeSpan.FromMilliseconds(200);
    public static readonly TimeSpan DefaultExternalTimeout = TimeSpan.FromMilliseconds(240);

    private static readonly char[] ClassTokenSeparators = [' ', '\t', '\r', '\n'];
    private static readonly string[] IgnoredControlLabels =
    [
        "ongoing call",
        "incoming call",
        "calling",
        "calling...",
        "ringing",
        "ringing...",
        "connected",
        "connecting",
        "connecting...",
        "on hold",
        "call ended",
        "ending call",
        "google voice",
        "voice",
        "hang up",
        "end call",
        "mute",
        "unmute",
        "mute microphone",
        "unmute microphone",
        "hold",
        "resume",
        "merge",
        "merge calls",
        "keypad",
        "transfer",
        "record",
        "stop recording",
        "audio",
        "audio settings",
        "settings",
        "people",
        "conference call",
        "group call",
    ];

    private readonly Func<CancellationToken, Task<GoogleVoiceCallerReading>>? _probeOverride;
    private readonly TimeSpan _internalBudget;
    private readonly TimeSpan _externalTimeout;
    private int _readInFlight;
    private int _skippedDictationTicks;

    public WindowsGoogleVoiceCallerReader()
        : this(probeOverride: null, internalBudget: null, externalTimeout: null)
    {
    }

    internal WindowsGoogleVoiceCallerReader(
        Func<CancellationToken, Task<GoogleVoiceCallerReading>>? probeOverride,
        TimeSpan? internalBudget = null,
        TimeSpan? externalTimeout = null)
    {
        _probeOverride = probeOverride;
        _internalBudget = ClampBudget(internalBudget ?? DefaultInternalBudget, DefaultInternalBudget);
        _externalTimeout = ClampBudget(externalTimeout ?? DefaultExternalTimeout, DefaultExternalTimeout);
    }

    public int SkippedDictationTicks => Volatile.Read(ref _skippedDictationTicks);

    public TimeSpan ExternalTimeout => _externalTimeout;

    public async Task<GoogleVoiceCallerReading> ReadActiveCallerAsync(
        bool isDictationActive,
        CancellationToken cancellationToken = default)
    {
        if (isDictationActive)
        {
            Interlocked.Increment(ref _skippedDictationTicks);
            return GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.SkippedDictation);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.Unreadable);
        }

        if (TryReadUatOverride(out var uatReading))
        {
            return uatReading;
        }

        if (_probeOverride is null && !OperatingSystem.IsWindows())
        {
            return GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.NoActiveCall);
        }

        if (Interlocked.CompareExchange(ref _readInFlight, 1, 0) != 0)
        {
            return GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.SkippedInFlight);
        }

        if (_probeOverride is not null)
        {
            return await RunBoundedOverrideProbeAsync(_probeOverride, cancellationToken).ConfigureAwait(false);
        }

        return await RunBoundedLiveStaProbeAsync(cancellationToken).ConfigureAwait(false);
    }

    public static bool TryReadUatOverride(out GoogleVoiceCallerReading reading)
    {
        var raw = Environment.GetEnvironmentVariable(UatEnvironmentVariable);
        return TryParseUatOverride(raw, out reading);
    }

    public static bool TryParseUatOverride(string? raw, out GoogleVoiceCallerReading reading)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            reading = GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.NoActiveCall);
            return false;
        }

        var trimmed = raw.Trim();
        if (string.Equals(trimmed, "clear", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase))
        {
            reading = GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.NoActiveCall, usedUatOverride: true);
            return true;
        }

        if (string.Equals(trimmed, "unreadable", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "error", StringComparison.OrdinalIgnoreCase))
        {
            reading = GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.Unreadable, usedUatOverride: true);
            return true;
        }

        if (string.Equals(trimmed, "ambiguous", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "multiple", StringComparison.OrdinalIgnoreCase))
        {
            reading = GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.AmbiguousMultiplePages, usedUatOverride: true);
            return true;
        }

        if (string.Equals(trimmed, "merged", StringComparison.OrdinalIgnoreCase))
        {
            reading = new GoogleVoiceCallerReading(
                GoogleVoiceCallerReadStatus.Ok,
                Array.Empty<MeetingCallParty>(),
                IsMergedCall: true,
                UsedUatOverride: true);
            return true;
        }

        if (trimmed.StartsWith("merged:", StringComparison.OrdinalIgnoreCase))
        {
            var payload = trimmed["merged:".Length..].Trim();
            var parties = ParseUatParties(payload);
            reading = new GoogleVoiceCallerReading(
                GoogleVoiceCallerReadStatus.Ok,
                parties,
                IsMergedCall: true,
                UsedUatOverride: true);
            return true;
        }

        var singleParties = ParseUatParties(trimmed);
        if (singleParties.Length == 0)
        {
            reading = GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.NoActiveCall, usedUatOverride: true);
            return true;
        }

        reading = new GoogleVoiceCallerReading(
            GoogleVoiceCallerReadStatus.Ok,
            singleParties,
            IsMergedCall: singleParties.Length > 1,
            UsedUatOverride: true);
        return true;
    }

    public static GoogleVoiceCallerReading ParseWindowSnapshots(IEnumerable<GoogleVoiceUiNode> documentRoots)
    {
        ArgumentNullException.ThrowIfNull(documentRoots);

        var roots = documentRoots as IReadOnlyList<GoogleVoiceUiNode> ?? documentRoots.ToArray();
        if (roots.Count == 0)
        {
            return GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.NoActiveCall);
        }

        if (roots.Count > 1)
        {
            return GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.AmbiguousMultiplePages);
        }

        return ParsePanelSnapshot(roots[0]);
    }

    public static GoogleVoiceCallerReading ParsePanelSnapshot(GoogleVoiceUiNode documentRoot)
    {
        ArgumentNullException.ThrowIfNull(documentRoot);

        var activeCallPanels = FindTopLevelActiveCallNodes(documentRoot);
        if (activeCallPanels.Count > 0)
        {
            return ParseClassBasedPanels(activeCallPanels);
        }

        return ParseStructuralActivePanel(documentRoot);
    }

    private static MeetingCallParty[] ParseUatParties(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return Array.Empty<MeetingCallParty>();
        }

        var segments = payload.Split(';', StringSplitOptions.RemoveEmptyEntries);
        var parties = new List<MeetingCallParty>(segments.Length);
        foreach (var segment in segments)
        {
            var fields = segment.Split('|');
            var primary = fields.Length > 0 ? fields[0] : null;
            var secondary = fields.Length > 1 ? fields[1] : null;
            var normalized = MeetingCallerFormatter.NormalizeParty(primary, secondary);
            if (normalized is not null)
            {
                parties.Add(normalized);
            }
        }

        return NormalizePartyArray(parties);
    }

    private async Task<GoogleVoiceCallerReading> RunBoundedOverrideProbeAsync(
        Func<CancellationToken, Task<GoogleVoiceCallerReading>> probeOverride,
        CancellationToken cancellationToken)
    {
        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budgetCts.CancelAfter(_internalBudget);
        var budgetToken = budgetCts.Token;

        var innerTask = Task.Run(async () =>
        {
            try
            {
                var result = await probeOverride(budgetToken).ConfigureAwait(false);
                return result ?? GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.Unreadable);
            }
            catch (OperationCanceledException) when (budgetToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.TimedOut);
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
            {
                return GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.Unreadable);
            }
            finally
            {
                Interlocked.Exchange(ref _readInFlight, 0);
            }
        }, CancellationToken.None);

        try
        {
            return await innerTask.WaitAsync(_externalTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.TimedOut);
        }
        catch (OperationCanceledException)
        {
            return GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.Unreadable);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            return GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.Unreadable);
        }
    }

    private async Task<GoogleVoiceCallerReading> RunBoundedLiveStaProbeAsync(CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<GoogleVoiceCallerReading>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budgetCts.CancelAfter(_internalBudget);
        var budgetToken = budgetCts.Token;

        var thread = new Thread(() =>
        {
            try
            {
                tcs.TrySetResult(InspectLiveBrowserWindowsOnSta(_internalBudget, budgetToken));
            }
            catch (OperationCanceledException)
            {
                tcs.TrySetResult(GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.TimedOut));
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
            {
                tcs.TrySetResult(GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.Unreadable));
            }
            finally
            {
                Interlocked.Exchange(ref _readInFlight, 0);
            }
        })
        {
            IsBackground = true,
            Name = "EnviousWispr-GoogleVoiceCallerReader",
        };

        if (OperatingSystem.IsWindows())
        {
            thread.SetApartmentState(ApartmentState.STA);
        }

        try
        {
            thread.Start();
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            Interlocked.Exchange(ref _readInFlight, 0);
            return GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.Unreadable);
        }

        try
        {
            return await tcs.Task.WaitAsync(_externalTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.TimedOut);
        }
        catch (OperationCanceledException)
        {
            return GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.Unreadable);
        }
    }

    private static GoogleVoiceCallerReading InspectLiveBrowserWindowsOnSta(
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        var candidates = EnumerateCandidateBrowserWindows();
        if (candidates.Count == 0)
        {
            return GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.NoActiveCall);
        }

        var deadlineTicks = Stopwatch.GetTimestamp() + (long)(budget.TotalSeconds * Stopwatch.Frequency);
        var confirmedDocuments = new List<GoogleVoiceUiNode>(candidates.Count);

        foreach (var candidate in candidates)
        {
            if (cancellationToken.IsCancellationRequested || Stopwatch.GetTimestamp() >= deadlineTicks)
            {
                return GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.TimedOut);
            }

            if (NativeMethods.IsHungAppWindow(candidate.Hwnd))
            {
                continue;
            }

            var extractedDocs = TryCaptureGoogleVoiceDocuments(candidate, deadlineTicks, cancellationToken);
            if (extractedDocs.TimedOut)
            {
                return GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.TimedOut);
            }

            foreach (var doc in extractedDocs.Documents)
            {
                confirmedDocuments.Add(doc);
                if (confirmedDocuments.Count > 1)
                {
                    return GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.AmbiguousMultiplePages);
                }
            }
        }

        return ParseWindowSnapshots(confirmedDocuments);
    }

    private static (bool TimedOut, List<GoogleVoiceUiNode> Documents) TryCaptureGoogleVoiceDocuments(
        BrowserWindowCandidate candidate,
        long deadlineTicks,
        CancellationToken cancellationToken)
    {
        AutomationElement? root;
        try
        {
            root = AutomationElement.FromHandle(candidate.Hwnd);
        }
        catch (Exception exception) when (exception is ElementNotAvailableException or InvalidOperationException or COMException or UnauthorizedAccessException)
        {
            return (false, []);
        }

        if (root is null)
        {
            return (false, []);
        }

        string? addressBarUrl = null;
        var matchedDocuments = new List<AutomationElement>(1);
        var fallbackDocuments = new List<AutomationElement>(1);
        var walker = TreeWalker.ControlViewWalker;
        var queue = new Queue<(AutomationElement Element, int Depth)>();
        queue.Enqueue((root, 0));
        var visited = 0;

        while (queue.Count > 0 && visited < MaxChromeUiaNodes)
        {
            if (cancellationToken.IsCancellationRequested ||
                ((visited & 15) == 0 && Stopwatch.GetTimestamp() >= deadlineTicks))
            {
                return (true, []);
            }

            var (current, depth) = queue.Dequeue();
            visited++;

            try
            {
                var props = current.Current;
                var controlType = props.ControlType;

                if (controlType == ControlType.Edit && IsAddressBarEditControl(props))
                {
                    addressBarUrl ??= TryReadValuePatternUrl(current);
                    continue;
                }

                if (controlType == ControlType.Document)
                {
                    var docUrl = TryReadValuePatternUrl(current);
                    var resolvedUrl = docUrl ?? addressBarUrl;
                    var browserMatch = CallAppCatalog.ClassifyBrowserWindow(
                        new OpenWindowInfo(candidate.ProcessId, candidate.ProcessName, candidate.Title, resolvedUrl));
                    if (string.Equals(browserMatch?.AppName, "Google Voice", StringComparison.Ordinal))
                    {
                        if (resolvedUrl is not null)
                        {
                            matchedDocuments.Add(current);
                        }
                        else
                        {
                            fallbackDocuments.Add(current);
                        }
                    }

                    // Do not traverse inside browser web content during the chrome pass.
                    continue;
                }

                if (depth >= MaxChromeUiaDepth)
                {
                    continue;
                }

                var child = walker.GetFirstChild(current);
                while (child is not null && visited + queue.Count < MaxChromeUiaNodes)
                {
                    queue.Enqueue((child, depth + 1));
                    child = walker.GetNextSibling(child);
                }
            }
            catch (Exception exception) when (exception is ElementNotAvailableException or InvalidOperationException or COMException or UnauthorizedAccessException or NotSupportedException)
            {
            }
        }

        var targets = matchedDocuments.Count > 0 ? matchedDocuments : fallbackDocuments;
        if (targets.Count == 0)
        {
            return (false, []);
        }

        if (targets.Count > 1)
        {
            return (false, [new GoogleVoiceUiNode("Document"), new GoogleVoiceUiNode("Document")]);
        }

        var snapshot = CaptureDocumentSnapshot(targets[0], deadlineTicks, cancellationToken, out var timedOut);
        if (timedOut)
        {
            return (true, []);
        }

        return snapshot is null
            ? (false, [])
            : (false, [snapshot]);
    }

    private static GoogleVoiceUiNode? CaptureDocumentSnapshot(
        AutomationElement documentElement,
        long deadlineTicks,
        CancellationToken cancellationToken,
        out bool timedOut)
    {
        timedOut = false;
        var visited = 0;
        var walker = TreeWalker.ControlViewWalker;
        return CaptureNodeRecursive(documentElement, depth: 0, ref visited, walker, deadlineTicks, cancellationToken, ref timedOut);
    }

    private static GoogleVoiceUiNode? CaptureNodeRecursive(
        AutomationElement element,
        int depth,
        ref int visited,
        TreeWalker walker,
        long deadlineTicks,
        CancellationToken cancellationToken,
        ref bool timedOut)
    {
        if (timedOut || visited >= MaxPanelUiaNodes || depth > MaxPanelUiaDepth)
        {
            return null;
        }

        if (cancellationToken.IsCancellationRequested ||
            ((visited & 15) == 0 && Stopwatch.GetTimestamp() >= deadlineTicks))
        {
            timedOut = true;
            return null;
        }

        visited++;

        string role;
        string? name;
        string? className;
        string? automationId;
        try
        {
            var props = element.Current;
            role = ResolveSnapshotRole(props);
            name = props.Name;
            className = props.ClassName;
            automationId = props.AutomationId;
        }
        catch (Exception exception) when (exception is ElementNotAvailableException or InvalidOperationException or COMException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }

        var children = depth < MaxPanelUiaDepth
            ? CaptureChildren(element, depth, ref visited, walker, deadlineTicks, cancellationToken, ref timedOut)
            : Array.Empty<GoogleVoiceUiNode>();

        return new GoogleVoiceUiNode(role, name, className, automationId, children);
    }

    private static GoogleVoiceUiNode[] CaptureChildren(
        AutomationElement parent,
        int parentDepth,
        ref int visited,
        TreeWalker walker,
        long deadlineTicks,
        CancellationToken cancellationToken,
        ref bool timedOut)
    {
        var list = new List<GoogleVoiceUiNode>();
        try
        {
            var child = walker.GetFirstChild(parent);
            while (child is not null && visited < MaxPanelUiaNodes && !timedOut)
            {
                var captured = CaptureNodeRecursive(
                    child,
                    parentDepth + 1,
                    ref visited,
                    walker,
                    deadlineTicks,
                    cancellationToken,
                    ref timedOut);
                if (captured is not null)
                {
                    list.Add(captured);
                }

                child = walker.GetNextSibling(child);
            }
        }
        catch (Exception exception) when (exception is ElementNotAvailableException or InvalidOperationException or COMException or UnauthorizedAccessException or NotSupportedException)
        {
        }

        return list.Count == 0 ? Array.Empty<GoogleVoiceUiNode>() : list.ToArray();
    }

    private static string ResolveSnapshotRole(AutomationElement.AutomationElementInformation props)
    {
        var localized = props.LocalizedControlType ?? string.Empty;
        if (localized.Contains("heading", StringComparison.OrdinalIgnoreCase))
        {
            return "Heading";
        }

        var controlType = props.ControlType;
        if (controlType == ControlType.Document)
        {
            return "Document";
        }

        if (controlType == ControlType.Button || controlType == ControlType.CheckBox)
        {
            return "Button";
        }

        if (controlType == ControlType.Text)
        {
            return "Text";
        }

        if (controlType == ControlType.Header || controlType == ControlType.HeaderItem)
        {
            return "Heading";
        }

        if (controlType == ControlType.Group || controlType == ControlType.Pane || controlType == ControlType.Custom)
        {
            return "Group";
        }

        return controlType?.ProgrammaticName ?? "Custom";
    }

    private static List<GoogleVoiceUiNode> FindTopLevelActiveCallNodes(GoogleVoiceUiNode root)
    {
        var results = new List<GoogleVoiceUiNode>();
        var queue = new Queue<GoogleVoiceUiNode>();
        queue.Enqueue(root);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (HasClassToken(current.ClassTokens, "active-call"))
            {
                results.Add(current);
                continue;
            }

            if (current.Children is null)
            {
                continue;
            }

            foreach (var child in current.Children)
            {
                queue.Enqueue(child);
            }
        }

        return results;
    }

    private static GoogleVoiceCallerReading ParseClassBasedPanels(List<GoogleVoiceUiNode> activeCallPanels)
    {
        if (activeCallPanels.Count > 1)
        {
            var mergedParties = new List<MeetingCallParty>(activeCallPanels.Count);
            foreach (var panel in activeCallPanels)
            {
                foreach (var party in ExtractPartiesFromClassPanel(panel, out _))
                {
                    mergedParties.Add(party);
                }
            }

            return new GoogleVoiceCallerReading(
                GoogleVoiceCallerReadStatus.Ok,
                MeetingCallerFormatter.NormalizeParties(mergedParties),
                IsMergedCall: true);
        }

        var singleParties = ExtractPartiesFromClassPanel(activeCallPanels[0], out var explicitMergedMarker);
        if (singleParties.Length == 0 && !explicitMergedMarker)
        {
            return GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.NoActiveCall);
        }

        return new GoogleVoiceCallerReading(
            GoogleVoiceCallerReadStatus.Ok,
            singleParties,
            IsMergedCall: explicitMergedMarker || singleParties.Length > 1);
    }

    private static MeetingCallParty[] ExtractPartiesFromClassPanel(
        GoogleVoiceUiNode panel,
        out bool explicitMergedMarker)
    {
        explicitMergedMarker = false;
        var headings = new List<string>();
        var hiddenLabels = new List<string>();
        var subtitles = new List<string>();
        var seenHeadings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenHidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenSubtitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var stack = new Stack<GoogleVoiceUiNode>();
        stack.Push(panel);

        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (IsIgnoredStatusSubtree(node))
            {
                continue;
            }

            var cleaned = MeetingCallerFormatter.CleanLabel(node.Name);
            if (cleaned is not null && IsMergedIndicatorText(cleaned))
            {
                explicitMergedMarker = true;
            }

            if (!IsButtonNode(node) && cleaned is not null && !IsIgnoredUiLabel(cleaned))
            {
                if (HasClassToken(node.ClassTokens, "remote-display-subtitle"))
                {
                    if (seenSubtitles.Add(cleaned))
                    {
                        subtitles.Add(cleaned);
                    }
                }
                else if (IsHeadingNode(node))
                {
                    if (seenHeadings.Add(cleaned))
                    {
                        headings.Add(cleaned);
                    }
                }
                else if (HasClassToken(node.ClassTokens, "cdk-visually-hidden"))
                {
                    if (seenHidden.Add(cleaned))
                    {
                        hiddenLabels.Add(cleaned);
                    }
                }
            }

            if (node.Children is null)
            {
                continue;
            }

            for (var i = node.Children.Count - 1; i >= 0; i--)
            {
                stack.Push(node.Children[i]);
            }
        }

        var primaryLabels = headings.Count > 0 ? headings : hiddenLabels;
        if (primaryLabels.Count == 0)
        {
            if (subtitles.Count == 1)
            {
                var subtitleParty = MeetingCallerFormatter.NormalizeParty(subtitles[0], null);
                return subtitleParty is null ? Array.Empty<MeetingCallParty>() : new[] { subtitleParty };
            }

            if (subtitles.Count > 1)
            {
                var subtitleParties = new List<MeetingCallParty>(subtitles.Count);
                foreach (var sub in subtitles)
                {
                    var p = MeetingCallerFormatter.NormalizeParty(sub, null);
                    if (p is not null)
                    {
                        subtitleParties.Add(p);
                    }
                }

                return NormalizePartyArray(subtitleParties);
            }

            return Array.Empty<MeetingCallParty>();
        }

        if (primaryLabels.Count == 1)
        {
            var subtitle = subtitles.Count == 1 ? subtitles[0] : null;
            var party = MeetingCallerFormatter.NormalizeParty(primaryLabels[0], subtitle);
            return party is null ? Array.Empty<MeetingCallParty>() : new[] { party };
        }

        var parties = new List<MeetingCallParty>(primaryLabels.Count);
        foreach (var label in primaryLabels)
        {
            var party = MeetingCallerFormatter.NormalizeParty(label, null);
            if (party is not null)
            {
                parties.Add(party);
            }
        }

        return NormalizePartyArray(parties);
    }

    private static GoogleVoiceCallerReading ParseStructuralActivePanel(GoogleVoiceUiNode documentRoot)
    {
        var hangupButtons = 0;
        var hasOngoingMarker = false;
        var hasMergedMarker = false;
        var candidateContainer = FindBestActiveCallContainer(
            documentRoot,
            out hangupButtons,
            out hasOngoingMarker,
            out hasMergedMarker);

        if (hangupButtons == 0 && !hasOngoingMarker)
        {
            return GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.NoActiveCall);
        }

        var searchRoot = candidateContainer ?? documentRoot;
        var headingCandidates = new List<string>();
        var textCandidates = new List<string>();
        var seenHeadings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenTexts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        CollectStructuralLabels(
            searchRoot,
            headingCandidates,
            seenHeadings,
            textCandidates,
            seenTexts);

        var labels = CombineStructuralCandidates(headingCandidates, textCandidates);
        var isMerged = hasMergedMarker || hangupButtons > 1;

        if (labels.Count == 0)
        {
            return isMerged
                ? new GoogleVoiceCallerReading(GoogleVoiceCallerReadStatus.Ok, Array.Empty<MeetingCallParty>(), IsMergedCall: true)
                : GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.NoActiveCall);
        }

        var parties = PairStructuralLabels(labels);
        if (parties.Length == 0)
        {
            return isMerged
                ? new GoogleVoiceCallerReading(GoogleVoiceCallerReadStatus.Ok, Array.Empty<MeetingCallParty>(), IsMergedCall: true)
                : GoogleVoiceCallerReading.Empty(GoogleVoiceCallerReadStatus.NoActiveCall);
        }

        return new GoogleVoiceCallerReading(
            GoogleVoiceCallerReadStatus.Ok,
            parties,
            IsMergedCall: isMerged || parties.Length > 1);
    }

    private static GoogleVoiceUiNode? FindBestActiveCallContainer(
        GoogleVoiceUiNode node,
        out int hangupButtons,
        out bool hasOngoingMarker,
        out bool hasMergedMarker)
    {
        hangupButtons = 0;
        hasOngoingMarker = false;
        hasMergedMarker = false;

        var selfHangup = IsHangupButton(node) ? 1 : 0;
        var cleaned = MeetingCallerFormatter.CleanLabel(node.Name);
        var selfOngoing = cleaned is not null && string.Equals(cleaned, "Ongoing call", StringComparison.OrdinalIgnoreCase);
        var selfMerged = cleaned is not null && IsMergedIndicatorText(cleaned);

        hangupButtons = selfHangup;
        hasOngoingMarker = selfOngoing;
        hasMergedMarker = selfMerged;

        if (node.Children is null || node.Children.Count == 0)
        {
            return null;
        }

        GoogleVoiceUiNode? tightestMatch = null;
        var childWithEvidence = 0;

        foreach (var child in node.Children)
        {
            var childBest = FindBestActiveCallContainer(
                child,
                out var cHangup,
                out var cOngoing,
                out var cMerged);
            hangupButtons += cHangup;
            hasOngoingMarker |= cOngoing;
            hasMergedMarker |= cMerged;

            if (cHangup > 0 || cOngoing)
            {
                childWithEvidence++;
                tightestMatch = childBest ?? child;
            }
        }

        if (childWithEvidence == 1 && selfHangup == 0 && !selfOngoing)
        {
            return tightestMatch;
        }

        if (hangupButtons > 0 || hasOngoingMarker)
        {
            return node;
        }

        return null;
    }

    private static void CollectStructuralLabels(
        GoogleVoiceUiNode node,
        List<string> headingCandidates,
        HashSet<string> seenHeadings,
        List<string> textCandidates,
        HashSet<string> seenTexts)
    {
        if (IsIgnoredStatusSubtree(node) || IsButtonNode(node))
        {
            return;
        }

        var cleaned = MeetingCallerFormatter.CleanLabel(node.Name);
        if (cleaned is not null && !IsIgnoredUiLabel(cleaned))
        {
            if (IsHeadingNode(node))
            {
                if (seenHeadings.Add(cleaned))
                {
                    headingCandidates.Add(cleaned);
                }
            }
            else if (IsTextNode(node))
            {
                if (seenTexts.Add(cleaned))
                {
                    textCandidates.Add(cleaned);
                }
            }
        }

        if (node.Children is null)
        {
            return;
        }

        foreach (var child in node.Children)
        {
            CollectStructuralLabels(child, headingCandidates, seenHeadings, textCandidates, seenTexts);
        }
    }

    private static List<string> CombineStructuralCandidates(
        List<string> headingCandidates,
        List<string> textCandidates)
    {
        var combined = new List<string>(headingCandidates.Count + textCandidates.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var h in headingCandidates)
        {
            if (seen.Add(h))
            {
                combined.Add(h);
            }
        }

        foreach (var t in textCandidates)
        {
            if (seen.Add(t))
            {
                combined.Add(t);
            }
        }

        return combined;
    }

    private static MeetingCallParty[] PairStructuralLabels(List<string> labels)
    {
        if (labels.Count == 0)
        {
            return Array.Empty<MeetingCallParty>();
        }

        if (labels.Count == 1)
        {
            var single = MeetingCallerFormatter.NormalizeParty(labels[0], null);
            return single is null ? Array.Empty<MeetingCallParty>() : new[] { single };
        }

        if (labels.Count == 2)
        {
            var firstIsPhone = MeetingCallerFormatter.LooksLikePhoneNumber(labels[0]);
            var secondIsPhone = MeetingCallerFormatter.LooksLikePhoneNumber(labels[1]);
            if (firstIsPhone != secondIsPhone)
            {
                var paired = MeetingCallerFormatter.NormalizeParty(labels[0], labels[1]);
                return paired is null ? Array.Empty<MeetingCallParty>() : new[] { paired };
            }
        }

        var parties = new List<MeetingCallParty>(labels.Count);
        var index = 0;
        while (index < labels.Count)
        {
            var current = labels[index];
            var currentIsPhone = MeetingCallerFormatter.LooksLikePhoneNumber(current);
            if (!currentIsPhone &&
                index + 1 < labels.Count &&
                MeetingCallerFormatter.LooksLikePhoneNumber(labels[index + 1]))
            {
                var paired = MeetingCallerFormatter.NormalizeParty(current, labels[index + 1]);
                if (paired is not null)
                {
                    parties.Add(paired);
                }

                index += 2;
                continue;
            }

            var single = MeetingCallerFormatter.NormalizeParty(current, null);
            if (single is not null)
            {
                parties.Add(single);
            }

            index++;
        }

        return NormalizePartyArray(parties);
    }

    private static MeetingCallParty[] NormalizePartyArray(IEnumerable<MeetingCallParty> parties)
    {
        var normalized = MeetingCallerFormatter.NormalizeParties(parties);
        return normalized is MeetingCallParty[] array ? array : normalized.ToArray();
    }

    private static bool IsIgnoredStatusSubtree(GoogleVoiceUiNode node) =>
        HasClassToken(node.ClassTokens, "status") ||
        HasClassToken(node.ClassTokens, "timer") ||
        string.Equals(node.RoleOrControlType, "Timer", StringComparison.OrdinalIgnoreCase);

    private static bool IsHeadingNode(GoogleVoiceUiNode node) =>
        node.RoleOrControlType.Contains("Heading", StringComparison.OrdinalIgnoreCase) ||
        node.RoleOrControlType.Contains("Header", StringComparison.OrdinalIgnoreCase);

    private static bool IsButtonNode(GoogleVoiceUiNode node) =>
        node.RoleOrControlType.Contains("Button", StringComparison.OrdinalIgnoreCase) ||
        node.RoleOrControlType.Contains("CheckBox", StringComparison.OrdinalIgnoreCase);

    private static bool IsTextNode(GoogleVoiceUiNode node) =>
        node.RoleOrControlType.Contains("Text", StringComparison.OrdinalIgnoreCase) ||
        HasClassToken(node.ClassTokens, "remote-display-subtitle") ||
        HasClassToken(node.ClassTokens, "cdk-visually-hidden");

    private static bool IsHangupButton(GoogleVoiceUiNode node)
    {
        if (!IsButtonNode(node))
        {
            return false;
        }

        var cleaned = MeetingCallerFormatter.CleanLabel(node.Name);
        return cleaned is not null &&
               (string.Equals(cleaned, "Hang up", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cleaned, "End call", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsMergedIndicatorText(string cleaned) =>
        string.Equals(cleaned, "Conference call", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(cleaned, "Group call", StringComparison.OrdinalIgnoreCase);

    private static bool IsIgnoredUiLabel(string cleaned)
    {
        if (IsCallDurationText(cleaned))
        {
            return true;
        }

        foreach (var label in IgnoredControlLabels)
        {
            if (string.Equals(cleaned, label, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsCallDurationText(string text)
    {
        var colonCount = 0;
        var digitCount = 0;
        foreach (var ch in text)
        {
            if (ch == ':')
            {
                colonCount++;
            }
            else if (char.IsAsciiDigit(ch))
            {
                digitCount++;
            }
            else
            {
                return false;
            }
        }

        return colonCount is 1 or 2 && digitCount >= 3;
    }

    private static bool HasClassToken(string? classTokens, string expectedToken)
    {
        if (string.IsNullOrWhiteSpace(classTokens))
        {
            return false;
        }

        var tokens = classTokens.Split(ClassTokenSeparators, StringSplitOptions.RemoveEmptyEntries);
        foreach (var token in tokens)
        {
            if (string.Equals(token, expectedToken, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? TryReadValuePatternUrl(AutomationElement element)
    {
        try
        {
            if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var patternObj) &&
                patternObj is ValuePattern valuePattern)
            {
                return WindowsVisibleWindowSource.TryNormalizeAddressBarText(valuePattern.Current.Value);
            }
        }
        catch (Exception exception) when (exception is ElementNotAvailableException or InvalidOperationException or COMException or UnauthorizedAccessException or NotSupportedException)
        {
        }

        return null;
    }

    private static bool IsAddressBarEditControl(AutomationElement.AutomationElementInformation props)
    {
        var className = props.ClassName ?? string.Empty;
        if (className.EndsWith(WindowsBrowserAddressBarDetector.ChromiumOmniboxClassSuffix, StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(props.AutomationId, "urlbar-input", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var name = props.Name ?? string.Empty;
        return name.Contains("address", StringComparison.OrdinalIgnoreCase) &&
               !name.Contains("email", StringComparison.OrdinalIgnoreCase);
    }

    private static List<BrowserWindowCandidate> EnumerateCandidateBrowserWindows()
    {
        var results = new List<BrowserWindowCandidate>();
        var processNames = new Dictionary<int, string>();

        NativeMethods.EnumWindows((hwnd, lParam) =>
        {
            if (!NativeMethods.IsWindowVisible(hwnd))
            {
                return true;
            }

            _ = lParam;
            _ = NativeMethods.GetWindowThreadProcessId(hwnd, out var rawPid);
            if (rawPid == 0)
            {
                return true;
            }

            var pid = unchecked((int)rawPid);
            var processName = ResolveProcessName(pid, processNames);
            if (CallAppCatalog.ClassifyProcess(processName, out _) != CallAppRole.Browser)
            {
                return true;
            }

            var titleLength = NativeMethods.GetWindowTextLengthW(hwnd);
            var title = string.Empty;
            if (titleLength > 0)
            {
                var buffer = new char[titleLength + 1];
                var copied = NativeMethods.GetWindowTextW(hwnd, buffer, buffer.Length);
                if (copied > 0)
                {
                    title = new string(buffer, 0, copied);
                }
            }

            results.Add(new BrowserWindowCandidate(hwnd, pid, processName, title));
            return true;
        }, IntPtr.Zero);

        return results;
    }

    private static string ResolveProcessName(int processId, Dictionary<int, string> cache)
    {
        if (cache.TryGetValue(processId, out var existing))
        {
            return existing;
        }

        try
        {
            using var process = Process.GetProcessById(processId);
            var name = process.ProcessName ?? string.Empty;
            cache[processId] = name;
            return name;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            cache[processId] = string.Empty;
            return string.Empty;
        }
    }

    private static TimeSpan ClampBudget(TimeSpan requested, TimeSpan maxAllowed)
    {
        if (requested <= TimeSpan.Zero)
        {
            return TimeSpan.FromMilliseconds(10);
        }

        return requested > maxAllowed ? maxAllowed : requested;
    }

    private sealed record BrowserWindowCandidate(
        IntPtr Hwnd,
        int ProcessId,
        string ProcessName,
        string Title);

    private static class NativeMethods
    {
        public delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindowVisible(IntPtr hwnd);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("user32.dll")]
        public static extern int GetWindowTextLengthW(IntPtr hwnd);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowTextW(IntPtr hwnd, [Out] char[] lpString, int nMaxCount);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint lpdwProcessId);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsHungAppWindow(IntPtr hwnd);
    }
}
