using EnviousWispr.Core.Speakers;

namespace EnviousWispr.Presentation.TranscribeFile;

/// <summary>Who talks where in the file, for the Working page's bar and its picture. Ref: #924.</summary>
public static class FileTimeline
{
    public const int Parts = 120;

    /// <summary>The colour of whoever talks longest in each part, or nothing when the turns give no colour.</summary>
    /// <remarks>A pause belongs to the turn before it, and a silent start to the first speaker, so it shows no stripe.</remarks>
    public static IReadOnlyList<int> Colours(IReadOnlyList<SpeakerTurn>? turns, TimeSpan? length)
    {
        if (turns is null || length is not { } whole || whole <= TimeSpan.Zero)
        {
            return [];
        }

        var partMs = whole.TotalMilliseconds / Parts;
        var talk = new SortedDictionary<int, double>?[Parts];
        foreach (var turn in turns.Where(turn => turn.Voice != SpeakerTurn.Both))
        {
            var colour = SpeakerTranscriptPresentation.ColourOf(turn.Voice);
            var last = Math.Min(Parts - 1, (int)Math.Min(Parts, turn.EndMs / partMs));
            for (var part = Math.Max(0, (int)Math.Min(Parts, turn.StartMs / partMs)); part <= last; part++)
            {
                var overlap = Math.Min(turn.EndMs, (part + 1) * partMs) - Math.Max(turn.StartMs, part * partMs);
                if (overlap > 0)
                {
                    var here = talk[part] ??= [];
                    here[colour] = here.GetValueOrDefault(colour) + overlap;
                }
            }
        }

        int?[] loudest = [.. talk.Select(here => here?.MaxBy(pair => pair.Value).Key)];
        if (loudest.FirstOrDefault(colour => colour is not null) is not { } held)
        {
            return [];
        }

        return [.. loudest.Select(colour => held = colour ?? held)];
    }

    /// <summary>The colours in the order the speakers take turns.</summary>
    public static IReadOnlyList<int> TurnOrder(IReadOnlyList<int> colours)
    {
        ArgumentNullException.ThrowIfNull(colours);
        return [.. colours.Where((colour, part) => part == 0 || colours[part - 1] != colour)];
    }

    /// <summary>How many parts lie wholly inside this much of the file.</summary>
    public static int WholeParts(double fraction) => (int)((Math.Clamp(fraction, 0, 1) * Parts) + 1e-9);
}
