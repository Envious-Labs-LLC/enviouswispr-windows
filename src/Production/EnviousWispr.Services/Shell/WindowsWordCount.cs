using Windows.Data.Text;

namespace EnviousWispr.Services.Shell;

/// <summary>Words by Windows' own rules, so that languages written without spaces count too.</summary>
public static class WindowsWordCount
{
    public static int Count(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return (int)Total([text]);
    }

    public static long Total(IEnumerable<string> texts)
    {
        ArgumentNullException.ThrowIfNull(texts);
        // "und": no one language; the rules follow each text's own script.
        var segmenter = new WordsSegmenter("und");
        long words = 0;
        foreach (var text in texts)
        {
            if (!string.IsNullOrWhiteSpace(text))
            {
                words += segmenter.GetTokens(text).Count;
            }
        }

        return words;
    }
}
