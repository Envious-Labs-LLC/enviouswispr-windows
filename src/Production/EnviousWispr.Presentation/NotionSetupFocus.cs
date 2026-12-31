namespace EnviousWispr.Presentation;

/// <summary>What the Notion setup says about the account.</summary>
public enum NotionAccountRow
{
    SignedOut,
    Waiting,
    Finishing,
    Denied,
    NotFinished,
    NotAllowed,
    Unreadable,
    Ready,
}

/// <summary>The control that is a state's own next step. <see cref="Close"/> is the dialog's Cancel.</summary>
public enum NotionSetupStep
{
    Close,
    SignIn,
    TryAgain,
    OpenBrowserAgain,
    ChoosePage,
    SearchPages,
}

/// <summary>
/// Where the keyboard goes when a change on the Notion setup takes away what it was on. Left alone, it lands on
/// whatever comes next, where a press would change a setting and the new message would be missed.
/// </summary>
public static class NotionSetupFocus
{
    public static NotionSetupStep Next(NotionAccountRow account, bool picking, bool signingOut, bool making) =>
        picking ? making ? NotionSetupStep.Close : NotionSetupStep.SearchPages
        : signingOut ? NotionSetupStep.Close
        : account switch
        {
            NotionAccountRow.SignedOut => NotionSetupStep.SignIn,
            NotionAccountRow.Waiting => NotionSetupStep.OpenBrowserAgain,
            NotionAccountRow.Finishing => NotionSetupStep.Close,
            NotionAccountRow.Ready => NotionSetupStep.ChoosePage,
            _ => NotionSetupStep.TryAgain,
        };
}
