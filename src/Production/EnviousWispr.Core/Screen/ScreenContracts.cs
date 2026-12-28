using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Input;

namespace EnviousWispr.Core.Screen;

/// <summary>Whether a take may read the window it starts in, and the apps it must leave alone.</summary>
public sealed record ScreenReadSettings(bool Enabled, IReadOnlyList<string> SkippedApps);

/// <summary>Where one text of the window came from.</summary>
public enum ScreenPart
{
    /// <summary>The window title.</summary>
    Title,

    /// <summary>The label of the box with the cursor.</summary>
    BoxLabel,

    /// <summary>A recipient field of an email.</summary>
    To,

    /// <summary>The name at the top of a chat.</summary>
    Header,

    Text,
}

/// <summary>One text of the window the take started in.</summary>
public sealed record ScreenItem(ScreenPart Part, string Text);

/// <summary>What one take read from the window it started in. It is dropped when the take ends.</summary>
/// <param name="Target">The window that was read.</param>
/// <param name="FocusedElementId">The box that had the cursor. Nothing read here is used in any other box.</param>
/// <param name="IsMailBody">The box is where the message of an email is written.</param>
/// <param name="Items">Visible text of the window, the box first. It can be a part of the window.</param>
public sealed record ScreenTake(
    TargetWindowId Target,
    string FocusedElementId,
    bool IsMailBody,
    IReadOnlyList<ScreenItem> Items)
{
    /// <summary>The texts alone, whatever part they came from.</summary>
    public IReadOnlyList<string> Texts => [.. Items.Select(item => item.Text)];
}

/// <summary>Reads the window a dictation starts in. It never waits and never holds up a take.</summary>
public interface IScreenReader
{
    /// <summary>Starts reading on a thread of its own, and returns at once.</summary>
    void Begin(DictationSessionId session, TargetWindowId target, ScreenReadSettings settings);

    /// <summary>What has been read for this take so far, or null. It never waits.</summary>
    ScreenTake? Ready(DictationSessionId session);

    /// <summary>Drops everything that was read.</summary>
    void Forget();
}
