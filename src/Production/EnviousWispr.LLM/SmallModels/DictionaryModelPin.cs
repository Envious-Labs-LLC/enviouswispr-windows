namespace EnviousWispr.LLM.SmallModels;

/// <summary>One file of a small model, as the app expects to find it.</summary>
internal sealed record PinnedFile(string Name, long Size, string Sha256);

/// <summary>
/// The files of the dictionary model <c>dj-1</c>. <c>scripts/small-models.json</c> pins the same names,
/// sizes and hashes for the build that fetches them; a test keeps the two equal.
/// </summary>
internal sealed record DictionaryModelPin(PinnedFile Model, PinnedFile Pieces, PinnedFile Words)
{
    /// <summary>The folder the models ship in, beside the app.</summary>
    public const string FolderName = "small-models";

    public static DictionaryModelPin Current { get; } = new(
        new PinnedFile("dictionary-dj1.onnx", 42443575, "002a810a3374df1856f7ce7879602ee079f6e07d61ca7f08b1ab7418df61acba"),
        new PinnedFile("dictionary-dj1.pieces.unigram", 1323590, "75f6956a760bd924a8102e6bf66963816887703e85dc6ecd9e2d189beb4ef924"),
        new PinnedFile("dictionary-dj1.words.bin", 6881893, "c5108490dbdab87fff4c48375a094645345fc6957d68e358077b08740d8b8148"));
}
