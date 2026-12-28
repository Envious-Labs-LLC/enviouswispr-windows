using System.Collections.Frozen;

namespace EnviousWispr.PostProcessing.Screen;

/// <summary>The endings of file names, and how people and speech engines say them. Port of macOS <c>ScreenFileEndings</c>.</summary>
internal static class ScreenFileEndings
{
    private static readonly FrozenDictionary<char, string[]> LetterNames = new Dictionary<char, string[]>
    {
        ['a'] = ["ay"], ['b'] = ["bee", "be"], ['c'] = ["cee", "see", "sea"], ['d'] = ["dee", "de"], ['e'] = ["ee"],
        ['f'] = ["eff", "ef"], ['g'] = ["gee"], ['h'] = ["aitch"], ['i'] = ["eye"], ['j'] = ["jay"], ['k'] = ["kay"],
        ['l'] = ["ell", "el"], ['m'] = ["em"], ['n'] = ["en"], ['o'] = ["oh"], ['p'] = ["pee", "pe"], ['q'] = ["cue", "queue"],
        ['r'] = ["ar", "are"], ['s'] = ["ess", "es"], ['t'] = ["tee", "tea", "te"], ['u'] = ["you"], ['v'] = ["vee", "we"],
        ['w'] = ["doubleyou", "doubleu"], ['x'] = ["ex"], ['y'] = ["why"], ['z'] = ["zee", "zed"],
    }.ToFrozenDictionary();

    /// <summary>Endings that are said as a word.</summary>
    private static readonly FrozenDictionary<string, string[]> Words = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["py"] = ["pie", "pi"], ["md"] = ["markdown"], ["yaml"] = ["yml"], ["yml"] = ["yaml"], ["jpg"] = ["jpeg"],
        ["jpeg"] = ["jpg"], ["tif"] = ["tiff"], ["tiff"] = ["tif"], ["htm"] = ["html"], ["html"] = ["htm"],
        ["docx"] = ["doc", "docs"], ["xlsx"] = ["xls", "excel"], ["pptx"] = ["ppt"], ["sh"] = ["shell"], ["rs"] = ["rust"],
        ["rb"] = ["ruby"], ["sql"] = ["sequel"],
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>
    /// These endings are also said without the "dot": "package json". They mean nothing but a kind of file:
    /// "the front door lock" is no <c>front_door.lock</c>.
    /// </summary>
    internal static readonly FrozenSet<string> SaidWithoutDot = new[]
    {
        "json", "md", "yaml", "yml", "toml", "py", "ts", "tsx", "js", "jsx",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>The same for names of two words and more. "The budget PDF" is common speech.</summary>
    internal static readonly FrozenSet<string> LongSaidWithoutDot = SaidWithoutDot.Concat(
    [
        "pdf", "doc", "docx", "xls", "xlsx", "csv", "tsv", "ppt", "pptx", "txt", "rtf", "png", "jpg",
        "jpeg", "gif", "svg", "heic", "webp", "mp3", "mp4", "m4a", "wav", "mov", "html", "htm", "css",
        "scss", "sql", "xml", "jsonl", "ipynb",
    ]).ToFrozenSet(StringComparer.Ordinal);

    /// <summary>Files whose name nobody puts in front of a person called Jason.</summary>
    internal static readonly FrozenSet<string> SaidAsJason = new[]
    {
        "package", "packagelock", "tsconfig", "jsconfig", "composer", "manifest", "config", "settings",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>Products that are named like a file.</summary>
    internal static readonly FrozenSet<string> ScriptProducts = new[]
    {
        "node", "next", "vue", "nuxt", "react", "three", "3", "chart", "express", "d3", "p5", "ember",
        "backbone", "alpine", "angular", "discord", "moment", "solid", "nest", "electron",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>Never the ending of a file that stands in a list.</summary>
    internal static readonly FrozenSet<string> Web = new[]
    {
        "com", "org", "net", "io", "co", "ai", "dev", "app", "edu", "gov", "us", "uk", "de", "fr", "es", "me", "tv", "info",
    }.ToFrozenSet(StringComparer.Ordinal);

    internal static readonly FrozenSet<string> Known =
        ("swift ts tsx js jsx mjs cjs py rb go rs java kt kts c h cpp hpp cc m mm cs php sh zsh bash ps1 bat sql json " +
         "jsonl ndjson geojson yaml yml toml xml html htm css scss sass less vue svelte astro md mdx txt log env ini cfg " +
         "conf lock gradle plist entitlements xcconfig xcstrings strings storyboard xib xcodeproj xcworkspace pbxproj " +
         "xcprivacy xcframework resolved metal ipynb r lua dart ex exs erl tf tfvars hcl proto prisma graphql scala clj " +
         "hs pl groovy nix wasm sol zig jl csv tsv parquet db sqlite pdf doc docx odt rtf xls xlsx ods ppt pptx key " +
         "pages numbers epub mobi tex bib png jpg jpeg gif svg heic webp tif tiff bmp raw psd ai sketch fig xd indd eps " +
         "icns avif blend stl obj step dwg mp3 mp4 m4a m4v wav aif aiff flac ogg mov avi mkv webm srt vtt aep prproj " +
         "zip gz tar tgz 7z rar dmg pkg iso exe msi apk ipa jar deb rpm bin dll so dylib map ttf otf woff woff2 ics vcf " +
         "eml msg bak tmp diff patch pem crt cer p12 har arb webmanifest csproj sln onnx gguf safetensors mlmodel pt " +
         "pkl npy npz mod sum")
        .Split(' ', StringSplitOptions.RemoveEmptyEntries).ToFrozenSet(StringComparer.Ordinal);

    /// <summary>How surely <paramref name="said"/> is the ending <paramref name="ending"/>: 1 for the same letters, 0 for another one.</summary>
    /// <param name="said">The words said for an ending, joined.</param>
    /// <param name="ending">A real ending, lower case.</param>
    /// <param name="strict">Without a spoken "dot" only the letters themselves count.</param>
    internal static double Fit(string said, string ending, bool strict = false)
    {
        if (said == ending)
        {
            return 1;
        }

        if (IsSpelled(said, ending) || (said == "jason" && ending == "json"))
        {
            return 0.98;
        }

        if (strict)
        {
            return 0;
        }

        if (Words.TryGetValue(ending, out var other) && other.Contains(said))
        {
            return 0.96;
        }

        // Another real ending was said.
        if (said.Length < 2 || Known.Contains(said) || Web.Contains(said))
        {
            return 0;
        }

        var letters = string.Concat(ending.Select(c => LetterNames.TryGetValue(c, out var names) ? names[0] : c.ToString()));
        var likeness = Math.Max(
            ending.Length < 3 ? 0 : ScreenFileSound.Likeness(said, ending, anyStart: true),
            ScreenFileSound.Likeness(said, letters, anyStart: true));
        return likeness >= 0.7 ? 0.9 * likeness : 0;
    }

    /// <summary>"p d eff" for <c>pdf</c>: each letter as itself or by its name.</summary>
    private static bool IsSpelled(string said, string ending)
    {
        if (ending.Length == 0)
        {
            return said.Length == 0;
        }

        var letter = ending[0];
        string[] ways = LetterNames.TryGetValue(letter, out var names) ? [letter.ToString(), .. names] : [letter.ToString()];
        return ways.Any(way => said.StartsWith(way, StringComparison.Ordinal) && IsSpelled(said[way.Length..], ending[1..]));
    }
}
