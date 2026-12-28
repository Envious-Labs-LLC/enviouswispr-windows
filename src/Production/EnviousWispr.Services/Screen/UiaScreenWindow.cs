using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using EnviousWispr.Core.Input;
using EnviousWispr.Services.Input;

namespace EnviousWispr.Services.Screen;

/// <summary>A real window, read through UI Automation.</summary>
internal sealed class UiaScreenWindow : IScreenWindow
{
    // A Chromium page is drawn in a child window of this class.
    private const string ChromiumPageClass = "Chrome_RenderWidgetHostHWND";

    private readonly TargetWindowId _target;

    public UiaScreenWindow(TargetWindowId target)
    {
        _target = target;
        WakeWebPages(target.Value);
    }

    public double Scale => GetDpiForWindow(_target.Value) is var dpi && dpi > 0 ? dpi / 96d : 1;

    public IScreenElement? Focused() =>
        UiaScreenElement.Answer(() =>
        {
            var focused = AutomationElement.FocusedElement;
            return focused is not null && WindowsWindowIdentity.IsMatchingFocusProcess(
                _target.Value, _target.ProcessId, checked((uint)focused.Current.ProcessId))
                ? UiaScreenElement.From(focused)
                : null;
        });

    public IScreenElement? Root() =>
        UiaScreenElement.Answer(() => UiaScreenElement.From(AutomationElement.FromHandle(_target.Value)));

    // Chromium builds its accessibility tree only once somebody asks the page window for it.
    private static void WakeWebPages(nint window)
    {
        foreach (var page in WindowsWindowIdentity.ChildWindowsOfClass(window, ChromiumPageClass))
        {
            _ = UiaScreenElement.Answer(() => AutomationElement.FromHandle(page).Current.ControlType);
        }
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);
}

/// <summary>One part of a real window. Its cache holds what a part is, never a value or any text.</summary>
internal sealed class UiaScreenElement : IScreenElement
{
    private static readonly CacheRequest Facts = CreateFacts();
    private static readonly Condition OnScreen = new PropertyCondition(AutomationElement.IsOffscreenProperty, false);

    private readonly AutomationElement _element;

    private UiaScreenElement(AutomationElement element, string runtimeId)
    {
        _element = element;
        RuntimeId = runtimeId;
    }

    public static UiaScreenElement From(AutomationElement element)
    {
        var cached = element.GetUpdatedCache(Facts);
        return new UiaScreenElement(cached, string.Join('.', cached.GetRuntimeId() ?? []));
    }

    public string RuntimeId { get; }

    public ScreenElementKind Kind => KindOf(_element.Cached.ControlType);

    public string Name => _element.Cached.Name ?? string.Empty;

    public bool IsPassword => _element.Cached.IsPassword;

    public bool IsOffscreen => _element.Cached.IsOffscreen;

    public double Height => _element.Cached.BoundingRectangle.Height;

    public bool TakesText() =>
        Kind is ScreenElementKind.Edit or ScreenElementKind.Document ||
        Answer(() => _element.TryGetCurrentPattern(TextPattern.Pattern, out _) ? this : null) is not null;

    public bool IsReadOnly() =>
        Answer(() => _element.TryGetCurrentPattern(ValuePattern.Pattern, out var found) &&
            found is ValuePattern value && value.Current.IsReadOnly ? this : null) is not null;

    public string? Value() =>
        Answer(() => _element.TryGetCurrentPattern(ValuePattern.Pattern, out var found) && found is ValuePattern value
            ? value.Current.Value
            : null);

    public string? VisibleText(int limit) =>
        Answer(() =>
        {
            if (!_element.TryGetCurrentPattern(TextPattern.Pattern, out var found) || found is not TextPattern pattern)
            {
                return null;
            }

            var text = new StringBuilder();
            foreach (TextPatternRange range in pattern.GetVisibleRanges())
            {
                if (text.Length >= limit)
                {
                    break;
                }

                if (text.Length > 0)
                {
                    text.Append('\n');
                }

                text.Append(range.GetText(limit - text.Length));
            }

            return text.ToString();
        });

    public string? TextAroundCursor(int limit) =>
        Answer(() =>
        {
            if (!_element.TryGetCurrentPattern(TextPattern.Pattern, out var found) || found is not TextPattern pattern ||
                pattern.GetSelection() is not { Length: > 0 } selection)
            {
                return null;
            }

            var range = selection[0].Clone();
            range.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, -limit / 2);
            range.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, limit / 2);
            return range.GetText(limit);
        });

    public IScreenElement? Parent() =>
        Answer(() => TreeWalker.ControlViewWalker.GetParent(_element, Facts) is { } parent
            ? new UiaScreenElement(parent, string.Join('.', parent.GetRuntimeId() ?? []))
            : null);

    public IReadOnlyList<IScreenElement> Children() => Find(TreeScope.Children, Condition.TrueCondition);

    public IReadOnlyList<IScreenElement> Descendants() => Find(TreeScope.Descendants, OnScreen);

    /// <summary>One UI Automation question. A part that has gone, or that refuses, answers with nothing.</summary>
    internal static T? Answer<T>(Func<T?> question)
    {
        try
        {
            return question();
        }
        catch (Exception exception) when (exception is ElementNotAvailableException or ElementNotEnabledException
            or InvalidOperationException or COMException or ArgumentException or TimeoutException
            or UnauthorizedAccessException)
        {
            return default;
        }
    }

    private IReadOnlyList<IScreenElement> Find(TreeScope scope, Condition condition) =>
        Answer<IReadOnlyList<IScreenElement>>(() =>
        {
            using var facts = Facts.Activate();
            return _element.FindAll(scope, condition)
                .Cast<AutomationElement>()
                .Take(ScreenWalk.MaxElements)
                .Select(found => (IScreenElement)new UiaScreenElement(found, string.Join('.', found.GetRuntimeId() ?? [])))
                .ToArray();
        }) ?? [];

    private static ScreenElementKind KindOf(ControlType type) =>
        type == ControlType.Edit || type == ControlType.ComboBox ? ScreenElementKind.Edit
        : type == ControlType.Document ? ScreenElementKind.Document
        : type == ControlType.Text ? ScreenElementKind.Text
        : type == ControlType.ScrollBar || type == ControlType.MenuBar || type == ControlType.Menu ||
          type == ControlType.MenuItem ? ScreenElementKind.Furniture
        : ScreenElementKind.Other;

    private static CacheRequest CreateFacts()
    {
        var facts = new CacheRequest { AutomationElementMode = AutomationElementMode.Full };
        facts.Add(AutomationElement.ControlTypeProperty);
        facts.Add(AutomationElement.NameProperty);
        facts.Add(AutomationElement.IsPasswordProperty);
        facts.Add(AutomationElement.IsOffscreenProperty);
        facts.Add(AutomationElement.BoundingRectangleProperty);
        facts.Add(AutomationElement.RuntimeIdProperty);
        return facts;
    }
}
