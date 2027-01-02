using EnviousWispr.Core.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace EnviousWispr.App.Controls;

/// <summary>The logo of one AI service on a rounded tile; the same picture wherever a service is chosen or shown.</summary>
public sealed partial class ProviderLogoTile : UserControl
{
    private const double CornerShare = 0.28;
    private const double LipsShare = 0.82;
    private const double OpenAiShare = 0.62;
    private const double MarkShare = 0.60;

    private PolishProvider _provider;
    private double _tileSize = 36;
    private bool _isSelected;

    public ProviderLogoTile()
    {
        InitializeComponent();
        Draw();
    }

    /// <summary>The service shown; <see cref="PolishProvider.None"/> shows the sparkles of "not chosen yet".</summary>
    public PolishProvider Provider
    {
        get => _provider;
        set
        {
            _provider = value;
            Draw();
        }
    }

    public double TileSize
    {
        get => _tileSize;
        set
        {
            _tileSize = value;
            Draw();
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            _isSelected = value;
            Draw();
        }
    }

    /// <summary>Whether this control has a logo for the service.</summary>
    public static bool HasLogo(PolishProvider provider) =>
        provider is PolishProvider.EgM or PolishProvider.Ollama or PolishProvider.OpenAI or PolishProvider.Gemini or PolishProvider.Anthropic;

    private void Draw()
    {
        Tile.Width = Tile.Height = _tileSize;
        Tile.CornerRadius = new CornerRadius(_tileSize * CornerShare);
        MarkBox.Width = MarkBox.Height = _tileSize * (_provider switch
        {
            PolishProvider.EgM => LipsShare,
            PolishProvider.OpenAI => OpenAiShare,
            _ => MarkShare,
        });

        // The lips are in colour, so their tile says nothing about being chosen; the card around it does.
        Tile.Style = StyleOf(_provider == PolishProvider.EgM
            ? "BrandProviderEgMTileStyle"
            : _isSelected ? "BrandProviderTileSelectedStyle" : "BrandProviderTileStyle");

        EgMMark.Visibility = Shown(_provider == PolishProvider.EgM);
        ShowMark(OllamaMark, PolishProvider.Ollama);
        ShowMark(OpenAiMark, PolishProvider.OpenAI);
        ShowMark(GeminiMark, PolishProvider.Gemini);
        ShowMark(ClaudeMark, PolishProvider.Anthropic);
        NoneMark.Visibility = Shown(!HasLogo(_provider));
    }

    private void ShowMark(Path mark, PolishProvider provider)
    {
        mark.Visibility = Shown(_provider == provider);
        mark.Style = StyleOf(_isSelected ? "BrandProviderMarkSelectedStyle" : "BrandProviderMarkStyle");
    }

    private static Visibility Shown(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;

    private static Style StyleOf(string key) => (Style)Application.Current.Resources[key];
}
