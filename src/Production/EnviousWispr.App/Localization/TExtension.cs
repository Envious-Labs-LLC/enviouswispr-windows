using EnviousWispr.Core.Localization;
using Microsoft.UI.Xaml.Markup;

namespace EnviousWispr.App.Localization;

/// <summary>A sentence in XAML: <c>Text="{l:T Text='...'}"</c>. See <see cref="Loc"/>.</summary>
[MarkupExtensionReturnType(ReturnType = typeof(string))]
public sealed partial class T : MarkupExtension
{
    public string Text { get; set; } = "";

    public string Context { get; set; } = "";

    protected override object ProvideValue() => Loc.T(Text, Context);
}
