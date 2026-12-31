namespace EnviousWispr.Core.Polish;

/// <summary>S1-mini's register. The wire values are the ones its model card lists.</summary>
public enum S1Styling
{
    Casual,
    SemiCasual,
    SemiFormal,
    Formal,
}

/// <summary>Whether spoken items stay sentences or become a list.</summary>
public enum S1Structure
{
    Prose,
    Lists,
}

/// <summary>Email lays out a spoken greeting and sign-off; it never adds one.</summary>
public enum S1Context
{
    General,
    Email,
}

/// <summary>S1-mini's three settings, and the one place its control line is written.</summary>
/// <remarks>
/// A CLOSED SET. The model was trained on these values only, and its card warns that anything else makes it make
/// things up, so nothing but these enums can reach the line. Defaults are the macOS ones. Ref: #841.
/// </remarks>
public sealed record S1ControlSettings(
    S1Styling Styling = S1Styling.SemiFormal,
    S1Structure Structure = S1Structure.Lists,
    S1Context Context = S1Context.General)
{
    public static S1ControlSettings Default { get; } = new();

    public bool IsDefined => Enum.IsDefined(Styling) && Enum.IsDefined(Structure) && Enum.IsDefined(Context);

    /// <summary>The first line of the message the model reads, exactly as its card writes it.</summary>
    public string ControlLine =>
        $"[Styling: {StylingValue}] [Structure: {StructureValue}] [Context: {ContextValue}]";

    private string StylingValue => Styling switch
    {
        S1Styling.Casual => "casual",
        S1Styling.SemiCasual => "semi-casual",
        S1Styling.Formal => "formal",
        _ => "semi-formal",
    };

    private string StructureValue => Structure == S1Structure.Prose ? "prose" : "lists";

    private string ContextValue => Context == S1Context.Email ? "email" : "general";
}
