using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Input;

namespace EnviousWispr.Services.Input;

internal static partial class WindowsTextDeliveryPolicy
{
    internal static PasteArrivalStatus EvaluateArrival(
        string insertedText,
        string? observedLeft,
        string? observedValue,
        string? previousLeft,
        string? previousValue = null)
    {
        // A take that is only pictures would compare as nothing, so it is compared as written. Drawn as a picture it
        // cannot be matched at all, which is "can't tell" rather than "not there".
        var picturesOnly = ComparableArrivalText(insertedText).Trim().Length == 0;
        if (picturesOnly && (observedLeft ?? observedValue)?.Contains('\uFFFC') == true)
        {
            return PasteArrivalStatus.Unreadable;
        }

        Func<string, string> comparable = picturesOnly ? NormalizeArrivalText : ComparableArrivalText;
        var normalizedExpected = comparable(insertedText).Trim();
        if (string.IsNullOrEmpty(normalizedExpected))
        {
            return PasteArrivalStatus.Unreadable;
        }

        if (observedLeft is null && observedValue is null)
        {
            return PasteArrivalStatus.Unreadable;
        }

        if (observedLeft is not null)
        {
            if (previousLeft is null && previousValue is null)
            {
                return PasteArrivalStatus.Unreadable;
            }

            var normalizedLeft = comparable(observedLeft).TrimEnd();
            if (previousLeft is not null)
            {
                var normalizedPreviousLeft = comparable(previousLeft).TrimEnd();
                var previousAlreadyEndedWithExpected = !string.IsNullOrEmpty(normalizedPreviousLeft) &&
                    normalizedPreviousLeft.EndsWith(normalizedExpected, StringComparison.Ordinal);
                if (normalizedLeft.EndsWith(normalizedExpected, StringComparison.Ordinal) &&
                    (!previousAlreadyEndedWithExpected ||
                     normalizedLeft.Length >= normalizedPreviousLeft.Length + normalizedExpected.Length))
                {
                    return PasteArrivalStatus.Confirmed;
                }
            }
            else if (previousValue is not null)
            {
                var normalizedPrevValue = comparable(previousValue).TrimEnd();
                if (normalizedLeft.EndsWith(normalizedExpected, StringComparison.Ordinal) &&
                    CountOccurrences(normalizedLeft, normalizedExpected) > CountOccurrences(normalizedPrevValue, normalizedExpected))
                {
                    return PasteArrivalStatus.Confirmed;
                }
            }

            return PasteArrivalStatus.NotObserved;
        }

        // ValuePattern-only controls have no TextPattern caret, so compare against a pre-paste value
        // baseline rather than confirming stale text that was already in the box before the paste.
        if (previousValue is null)
        {
            return PasteArrivalStatus.Unreadable;
        }

        var normalizedValue = comparable(observedValue!).TrimEnd();
        var normalizedPreviousValue = comparable(previousValue).TrimEnd();
        return CountOccurrences(normalizedValue, normalizedExpected) > CountOccurrences(normalizedPreviousValue, normalizedExpected)
            ? PasteArrivalStatus.Confirmed
            : PasteArrivalStatus.NotObserved;
    }

    /// <summary>The read after a paste whose target took no text (a list entry, a button), so there is no "before".</summary>
    /// <remarks>
    /// Still on such a thing: nothing can have arrived, and the words are kept. Moved to a field: some programs send
    /// that Ctrl+V on to their own message box. Ref: #713.
    /// </remarks>
    internal static PasteArrivalStatus EvaluateArrivalFromNoText(
        string insertedText,
        bool stillTakesNoText,
        string? observedLeft,
        string? observedValue)
    {
        if (stillTakesNoText)
        {
            return PasteArrivalStatus.NotObserved;
        }

        var expected = ComparableArrivalText(insertedText).Trim();
        var observed = observedLeft ?? observedValue;
        return expected.Length > 0 && observed is not null &&
            ComparableArrivalText(observed).TrimEnd().EndsWith(expected, StringComparison.Ordinal)
                ? PasteArrivalStatus.Confirmed
                : PasteArrivalStatus.Unreadable;
    }

    // WHAT A PROGRAM REDRAWS IS NOT A DIFFERENCE (#713): a chat turns "- " into a bullet and an emoji into a
    // picture, and breaks the line around it. Both sides of the arrival compare are read this way.
    private static string ComparableArrivalText(string value)
    {
        var unmarked = ListMark().Replace(NormalizeArrivalText(value), string.Empty);
        var builder = new StringBuilder(unmarked.Length);
        foreach (var rune in unmarked.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune))
            {
                if (builder.Length == 0 || builder[^1] != ' ')
                {
                    builder.Append(' ');
                }
            }
            else if (!IsPicture(rune))
            {
                builder.Append(rune.ToString());
            }
        }

        return builder.ToString();
    }

    // Emoji and the placeholder for a picture, with the marks that only dress them up.
    private static bool IsPicture(Rune rune) =>
        Rune.GetUnicodeCategory(rune) == UnicodeCategory.OtherSymbol ||
        rune.Value is (>= 0x1F3FB and <= 0x1F3FF) or 0xFE0F or 0x20E3;

    [GeneratedRegex(@"^[ \t]*(?:[-*\u2022\u25E6\u25AA\u2023]|\d{1,3}[.)])[ \t]+", RegexOptions.Multiline, matchTimeoutMilliseconds: 100)]
    private static partial Regex ListMark();

    private static int CountOccurrences(string haystack, string needle)
    {
        if (string.IsNullOrEmpty(needle) || string.IsNullOrEmpty(haystack))
        {
            return 0;
        }

        var count = 0;
        var index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }

    internal static string NormalizeArrivalText(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var normalized = value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var hasFormatChars = false;
        foreach (var rune in normalized.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format)
            {
                hasFormatChars = true;
                break;
            }
        }

        if (!hasFormatChars)
        {
            return normalized;
        }

        var builder = new StringBuilder(normalized.Length);
        foreach (var rune in normalized.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) != UnicodeCategory.Format)
            {
                builder.Append(rune.ToString());
            }
        }

        return builder.ToString();
    }

    internal static PasteKeystrokeKind ResolveCommitKeystroke(
        CaretContext context,
        WindowsPasteRule commitRule)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(commitRule);
        return context.TargetKind == TextTargetKind.Terminal
            ? PasteKeystrokeKind.ShiftInsert
            : commitRule.Keystroke;
    }

    internal static TextDeliveryRefusalReason RevalidationRefusal(TargetContextResult current)
    {
        ArgumentNullException.ThrowIfNull(current);
        return current.Status switch
        {
            TargetContextStatus.Elevated => TextDeliveryRefusalReason.ElevatedTarget,
            TargetContextStatus.Protected => TextDeliveryRefusalReason.ProtectedField,
            TargetContextStatus.AccessibilityUnavailable => current.RefusalReason != TextDeliveryRefusalReason.None
                ? current.RefusalReason
                : TextDeliveryRefusalReason.AccessibilityUnavailable,
            _ => TextDeliveryRefusalReason.TargetChanged,
        };
    }

    internal static TextDeliveryRefusalReason GuardedPreflight(Func<TextDeliveryRefusalReason> preflight)
    {
        ArgumentNullException.ThrowIfNull(preflight);
        try
        {
            return preflight();
        }
        catch (AutomationRefusalException)
        {
            return TextDeliveryRefusalReason.AccessibilityUnavailable;
        }
    }

    internal static bool ShouldCheckCaretTextUnchanged(
        CaretContext expected,
        bool candidateDeletesDictatedText)
    {
        ArgumentNullException.ThrowIfNull(expected);
        // Honest editable targets always revalidate caret text so mid-commit cursor moves fail closed;
        // screen-derived terminals allow non-deleting insertions to tolerate UIA cell-grid redraws.
        return !expected.IsScreenDerived || candidateDeletesDictatedText;
    }

    internal static bool CaretUnchanged(
        CaretContext expected,
        CaretContext actual,
        bool checkCaretTextUnchanged = true) =>
        expected.Target == actual.Target &&
        string.Equals(expected.FocusedElementId, actual.FocusedElementId, StringComparison.Ordinal) &&
        expected.TargetKind == actual.TargetKind &&
        !(expected.StaysOnLine && actual.CaretStartsLine) &&
        // A first read that ran out of time saw no text, so its empty text is no witness of a change (#713).
        (expected.TextUnread || (
            expected.HasTextContext == actual.HasTextContext &&
            expected.IsScreenDerived == actual.IsScreenDerived &&
            expected.IsUrlBarField == actual.IsUrlBarField &&
            string.Equals(expected.Left, actual.Left, StringComparison.Ordinal) &&
            string.Equals(expected.Selection, actual.Selection, StringComparison.Ordinal) &&
            (!checkCaretTextUnchanged || (
                expected.LeftReachedDocumentStart == actual.LeftReachedDocumentStart &&
                expected.RightReachedDocumentEnd == actual.RightReachedDocumentEnd &&
                string.Equals(expected.Right, actual.Right, StringComparison.Ordinal)))));

    internal static bool IsChromiumWindowClass(string? className) =>
        !string.IsNullOrWhiteSpace(className) &&
        className.StartsWith("Chrome_WidgetWin_", StringComparison.Ordinal);

    internal static bool ShouldRetryColdChromiumFocus(WindowsTextTargetAdapter.FocusedElementFacts? focus) =>
        focus is not null &&
        !focus.HasKeyboardFocus &&
        IsChromiumWindowClass(focus.ClassName);

    internal static bool ShouldRetryColdChromiumFocus(
        WindowsTextTargetAdapter.FocusedElementFacts? focus,
        string? targetWindowClassName)
    {
        if (focus is null)
        {
            return IsChromiumWindowClass(targetWindowClassName);
        }

        return !focus.HasKeyboardFocus &&
            (IsChromiumWindowClass(focus.ClassName) || IsChromiumWindowClass(targetWindowClassName));
    }

    internal static TextDeliveryRefusalReason CompatibilityRefusal(
        TextTargetKind targetKind,
        string text) => targetKind switch
    {
        TextTargetKind.Terminal when text.IndexOfAny(['\r', '\n']) >= 0 =>
            TextDeliveryRefusalReason.UnsafeMultilineTarget,
        TextTargetKind.Game => TextDeliveryRefusalReason.UnsupportedTarget,
        _ => TextDeliveryRefusalReason.None,
    };

    /// <summary>
    /// The ends of a take where a line break may be written into the focused box (#770). Not where it would run a
    /// command: a terminal, one inside another program's window (known by its box), or a program that shows no sign
    /// of its terminal. Not in a spreadsheet, where it moves cells. Not in a classic or rich edit box that holds one
    /// line or whose style was not read. A WPF or WinUI text box does not say whether it takes lines: a one-line one
    /// drops the whole take for a break at the start, and only that one.
    /// </summary>
    internal static TextEdges KeptEdgeBreaks(
        TextTargetKind targetKind,
        string? processName,
        WindowsTextTargetAdapter.FocusedElementFacts focus,
        bool? multilineBox,
        string? systemClassName = null)
    {
        ArgumentNullException.ThrowIfNull(focus);
        if (IsTerminal(targetKind, focus) ||
            WindowsPastePolicy.TakesNoEdgeBreak(processName) ||
            (IsClassicEditClass(focus.ClassName) || IsClassicEditClass(systemClassName) || IsRichEditClass(focus.ClassName)) &&
            multilineBox != true)
        {
            return TextEdges.None;
        }

        return focus.IsControlEdit && focus.FrameworkId is "WPF" or "XAML" ? TextEdges.End : TextEdges.Both;
    }

    /// <summary>
    /// How the focused box takes a line break (#786). Only a box whose own style was read is told apart: a classic edit
    /// box of several lines shows a break only as carriage return plus line feed, and a classic or rich one of one line
    /// can lose the words after it. Every other box, and a terminal or a game, gets the take as it is.
    /// </summary>
    internal static LineBreakForm BreakForm(
        TextTargetKind targetKind,
        WindowsTextTargetAdapter.FocusedElementFacts focus,
        bool? multilineBox,
        string? systemClassName)
    {
        ArgumentNullException.ThrowIfNull(focus);
        var classic = IsClassicEditClass(systemClassName);
        if (IsTerminal(targetKind, focus) || multilineBox is not { } severalLines ||
            !classic && !IsRichEditClass(focus.ClassName))
        {
            return LineBreakForm.AsWritten;
        }

        return !severalLines ? LineBreakForm.Space
            : classic ? LineBreakForm.CarriageReturnLineFeed
            : LineBreakForm.AsWritten;
    }

    /// <summary>A terminal or a game, a terminal inside another program's window included (known by its box).</summary>
    private static bool IsTerminal(TextTargetKind targetKind, WindowsTextTargetAdapter.FocusedElementFacts focus) =>
        targetKind is TextTargetKind.Terminal or TextTargetKind.Game ||
        focus.ClassName.Contains("xterm-helper-textarea", StringComparison.Ordinal) ||
        string.Equals(focus.Name, "Terminal input", StringComparison.Ordinal);

    private static bool IsRichEditClass(string className) =>
        className.Contains("RichEdit", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// For a box with no text pattern. One that was asked for its value, gave none and is no edit box shows us no
    /// text at all, as a hand-drawn terminal does: it gets no edge break (#770).
    /// </summary>
    internal static TextEdges KeptWithoutText(TextEdges kept, bool valueAsked, string? value, bool isControlEdit) =>
        valueAsked && value is null && !isControlEdit ? TextEdges.None : kept;

    /// <summary>
    /// The text as a paste carries it. The system's rich edit boxes drop one line break at the end of a paste, so one
    /// more goes with it. Measured on hidden boxes; Notepad's own box keeps every break (#770).
    /// </summary>
    internal static string PasteText(string text, string? className) =>
        text.EndsWith('\n') && className is not null &&
        (className.Contains("RICHEDIT50W", StringComparison.OrdinalIgnoreCase) ||
            className.Contains("RichEdit20W", StringComparison.OrdinalIgnoreCase) &&
                !className.Contains("RichEdit20WPT", StringComparison.OrdinalIgnoreCase)) // the mail program's, unmeasured
            ? text + "\n"
            : text;

    /// <summary>The Win32 edit box itself or its Windows Forms form. Nothing else is assumed to answer its messages.</summary>
    internal static bool IsClassicEditClass(string? className) =>
        string.Equals(className, "Edit", StringComparison.OrdinalIgnoreCase) ||
        (className?.StartsWith("WindowsForms10.Edit.", StringComparison.OrdinalIgnoreCase) ?? false);

    // NEVER A RICH BOX (#792): its value ends with its own paragraph mark, so "value + take" starts the take on a new
    // line, a one-line box gets nothing, and the read back never matches. It takes the paste route.
    internal static bool CanUseDirectValueWrite(
        CaretContext context,
        TextCommitRequest request,
        WindowsPasteRule rule) =>
        !rule.SkipDirectValueWrite &&
        context.TargetKind == TextTargetKind.StandardEdit &&
        !IsRichEditClass(context.ElementClassName ?? string.Empty) &&
        context.SupportsDirectValueWrite &&
        context.DirectValueWriteAtEnd &&
        context.Selection.Length == 0 &&
        request.Text.Text.Length <= request.Options.MaximumDirectValueCharacters;

    internal static bool IsEditableReplacementCandidate(WindowsTextTargetAdapter.FocusedElementFacts focus) =>
        !focus.IsPassword &&
        focus.IsEnabled &&
        focus.IsKeyboardFocusable &&
        (focus.IsControlEdit || focus.IsControlDocument);

    internal static WindowsTextTargetAdapter.FocusEvaluationResult EvaluateFocusedElement(
        TargetWindowId target,
        WindowsTextTargetAdapter.FocusedElementFacts? focus,
        string? win32ChildFocusId,
        bool isExplicitHistoryPaste,
        Func<string?, bool, WindowsPasteRule> resolvePolicy,
        bool allowSameWindowEditableReplacement = true,
        bool? focusProcessMatchesTarget = null,
        uint? ownProcessId = null)
    {
        ArgumentNullException.ThrowIfNull(resolvePolicy);
        if (focus is null)
        {
            return new WindowsTextTargetAdapter.FocusEvaluationResult(
                new TargetContextResult(
                    TargetContextStatus.AccessibilityUnavailable,
                    RefusalReason: TextDeliveryRefusalReason.AccessibilityUnavailable),
                WindowFallbackOnly: false,
                EffectiveFocusId: string.Empty,
                Rule: null);
        }

        // Own-process non-editable guard (mirrors macOS PasteCascadeExecutor nonText check):
        // never send synthetic Ctrl+V into EnviousWispr's own non-editable UI (e.g., buttons);
        // editable self-surfaces (Practice Box TextBox/RichEditBox) keep pasting normally.
        if (ownProcessId is { } selfPid &&
            focus.ProcessId == selfPid &&
            !focus.IsControlEdit &&
            !focus.IsControlDocument)
        {
            return new WindowsTextTargetAdapter.FocusEvaluationResult(
                new TargetContextResult(
                    TargetContextStatus.AccessibilityUnavailable,
                    EmptyContext(target, focus.RuntimeId, TextTargetKind.Unknown),
                    TextDeliveryRefusalReason.UnsupportedTarget),
                WindowFallbackOnly: false,
                EffectiveFocusId: focus.RuntimeId,
                Rule: null);
        }

        var processMatches = focusProcessMatchesTarget ?? (focus.ProcessId == target.ProcessId);
        var hasKeyboard = WindowsWindowIdentity.HasKeyboard(
            focus.HasKeyboardFocus, focus.NativeWindowHandle, win32ChildFocusId);

        if (target.FocusedElementId is null)
        {
            if (!isExplicitHistoryPaste)
            {
                return new WindowsTextTargetAdapter.FocusEvaluationResult(
                    new TargetContextResult(
                        TargetContextStatus.AccessibilityUnavailable,
                        RefusalReason: TextDeliveryRefusalReason.AccessibilityUnavailable),
                    WindowFallbackOnly: false,
                    EffectiveFocusId: string.Empty,
                    Rule: null);
            }

            if (!processMatches)
            {
                return new WindowsTextTargetAdapter.FocusEvaluationResult(
                    new TargetContextResult(
                        TargetContextStatus.AccessibilityUnavailable,
                        RefusalReason: TextDeliveryRefusalReason.AccessibilityUnavailable),
                    WindowFallbackOnly: false,
                    EffectiveFocusId: string.Empty,
                    Rule: null);
            }

            if (focus.IsPassword)
            {
                return new WindowsTextTargetAdapter.FocusEvaluationResult(
                    new TargetContextResult(
                        TargetContextStatus.Protected,
                        EmptyContext(target, string.Empty, TextTargetKind.Unknown),
                        TextDeliveryRefusalReason.ProtectedField),
                    WindowFallbackOnly: false,
                    EffectiveFocusId: string.Empty,
                    Rule: null);
            }

            if (!hasKeyboard)
            {
                return new WindowsTextTargetAdapter.FocusEvaluationResult(
                    new TargetContextResult(
                        TargetContextStatus.TargetChanged,
                        RefusalReason: TextDeliveryRefusalReason.TargetChanged),
                    WindowFallbackOnly: false,
                    EffectiveFocusId: string.Empty,
                    Rule: null);
            }

            var historyRule = resolvePolicy(focus.ClassName, focus.IsControlEdit);
            if (!historyRule.AllowsWindowFallbackWithoutFocusedElement)
            {
                return new WindowsTextTargetAdapter.FocusEvaluationResult(
                    new TargetContextResult(
                        TargetContextStatus.AccessibilityUnavailable,
                        EmptyContext(target, string.Empty, historyRule.TargetKind),
                        TextDeliveryRefusalReason.UnsupportedTarget),
                    WindowFallbackOnly: false,
                    EffectiveFocusId: string.Empty,
                    Rule: null);
            }

            var liveHistoryId = !string.IsNullOrEmpty(focus.RuntimeId)
                ? focus.RuntimeId
                : (win32ChildFocusId ?? string.Empty);
            return new WindowsTextTargetAdapter.FocusEvaluationResult(
                Failure: null,
                WindowFallbackOnly: true,
                EffectiveFocusId: liveHistoryId,
                Rule: historyRule);
        }

        if (target.FocusedElementId.StartsWith(WindowsWindowIdentity.Win32FocusPrefix, StringComparison.Ordinal))
        {
            if (!hasKeyboard)
            {
                return new WindowsTextTargetAdapter.FocusEvaluationResult(
                    new TargetContextResult(
                        TargetContextStatus.TargetChanged,
                        RefusalReason: TextDeliveryRefusalReason.TargetChanged),
                    WindowFallbackOnly: false,
                    EffectiveFocusId: string.Empty,
                    Rule: null);
            }

            if (!processMatches)
            {
                return new WindowsTextTargetAdapter.FocusEvaluationResult(
                    new TargetContextResult(
                        TargetContextStatus.AccessibilityUnavailable,
                        RefusalReason: TextDeliveryRefusalReason.AccessibilityUnavailable),
                    WindowFallbackOnly: false,
                    EffectiveFocusId: string.Empty,
                    Rule: null);
            }

            if (focus.IsPassword)
            {
                var protectedRule = resolvePolicy(focus.ClassName, focus.IsControlEdit);
                var protectedFocusId = !string.IsNullOrEmpty(focus.RuntimeId)
                    ? WindowsWindowIdentity.CombineFocusIdentity(win32ChildFocusId, focus.RuntimeId)
                    : (win32ChildFocusId ?? target.FocusedElementId);
                return new WindowsTextTargetAdapter.FocusEvaluationResult(
                    new TargetContextResult(
                        TargetContextStatus.Protected,
                        EmptyContext(target, protectedFocusId, protectedRule.TargetKind),
                        TextDeliveryRefusalReason.ProtectedField),
                    WindowFallbackOnly: false,
                    EffectiveFocusId: protectedFocusId,
                    Rule: protectedRule);
            }

            var exactWin32Match = string.Equals(win32ChildFocusId, target.FocusedElementId, StringComparison.Ordinal);
            var resolvedWin32Id = !string.IsNullOrEmpty(focus.RuntimeId)
                ? WindowsWindowIdentity.CombineFocusIdentity(win32ChildFocusId, focus.RuntimeId)
                : win32ChildFocusId;
            if (!exactWin32Match &&
                (!allowSameWindowEditableReplacement ||
                 !IsEditableReplacementCandidate(focus) ||
                 string.IsNullOrEmpty(resolvedWin32Id)))
            {
                return new WindowsTextTargetAdapter.FocusEvaluationResult(
                    new TargetContextResult(
                        TargetContextStatus.TargetChanged,
                        RefusalReason: TextDeliveryRefusalReason.TargetChanged),
                    WindowFallbackOnly: false,
                    EffectiveFocusId: string.Empty,
                    Rule: null);
            }

            var effectiveWin32Id = resolvedWin32Id ?? target.FocusedElementId;
            var win32Rule = resolvePolicy(focus.ClassName, focus.IsControlEdit);
            return new WindowsTextTargetAdapter.FocusEvaluationResult(
                Failure: null,
                WindowFallbackOnly: false,
                EffectiveFocusId: effectiveWin32Id,
                Rule: win32Rule);
        }

        if (!processMatches || !hasKeyboard)
        {
            return new WindowsTextTargetAdapter.FocusEvaluationResult(
                new TargetContextResult(
                    TargetContextStatus.TargetChanged,
                    RefusalReason: TextDeliveryRefusalReason.TargetChanged),
                WindowFallbackOnly: false,
                EffectiveFocusId: string.Empty,
                Rule: null);
        }

        var rule = resolvePolicy(focus.ClassName, focus.IsControlEdit);
        if (focus.IsPassword)
        {
            return new WindowsTextTargetAdapter.FocusEvaluationResult(
                new TargetContextResult(
                    TargetContextStatus.Protected,
                    EmptyContext(target, focus.RuntimeId, rule.TargetKind),
                    TextDeliveryRefusalReason.ProtectedField),
                WindowFallbackOnly: false,
                EffectiveFocusId: focus.RuntimeId,
                Rule: rule);
        }

        if (!string.Equals(focus.RuntimeId, target.FocusedElementId, StringComparison.Ordinal) &&
            (!allowSameWindowEditableReplacement ||
             !IsEditableReplacementCandidate(focus) ||
             string.IsNullOrEmpty(focus.RuntimeId)))
        {
            return new WindowsTextTargetAdapter.FocusEvaluationResult(
                new TargetContextResult(
                    TargetContextStatus.TargetChanged,
                    RefusalReason: TextDeliveryRefusalReason.TargetChanged),
                WindowFallbackOnly: false,
                EffectiveFocusId: string.Empty,
                Rule: null);
        }

        return new WindowsTextTargetAdapter.FocusEvaluationResult(
            Failure: null,
            WindowFallbackOnly: false,
            EffectiveFocusId: focus.RuntimeId,
            Rule: rule);
    }

    internal static WindowsTextTargetAdapter.FocusEvaluationResult EvaluateRemoteDesktopFocus(
        TargetWindowId target,
        WindowsTextTargetAdapter.FocusedElementFacts? focus,
        string? win32ChildFocusId,
        bool focusProcessMatchesTarget)
    {
        if (focus is not null)
        {
            if (focus.ProcessId != 0 && !focusProcessMatchesTarget)
            {
                return new WindowsTextTargetAdapter.FocusEvaluationResult(
                    new TargetContextResult(
                        TargetContextStatus.TargetChanged,
                        RefusalReason: TextDeliveryRefusalReason.TargetChanged),
                    WindowFallbackOnly: false,
                    EffectiveFocusId: string.Empty,
                    Rule: null);
            }

            var effectiveId = !string.IsNullOrEmpty(focus.RuntimeId)
                ? (!string.IsNullOrEmpty(win32ChildFocusId)
                    ? WindowsWindowIdentity.CombineFocusIdentity(win32ChildFocusId, focus.RuntimeId)
                    : focus.RuntimeId)
                : (win32ChildFocusId ?? string.Empty);

            if (focus.IsPassword)
            {
                return new WindowsTextTargetAdapter.FocusEvaluationResult(
                    new TargetContextResult(
                        TargetContextStatus.Protected,
                        EmptyContext(target, effectiveId, TextTargetKind.Unknown),
                        TextDeliveryRefusalReason.ProtectedField),
                    WindowFallbackOnly: false,
                    EffectiveFocusId: effectiveId,
                    Rule: null);
            }

            if (!focus.IsEnabled)
            {
                return new WindowsTextTargetAdapter.FocusEvaluationResult(
                    new TargetContextResult(
                        TargetContextStatus.AccessibilityUnavailable,
                        EmptyContext(target, effectiveId, TextTargetKind.Unknown),
                        TextDeliveryRefusalReason.UnsupportedTarget),
                    WindowFallbackOnly: false,
                    EffectiveFocusId: effectiveId,
                    Rule: null);
            }

            if (!string.IsNullOrEmpty(target.FocusedElementId) &&
                !string.IsNullOrEmpty(effectiveId) &&
                !string.Equals(effectiveId, target.FocusedElementId, StringComparison.Ordinal))
            {
                return new WindowsTextTargetAdapter.FocusEvaluationResult(
                    new TargetContextResult(
                        TargetContextStatus.TargetChanged,
                        RefusalReason: TextDeliveryRefusalReason.TargetChanged),
                    WindowFallbackOnly: false,
                    EffectiveFocusId: effectiveId,
                    Rule: null);
            }

            return new WindowsTextTargetAdapter.FocusEvaluationResult(
                Failure: null,
                WindowFallbackOnly: false,
                EffectiveFocusId: effectiveId,
                Rule: null);
        }

        if (!string.IsNullOrEmpty(target.FocusedElementId) &&
            !string.IsNullOrEmpty(win32ChildFocusId) &&
            !string.Equals(win32ChildFocusId, target.FocusedElementId, StringComparison.Ordinal))
        {
            return new WindowsTextTargetAdapter.FocusEvaluationResult(
                new TargetContextResult(
                    TargetContextStatus.TargetChanged,
                    RefusalReason: TextDeliveryRefusalReason.TargetChanged),
                WindowFallbackOnly: false,
                EffectiveFocusId: win32ChildFocusId,
                Rule: null);
        }

        return new WindowsTextTargetAdapter.FocusEvaluationResult(
            Failure: null,
            WindowFallbackOnly: true,
            EffectiveFocusId: win32ChildFocusId ?? string.Empty,
            Rule: null);
    }

    internal static CaretContext EmptyContext(
        TargetWindowId target,
        string focusedId,
        TextTargetKind targetKind,
        string? baselineValue = null) => new(
        target,
        focusedId,
        targetKind,
        Left: string.Empty,
        Selection: string.Empty,
        Right: string.Empty,
        LeftReachedDocumentStart: false,
        RightReachedDocumentEnd: false,
        HasTextContext: false,
        SupportsDirectValueWrite: false,
        DirectValueWriteAtEnd: false,
        IsScreenDerived: targetKind == TextTargetKind.Terminal,
        BaselineValue: baselineValue);

    internal static WindowsPasteRule ResolveTargetPolicy(
        TargetWindowId target,
        string? elementClassName,
        bool isControlEdit)
    {
        var processName = !string.IsNullOrWhiteSpace(target.ProcessName)
            ? target.ProcessName
            : WindowsWindowIdentity.TryGetProcessName(target.ProcessId);
        var windowClassName = WindowsWindowIdentity.TryGetClassName(target.Value);
        var fullscreen = WindowsTargetWindowNative.IsFullscreen(target.Value);
        return WindowsPastePolicy.Resolve(
            processName,
            windowClassName,
            elementClassName,
            isControlEdit,
            fullscreen);
    }

    internal static TextDeliveryRefusalReason PreflightRefusal(
        TargetContextResult current,
        CaretContext expected,
        bool checkCaretTextUnchanged = true)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(expected);
        if (current.Status != TargetContextStatus.Available || current.Context is null)
        {
            return current.RefusalReason != TextDeliveryRefusalReason.None
                ? current.RefusalReason
                : RefusalFor(current.Status);
        }

        return CaretUnchanged(expected, current.Context, checkCaretTextUnchanged)
            ? TextDeliveryRefusalReason.None
            : TextDeliveryRefusalReason.TargetChanged;
    }

    internal static void ValidateOptions(TextDeliveryOptions options)
    {
        if (options.ContextWindowCharacters is < 1 or > 4_096)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "The context window must be between 1 and 4096 characters.");
        }

        if (options.MaximumDirectValueCharacters is < 1 or > 1_048_576)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "The direct-value limit must be between 1 and 1048576 characters.");
        }
    }

    internal static TextDeliveryRefusalReason RefusalFor(TargetContextStatus status) => status switch
    {
        TargetContextStatus.TargetUnavailable => TextDeliveryRefusalReason.TargetUnavailable,
        TargetContextStatus.TargetChanged => TextDeliveryRefusalReason.TargetChanged,
        TargetContextStatus.Protected => TextDeliveryRefusalReason.ProtectedField,
        TargetContextStatus.Elevated => TextDeliveryRefusalReason.ElevatedTarget,
        _ => TextDeliveryRefusalReason.AccessibilityUnavailable,
    };
}
