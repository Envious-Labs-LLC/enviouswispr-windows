using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using EnviousWispr.ASR;
using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;
using EnviousWispr.Services.Runtime;

const int sampleRate = 16_000;
var repositoryRoot = FindRepositoryRoot(AppContext.BaseDirectory);
var modelDirectory = Path.Combine(repositoryRoot, "models", "whisper-large-v3-turbo");
var audioDirectory = Path.Combine(repositoryRoot, "spikes", "s1", "audio");
var clips = new Dictionary<string, float[]>(StringComparer.Ordinal)
{
    ["clip10"] = ReadWaveFile(Path.Combine(audioDirectory, "clip10.wav")),
    ["clip20"] = ReadWaveFile(Path.Combine(audioDirectory, "clip20.wav")),
    ["clip94"] = ReadWaveFile(Path.Combine(audioDirectory, "clip94.wav")),
};
var multilingual = LoadMultilingualFixtures(repositoryRoot);

var mode = args.FirstOrDefault()?.ToLowerInvariant();
var requestedProvider = mode is "cpu" or "vulkan" ? mode : null;
var modelPack = args.Contains("--preview-small", StringComparer.OrdinalIgnoreCase)
    ? WhisperModelPack.PreviewSmall
    : args.Contains("--full-precision", StringComparer.OrdinalIgnoreCase)
        ? WhisperModelPack.FullPrecision
        : WhisperModelPack.Quantized;
if (modelPack == WhisperModelPack.PreviewSmall)
{
    modelDirectory = Path.Combine(repositoryRoot, "models", "whisper-small");
}
// ONE PART AT A TIME, for a processor run that has to stay short on a shared PC: clips, languages, kept or
// windows. --language narrows the languages part; the last two take their own English and German.
var part = Option("--part")?.ToLowerInvariant();
var onlyLanguage = Option("--language")?.ToLowerInvariant();
var threads = int.TryParse(Option("--threads"), out var requestedThreads) && requestedThreads > 0 ? requestedThreads : 8;
if (part is not (null or "clips" or "languages" or "kept" or "windows") ||
    (onlyLanguage is not null && !multilingual.ContainsKey(onlyLanguage)))
{
    Console.Error.WriteLine("Unknown --part or --language.");
    return 2;
}

var rows = onlyLanguage is null
    ? multilingual
    : new Dictionary<string, IReadOnlyList<MultilingualFixture>> { [onlyLanguage] = multilingual[onlyLanguage] };

if (mode is "fixed-cpu" or "fixed-vulkan")
{
    var provider = mode == "fixed-cpu" ? RuntimeProviderKind.Cpu : RuntimeProviderKind.Vulkan;
    var fixedLanguage = await RunFixedLanguageDiagnosticsAsync(
        provider,
        modelPack,
        repositoryRoot,
        modelDirectory,
        multilingual);
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        fixedLanguage,
        fixedLanguageSummary = SummarizeLanguageResults(fixedLanguage),
    }));
    return fixedLanguage.All(result => result.Passed) ? 0 : 9;
}

if (mode is "language-switch-cpu" or "language-switch-vulkan")
{
    var provider = mode == "language-switch-cpu" ? RuntimeProviderKind.Cpu : RuntimeProviderKind.Vulkan;
    var switches = await RunLanguageSwitchAsync(provider, modelPack, repositoryRoot, modelDirectory, multilingual);
    Console.WriteLine(JsonSerializer.Serialize(new { provider = provider.ToString(), languageSwitch = switches }));
    return switches.Count > 0 && switches.All(result => result.Passed) ? 0 : 10;
}

var providers = new[] { (Name: "cpu", Kind: RuntimeProviderKind.Cpu), (Name: "vulkan", Kind: RuntimeProviderKind.Vulkan) }
    .Where(provider => requestedProvider is null || requestedProvider == provider.Name)
    .ToArray();
ProviderResult? cpu = null, vulkan = null;
if (part is null or "clips" or "languages")
{
    foreach (var provider in providers)
    {
        var result = await RunProviderAsync(
            provider.Kind, modelPack, repositoryRoot, modelDirectory, clips, rows, part, threads);
        (cpu, vulkan) = provider.Kind == RuntimeProviderKind.Cpu ? (result, vulkan) : (cpu, result);
    }
}

var sessions = new List<SessionCheck>();
var windowChecks = new List<WindowRun>();
foreach (var provider in providers)
{
    if (part is null or "kept")
    {
        sessions.Add(await RunSessionCheckAsync(
            provider.Kind, modelPack, modelDirectory, clips, multilingual, threads));
    }

    if (part is null or "windows")
    {
        windowChecks.Add(RunWindowCheck(provider.Kind, modelPack, modelDirectory, clips, multilingual, threads));
    }
}

Console.WriteLine(JsonSerializer.Serialize(new { cpu, vulkan, sessions, windowChecks }));
return (cpu?.Passed ?? true) && (vulkan?.Passed ?? true) && sessions.All(check => check.Passed) &&
    windowChecks.All(check => check.Passed) ? 0 : 8;

// THE ENGINE KEEPS ITS WORKING MEMORY BETWEEN TAKES (#547). Only the real library can say whether a take
// on kept memory reads as it would on new memory, after another language and after a cancel.
static async Task<SessionCheck> RunSessionCheckAsync(
    RuntimeProviderKind provider,
    WhisperModelPack modelPack,
    string modelDirectory,
    IReadOnlyDictionary<string, float[]> clips,
    IReadOnlyDictionary<string, IReadOnlyList<MultilingualFixture>> multilingual,
    int threads)
{
    var options = new WhisperEngineOptions(
        Path.Combine(modelDirectory, WhisperModelFileNames.For(modelPack)),
        provider,
        modelPack,
        ThreadCount: threads);
    var english = multilingual["en"][0].Samples;
    // A clip the model places as German on its own. Row 0 it does not: that is the language section's business.
    var german = multilingual["de"].Single(fixture => fixture.Row == 300).Samples;

    Transcript first, germanAfterEnglish, englishAfterGerman, englishAfterCancel;
    var cancelled = false;
    using (var kept = new WhisperTranscribeEngine(options))
    {
        first = await kept.TranscribeAsync(Take(english), "en");
        germanAfterEnglish = await kept.TranscribeAsync(Take(german), "auto");
        englishAfterGerman = await kept.TranscribeAsync(Take(english), "en");
        using var cancellation = new CancellationTokenSource();
        try
        {
            _ = await kept.TranscribeAsync(
                Take(clips["clip94"]),
                "en",
                (stage, _) =>
                {
                    if (stage == "EncoderStarted")
                    {
                        cancellation.CancelAfter(TimeSpan.FromMilliseconds(50));
                    }
                },
                cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        englishAfterCancel = await kept.TranscribeAsync(Take(english), "en");
    }

    Transcript newEnglish, newGerman;
    using (var engine = new WhisperTranscribeEngine(options))
    {
        newEnglish = await engine.TranscribeAsync(Take(english), "en");
    }

    using (var engine = new WhisperTranscribeEngine(options))
    {
        newGerman = await engine.TranscribeAsync(Take(german), "auto");
    }

    var englishSame = newEnglish.Text.Length > 0 && first.Text == newEnglish.Text;
    var germanSame = newGerman.Text.Length > 0 && germanAfterEnglish.Text == newGerman.Text &&
        germanAfterEnglish.DetectedLanguage == "de" && newGerman.DetectedLanguage == "de";
    var afterGermanSame = englishAfterGerman.Text == newEnglish.Text;
    var afterCancelSame = englishAfterCancel.Text == newEnglish.Text;
    return new SessionCheck(
        provider.ToString(),
        englishSame,
        germanSame,
        afterGermanSame,
        cancelled,
        afterCancelSame,
        Passed: englishSame && germanSame && afterGermanSame && cancelled && afterCancelSame);
}

// THE WINDOWS OF A RUN MUST ACCOUNT FOR EVERY SEGMENT (#547): when they do not, the "no speech" score is
// dropped in silence.
static WindowRun RunWindowCheck(
    RuntimeProviderKind provider,
    WhisperModelPack modelPack,
    string modelDirectory,
    IReadOnlyDictionary<string, float[]> clips,
    IReadOnlyDictionary<string, IReadOnlyList<MultilingualFixture>> multilingual,
    int threads)
{
    var options = new WhisperEngineOptions(
        Path.Combine(modelDirectory, WhisperModelFileNames.For(modelPack)),
        provider,
        modelPack,
        ThreadCount: threads);
    var windows = new List<WindowCheck>();
    using (var model = TranscribeWhisperModel.Load(options))
    using (var session = model.OpenSession())
    {
        foreach (var (name, samples, language) in new[]
                 {
                     ("english", multilingual["en"][0].Samples, (string?)"en"),
                     ("german-automatic", multilingual["de"].Single(fixture => fixture.Row == 300).Samples, null),
                     ("long", clips["clip94"], "en"),
                 })
        {
            var run = session.Run(samples, language, wordTimes: false, onProgress: null, CancellationToken.None);
            windows.Add(new WindowCheck(
                name,
                run.Windows.Count,
                run.Windows.Sum(window => window.Segments),
                run.Segments.Count));
        }
    }

    // The long clip has to span more than one window, or the counts were never put to the test.
    var passed = windows.All(window => window.Segments > 0 && window.SegmentsInWindows == window.Segments) &&
        windows.Single(window => window.Name == "long").Windows > 1;
    return new WindowRun(provider.ToString(), windows, passed);
}

// Dictation asks for no word times; only a file does, and they cost the engine an extra pass.
static CapturedAudio Take(float[] samples, bool wordTimes = false) => new(
    DictationSessionId.Create(),
    samples,
    sampleRate,
    Channels: 1,
    WantsWordTimes: wordTimes);

static async Task<ProviderResult> RunProviderAsync(
    RuntimeProviderKind provider,
    WhisperModelPack modelPack,
    string repositoryRoot,
    string modelDirectory,
    IReadOnlyDictionary<string, float[]> clips,
    IReadOnlyDictionary<string, IReadOnlyList<MultilingualFixture>> multilingual,
    string? part,
    int threads)
{
    var worker = Path.Combine(AppContext.BaseDirectory, "EnviousWispr.RuntimeWorker.exe");
    // The language of the next take: "auto", except for a clip that also has to be run with its own language set.
    var setting = "auto";
    await using var engine = new RuntimeWorkerTranscriptionEngine(new RuntimeWorkerTranscriptionOptions(
        worker,
        modelDirectory,
        provider,
        ParakeetModelPack.Quantized,
        IntraOpThreads: provider == RuntimeProviderKind.Cpu ? threads : 4,
        CpuFallbackThreads: threads,
        Engine: FinalAsrEngine.Whisper,
        WhisperPack: modelPack,
        Language: setting,
        CurrentLanguage: () => setting));

    var loadTimer = Stopwatch.StartNew();
    var started = await engine.StartAsync();
    loadTimer.Stop();
    if (!started.Succeeded)
    {
        return new ProviderResult(
            provider.ToString(),
            loadTimer.ElapsedMilliseconds,
            Started: false,
            Clip10: null,
            Clip20: null,
            Clip94: null,
            CancellationObserved: false,
            CancellationMilliseconds: 0,
            WorkerRemovedAfterCancellation: false,
            Multilingual: [],
            MultilingualSummary: [],
            Passed: false);
    }

    ClipResult? clip10 = null, clip20 = null, clip94 = null;
    if (part is null or "clips")
    {
        _ = await TranscribeAsync(engine, clips["clip10"]);
        // The preview model cannot time words. The long clip's word times are checked on the card only,
        // where the second pass stays short.
        var words = modelPack != WhisperModelPack.PreviewSmall;
        clip10 = await MeasureAsync(engine, clips["clip10"], "telemetry", words);
        clip20 = await MeasureAsync(engine, clips["clip20"], "sentiment analysis", words);
        clip94 = await MeasureAsync(engine, clips["clip94"], requiredPhrase: null, words && provider != RuntimeProviderKind.Cpu);
    }

    var multilingualResults = new List<LanguageResult>();
    if (part is null or "languages")
    {
        foreach (var (language, fixtures) in multilingual)
        {
            foreach (var fixture in fixtures)
            {
                var automatic = await MeasureLanguageAsync(engine, language, fixture, "auto");
                if (!fixture.LanguageMustBeSet)
                {
                    multilingualResults.Add(automatic);
                    continue;
                }

                multilingualResults.Add(automatic with { ReportOnly = true });
                setting = language;
                multilingualResults.Add(await MeasureLanguageAsync(engine, language, fixture, language));
                setting = "auto";
            }
        }
    }

    var cancellationObserved = false;
    var workerRemoved = false;
    var cancellationTimer = new Stopwatch();
    if (part is null or "clips")
    {
        var processId = engine.WorkerProcessId;
        cancellationTimer.Start();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        try
        {
            _ = await TranscribeAsync(engine, clips["clip94"], cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            cancellationObserved = true;
        }

        cancellationTimer.Stop();
        workerRemoved = processId is not null && !IsProcessRunning(processId.Value);
    }

    // Only what this run made is judged.
    var clipsPassed = part == "languages" ||
        (clip10!.Passed && clip20!.Passed && clip94!.Passed && cancellationObserved && workerRemoved);
    return new ProviderResult(
        provider.ToString(),
        loadTimer.ElapsedMilliseconds,
        Started: true,
        clip10,
        clip20,
        clip94,
        cancellationObserved,
        cancellationTimer.ElapsedMilliseconds,
        workerRemoved,
        multilingualResults,
        SummarizeLanguageResults(multilingualResults.Where(result => !result.ReportOnly).ToArray()),
        Passed: clipsPassed && multilingualResults.All(result => result.ReportOnly || result.Passed));
}

static async Task<IReadOnlyList<LanguageResult>> RunFixedLanguageDiagnosticsAsync(
    RuntimeProviderKind provider,
    WhisperModelPack modelPack,
    string repositoryRoot,
    string modelDirectory,
    IReadOnlyDictionary<string, IReadOnlyList<MultilingualFixture>> multilingual)
{
    var results = new List<LanguageResult>();
    foreach (var (language, fixtures) in multilingual)
    {
        var worker = Path.Combine(AppContext.BaseDirectory, "EnviousWispr.RuntimeWorker.exe");
        await using var engine = new RuntimeWorkerTranscriptionEngine(new RuntimeWorkerTranscriptionOptions(
            worker,
            modelDirectory,
            provider,
            ParakeetModelPack.Quantized,
            IntraOpThreads: provider == RuntimeProviderKind.Cpu ? 8 : 4,
            CpuFallbackThreads: 8,
            Engine: FinalAsrEngine.Whisper,
            WhisperPack: modelPack,
            Language: language));
        var started = await engine.StartAsync();
        if (!started.Succeeded)
        {
            foreach (var fixture in fixtures)
            {
                results.Add(new LanguageResult(
                    language,
                    fixture.Row,
                    fixture.Samples.Length * 1_000L / sampleRate,
                    0,
                    LanguageDetected: false,
                    Words(fixture.ExpectedText).Length,
                    ActualWordCount: 0,
                    EditDistance: Words(fixture.ExpectedText).Length,
                    WordErrorRate: 1,
                    Passed: false));
            }
            continue;
        }

        foreach (var fixture in fixtures)
        {
            results.Add(await MeasureLanguageAsync(engine, language, fixture, language));
        }
    }

    return results;
}

// ONE WORKER, THE LANGUAGE CHANGED BETWEEN TAKES (#241). Each language's first reviewed fixture is
// transcribed twice: first straight after the switch, then again in the same language. The difference is
// what a per-take change costs; the worker's echo says which language it used, and detection is checked
// after switching back to "auto". Started on "auto", as a fresh install is.
static async Task<IReadOnlyList<LanguageSwitchResult>> RunLanguageSwitchAsync(
    RuntimeProviderKind provider,
    WhisperModelPack modelPack,
    string repositoryRoot,
    string modelDirectory,
    IReadOnlyDictionary<string, IReadOnlyList<MultilingualFixture>> multilingual)
{
    var worker = Path.Combine(AppContext.BaseDirectory, "EnviousWispr.RuntimeWorker.exe");
    string? current = "auto";
    await using var engine = new RuntimeWorkerTranscriptionEngine(new RuntimeWorkerTranscriptionOptions(
        worker,
        modelDirectory,
        provider,
        ParakeetModelPack.Quantized,
        IntraOpThreads: provider == RuntimeProviderKind.Cpu ? 8 : 4,
        CpuFallbackThreads: 8,
        Engine: FinalAsrEngine.Whisper,
        WhisperPack: modelPack,
        Language: current,
        CurrentLanguage: () => current));
    if (!(await engine.StartAsync()).Succeeded)
    {
        return [];
    }

    _ = await TranscribeAsync(engine, multilingual["en"][0].Samples);
    var results = new List<LanguageSwitchResult>();
    foreach (var (requested, spoken) in new[] { ("fr", "fr"), ("de", "de"), ("es", "es"), ("en", "en"), ("auto", "fr") })
    {
        var samples = multilingual[spoken][0].Samples;
        current = requested;
        var switchTimer = Stopwatch.StartNew();
        var afterSwitch = await TranscribeAsync(engine, samples);
        switchTimer.Stop();
        var sameTimer = Stopwatch.StartNew();
        var again = await TranscribeAsync(engine, samples);
        sameTimer.Stop();
        var expectedDetected = requested == "auto" ? spoken : requested;
        results.Add(new LanguageSwitchResult(
            requested,
            afterSwitch.RecognitionLanguage,
            afterSwitch.DetectedLanguage,
            switchTimer.ElapsedMilliseconds,
            sameTimer.ElapsedMilliseconds,
            Passed: afterSwitch.RecognitionLanguage == requested &&
                again.RecognitionLanguage == requested &&
                string.Equals(afterSwitch.DetectedLanguage, expectedDetected, StringComparison.OrdinalIgnoreCase),
            AfterSwitchEngineId: afterSwitch.EngineId,
            AfterSwitchUsedFallback: afterSwitch.UsedFallback,
            SameLanguageEngineId: again.EngineId,
            SameLanguageUsedFallback: again.UsedFallback));
    }

    // A TAKE THAT NAMES NO LANGUAGE RUNS IN THE LOAD-TIME ONE, never in the previous take's. The engine was
    // built on "auto"; after a French take, an omitted language must come back as "auto" and detect again.
    current = "fr";
    _ = await TranscribeAsync(engine, multilingual["fr"][0].Samples);
    current = null;
    var omitted = await TranscribeAsync(engine, multilingual["fr"][0].Samples);
    results.Add(new LanguageSwitchResult(
        "(omitted after fr)",
        omitted.RecognitionLanguage,
        omitted.DetectedLanguage,
        0,
        0,
        Passed: omitted.RecognitionLanguage == "auto" &&
            string.Equals(omitted.DetectedLanguage, "fr", StringComparison.OrdinalIgnoreCase),
        AfterSwitchEngineId: omitted.EngineId,
        AfterSwitchUsedFallback: omitted.UsedFallback));

    return results;
}

// The worker says which language it used, so a setting that never arrived fails here.
static async Task<LanguageResult> MeasureLanguageAsync(
    RuntimeWorkerTranscriptionEngine engine,
    string expectedLanguage,
    MultilingualFixture fixture,
    string setting)
{
    var timer = Stopwatch.StartNew();
    var transcript = await TranscribeAsync(engine, fixture.Samples);
    timer.Stop();
    var expected = Words(fixture.ExpectedText);
    var actual = Words(transcript.Text);
    var editDistance = LevenshteinDistance(expected, actual);
    var wordErrorRate = expected.Length == 0
        ? actual.Length == 0 ? 0 : 1
        : editDistance / (double)expected.Length;
    var detected = string.Equals(
        transcript.DetectedLanguage,
        expectedLanguage,
        StringComparison.OrdinalIgnoreCase);
    return new LanguageResult(
        expectedLanguage,
        fixture.Row,
        fixture.Samples.Length * 1_000L / sampleRate,
        timer.ElapsedMilliseconds,
        detected,
        expected.Length,
        actual.Length,
        editDistance,
        wordErrorRate,
        Passed: detected && transcript.RecognitionLanguage == setting && wordErrorRate <= 0.35,
        ReportedEngineId: transcript.EngineId,
        UsedFallback: transcript.UsedFallback,
        LanguageUsed: transcript.RecognitionLanguage);
}

static IReadOnlyList<LanguageCorpusSummary> SummarizeLanguageResults(
    IReadOnlyList<LanguageResult> results) => results
        .GroupBy(result => result.ExpectedLanguage, StringComparer.Ordinal)
        .Select(group =>
        {
            var referenceWords = group.Sum(result => result.ReferenceWordCount);
            var editDistance = group.Sum(result => result.EditDistance);
            return new LanguageCorpusSummary(
                group.Key,
                RowCount: group.Count(),
                PassedRows: group.Count(result => result.Passed),
                LanguageDetectedRows: group.Count(result => result.LanguageDetected),
                ReferenceWordCount: referenceWords,
                EditDistance: editDistance,
                AggregateWordErrorRate: referenceWords == 0
                    ? 0
                    : editDistance / (double)referenceWords,
                // The worker reports fallback separately from accuracy. A failed start has no
                // transcript and stays unknown; neither a good sentence nor null proves primary execution.
                ReportedPrimaryRows: group.Count(result => result.UsedFallback is false),
                FallbackRows: group.Count(result => result.UsedFallback is true),
                UnknownExecutionRows: group.Count(result => result.UsedFallback is null));
        })
        .OrderBy(result => result.ExpectedLanguage, StringComparer.Ordinal)
        .ToArray();

static async Task<ClipResult> MeasureAsync(
    RuntimeWorkerTranscriptionEngine engine,
    float[] samples,
    string? requiredPhrase,
    bool checkWordTimes)
{
    var timer = Stopwatch.StartNew();
    var transcript = await TranscribeAsync(engine, samples);
    timer.Stop();
    var duration = TimeSpan.FromSeconds(samples.Length / (double)sampleRate);
    // A second pass, not timed: a file's words, each with an end measured in the audio. A segment the
    // library could not place comes with the model's estimate and fails this.
    var timed = checkWordTimes ? await engine.TranscribeAsync(Take(samples, wordTimes: true)) : null;
    bool? timingsValid = timed is null
        ? null
        : timed.TokenTimings is { Count: > 0 } timings &&
            timings.All(timing =>
                timing.EndMeasured &&
                timing.Start >= TimeSpan.Zero &&
                timing.End >= timing.Start &&
                timing.End <= duration);
    var phrasePresent = requiredPhrase is null ||
        transcript.Text.Contains(requiredPhrase, StringComparison.OrdinalIgnoreCase);
    var languageDetected = string.Equals(transcript.DetectedLanguage, "en", StringComparison.OrdinalIgnoreCase);
    return new ClipResult(
        samples.Length * 1_000L / sampleRate,
        timer.ElapsedMilliseconds,
        !string.IsNullOrWhiteSpace(transcript.Text),
        phrasePresent,
        languageDetected,
        timed?.TokenTimings?.Count ?? 0,
        timingsValid,
        !transcript.UsedFallback,
        Passed: !string.IsNullOrWhiteSpace(transcript.Text) &&
            phrasePresent && languageDetected && timingsValid != false);
}

static Task<Transcript> TranscribeAsync(
    RuntimeWorkerTranscriptionEngine engine,
    float[] samples,
    CancellationToken cancellationToken = default) => engine.TranscribeAsync(Take(samples), cancellationToken);

static bool IsProcessRunning(int processId)
{
    try
    {
        using var process = Process.GetProcessById(processId);
        return !process.HasExited;
    }
    catch (ArgumentException)
    {
        return false;
    }
}

static string[] Words(string text) =>
    text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
        .Select(word => new string(word
            .Where(char.IsLetterOrDigit)
            .Select(char.ToLowerInvariant)
            .ToArray()))
        .Where(word => word.Length > 0)
        .ToArray();

static int LevenshteinDistance(IReadOnlyList<string> left, IReadOnlyList<string> right)
{
    var previous = Enumerable.Range(0, right.Count + 1).ToArray();
    var current = new int[right.Count + 1];
    for (var leftIndex = 1; leftIndex <= left.Count; leftIndex++)
    {
        current[0] = leftIndex;
        for (var rightIndex = 1; rightIndex <= right.Count; rightIndex++)
        {
            var substitution = string.Equals(
                left[leftIndex - 1],
                right[rightIndex - 1],
                StringComparison.Ordinal) ? 0 : 1;
            current[rightIndex] = Math.Min(
                Math.Min(current[rightIndex - 1] + 1, previous[rightIndex] + 1),
                previous[rightIndex - 1] + substitution);
        }

        (previous, current) = (current, previous);
    }

    return previous[right.Count];
}

string? Option(string name)
{
    var at = Array.FindIndex(args, argument => argument.Equals(name, StringComparison.OrdinalIgnoreCase));
    return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
}

static float[] ReadWaveFile(string path)
{
    var bytes = File.ReadAllBytes(path);
    byte[]? format = null;
    var position = 12;
    while (position + 8 <= bytes.Length)
    {
        var chunkId = bytes.AsSpan(position, 4);
        var chunkSize = BitConverter.ToInt32(bytes, position + 4);
        position += 8;
        if (chunkId.SequenceEqual("fmt "u8))
        {
            format = bytes.AsSpan(position, chunkSize).ToArray();
        }
        else if (chunkId.SequenceEqual("data"u8) && format is { Length: >= 16 })
        {
            var audioFormat = BitConverter.ToInt16(format, 0);
            var channels = BitConverter.ToInt16(format, 2);
            var sourceRate = BitConverter.ToInt32(format, 4);
            var bitsPerSample = BitConverter.ToInt16(format, 14);
            var bytesPerSample = bitsPerSample / 8;
            var sampleCount = chunkSize / bytesPerSample / channels;
            var samples = new float[sampleCount];
            for (var index = 0; index < sampleCount; index++)
            {
                var sampleOffset = position + (index * bytesPerSample * channels);
                samples[index] = audioFormat switch
                {
                    1 when bitsPerSample == 16 => BitConverter.ToInt16(bytes, sampleOffset) / 32768f,
                    7 when bitsPerSample == 8 => DecodeMuLaw(bytes[sampleOffset]),
                    _ => throw new InvalidDataException("The Whisper fixture uses an unsupported codec."),
                };
            }

            return sourceRate == sampleRate ? samples : Resample(samples, sourceRate, sampleRate);
        }

        position += chunkSize + (chunkSize % 2);
    }

    throw new InvalidDataException("The Whisper fixture has no supported audio data.");
}

static IReadOnlyDictionary<string, IReadOnlyList<MultilingualFixture>> LoadMultilingualFixtures(
    string repositoryRoot)
{
    const string expectedRevision = "40ce77cb32a384e4d50a568e1ec39ac804019d33";
    var expectedRows = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal)
    {
        ["en-US"] = [0],
        ["fr-FR"] = [0],
        ["de-DE"] = [0, 100, 200, 300, 400],
        ["es-ES"] = [0, 100, 200, 300, 400],
    };
    var reviewedEvaluationReferences =
        new Dictionary<(string Config, int Row), (string EvaluationTranscription, string ReferenceStatus)>
        {
            [("en-US", 0)] = (
                "I would like to set up a joint account with my partner. How do I proceed with doing that?",
                "source-reference-ends-at-7s-two-engine-timestamp-review"),
            [("de-DE", 100)] = (
                "Guten Tag, ich möchte eine Lastschrift aufgeben und hätte diesbezüglich noch ein paar Fragen. Zum Beispiel wüsste ich gerne, wie lange es ungefähr dauert, bis mein Geld bei dem Empfänger ankommt. Und ich würde auch gerne wissen, ob da irgendwelche Gebühren anfallen für mich oder für den Empfänger.",
                "source-reference-truncated-at-11.6s-two-pack-two-mode-timestamp-review"),
            [("es-ES", 0)] = (
                "Hola, buenas. A ver, tengo un problema con vuestra aplicación. Resulta que quiero hacer una transferencia bancaria a una cuenta conocida, pero me da error la aplicación. A ver qué puede ser.",
                "source-reference-truncated-at-10.1s-two-pack-two-mode-timestamp-review"),
            [("de-DE", 200)] = (
                "Guten Tag, ich habe Probleme mit meiner Karte und zwar wird sie bei Bezahlung abgelehnt. Können Sie mir da weiterhelfen? Danke.",
                "source-reference-replaced-three-engine-family-review"),
        };
    // Whisper takes this short phone clip for another language on Auto, with the old engine and with this one
    // (#558). A person who gets that sets the language, so the set run must pass; Auto is printed only.
    var languageMustBeSet = new HashSet<(string Config, int Row)> { ("de-DE", 0) };
    var fixtureDirectory = Path.Combine(repositoryRoot, "tools", "whisper-uat", "fixtures");
    var manifestPath = Path.Combine(fixtureDirectory, "manifest.json");
    var manifest = JsonSerializer.Deserialize<FixtureManifest>(
        File.ReadAllText(manifestPath),
        new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ??
        throw new InvalidDataException("The Whisper fixture manifest is invalid.");
    if (!string.Equals(manifest.Dataset, "PolyAI/minds14", StringComparison.Ordinal) ||
        !string.Equals(manifest.DatasetRevision, expectedRevision, StringComparison.Ordinal) ||
        !string.Equals(manifest.License, "CC-BY-4.0", StringComparison.Ordinal) ||
        !string.Equals(
            manifest.Source,
            "https://huggingface.co/datasets/PolyAI/minds14",
            StringComparison.Ordinal) ||
        manifest.Fixtures.Count != expectedRows.Sum(entry => entry.Value.Count))
    {
        throw new InvalidDataException("The Whisper fixture manifest provenance is not approved.");
    }

    var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var seenRows = expectedRows.Keys.ToDictionary(
        config => config,
        _ => new HashSet<int>(),
        StringComparer.Ordinal);
    var loaded = new Dictionary<string, List<MultilingualFixture>>(StringComparer.Ordinal);
    foreach (var fixture in manifest.Fixtures)
    {
        if (!expectedRows.TryGetValue(fixture.Config, out var allowedRows) ||
            !allowedRows.Contains(fixture.Row) ||
            !string.Equals(fixture.Split, "train", StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(fixture.Transcription) ||
            !string.Equals(
                fixture.File,
                $"{fixture.Config}-row{fixture.Row}.wav",
                StringComparison.Ordinal) ||
            !seenFiles.Add(fixture.File) ||
            !seenRows[fixture.Config].Add(fixture.Row))
        {
            throw new InvalidDataException("The Whisper fixture manifest contains an unexpected row.");
        }

        if (reviewedEvaluationReferences.TryGetValue(
                (fixture.Config, fixture.Row),
                out var reviewedEvaluationReference))
        {
            if (!string.Equals(
                    fixture.EvaluationTranscription,
                    reviewedEvaluationReference.EvaluationTranscription,
                    StringComparison.Ordinal) ||
                !string.Equals(
                    fixture.ReferenceStatus,
                    reviewedEvaluationReference.ReferenceStatus,
                    StringComparison.Ordinal))
            {
                throw new InvalidDataException("A reviewed evaluation reference has drifted.");
            }
        }
        else if (!string.IsNullOrWhiteSpace(fixture.EvaluationTranscription) ||
                 !string.IsNullOrWhiteSpace(fixture.ReferenceStatus))
        {
            throw new InvalidDataException("An unreviewed evaluation reference was added to the fixture manifest.");
        }

        var path = Path.Combine(fixtureDirectory, fixture.File);
        var file = new FileInfo(path);
        if (!file.Exists || file.Length is <= 0 or > 1_000_000)
        {
            throw new InvalidDataException("A Whisper fixture is missing or too large.");
        }

        using var stream = file.OpenRead();
        var actualHash = Convert.ToHexString(SHA256.HashData(stream));
        if (!string.Equals(actualHash, fixture.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("A Whisper fixture hash does not match its manifest.");
        }

        var language = fixture.Config[..2];
        if (!loaded.TryGetValue(language, out var languageFixtures))
        {
            languageFixtures = [];
            loaded.Add(language, languageFixtures);
        }

        languageFixtures.Add(new MultilingualFixture(
            fixture.Row,
            ReadWaveFile(path),
            fixture.EvaluationTranscription ?? fixture.Transcription,
            languageMustBeSet.Contains((fixture.Config, fixture.Row))));
    }

    if (expectedRows.Any(entry => !seenRows[entry.Key].SetEquals(entry.Value)))
    {
        throw new InvalidDataException("The Whisper fixture manifest is incomplete.");
    }

    return loaded.ToDictionary(
        entry => entry.Key,
        entry => (IReadOnlyList<MultilingualFixture>)entry.Value.OrderBy(value => value.Row).ToArray(),
        StringComparer.Ordinal);
}

static float DecodeMuLaw(byte value)
{
    var decoded = (byte)~value;
    var sign = (decoded & 0x80) == 0 ? 1 : -1;
    var exponent = (decoded >> 4) & 0x07;
    var mantissa = decoded & 0x0F;
    var magnitude = (((mantissa << 3) + 0x84) << exponent) - 0x84;
    return sign * magnitude / 32768f;
}

static float[] Resample(float[] source, int sourceRate, int destinationRate)
{
    var destinationLength = checked((int)Math.Round(
        source.Length * (destinationRate / (double)sourceRate)));
    var destination = new float[destinationLength];
    for (var index = 0; index < destinationLength; index++)
    {
        var sourcePosition = index * (sourceRate / (double)destinationRate);
        var lower = Math.Min((int)sourcePosition, source.Length - 1);
        var upper = Math.Min(lower + 1, source.Length - 1);
        var fraction = sourcePosition - lower;
        destination[index] = (float)(source[lower] + ((source[upper] - source[lower]) * fraction));
    }

    return destination;
}

static string FindRepositoryRoot(string startDirectory)
{
    var directory = new DirectoryInfo(startDirectory);
    while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EnviousWispr.Windows.slnx")))
    {
        directory = directory.Parent;
    }

    return directory?.FullName ?? throw new DirectoryNotFoundException(
        "The repository root could not be located.");
}

internal sealed record ClipResult(
    long AudioMilliseconds,
    long TranscriptionMilliseconds,
    bool HasText,
    bool PhrasePresent,
    bool LanguageDetected,
    int TimingCount,
    bool? TimingsValid,
    bool PrimaryProviderUsed,
    bool Passed);

internal sealed record WindowCheck(string Name, int Windows, int SegmentsInWindows, int Segments);

internal sealed record SessionCheck(
    string Provider,
    bool EnglishSameAsNew,
    bool GermanSameAsNew,
    bool EnglishAfterGermanSameAsNew,
    bool CancellationObserved,
    bool AfterCancelSameAsNew,
    bool Passed);

internal sealed record WindowRun(string Provider, IReadOnlyList<WindowCheck> Windows, bool Passed);

internal sealed record ProviderResult(
    string Provider,
    long LoadMilliseconds,
    bool Started,
    ClipResult? Clip10,
    ClipResult? Clip20,
    ClipResult? Clip94,
    bool CancellationObserved,
    long CancellationMilliseconds,
    bool WorkerRemovedAfterCancellation,
    IReadOnlyList<LanguageResult> Multilingual,
    IReadOnlyList<LanguageCorpusSummary> MultilingualSummary,
    bool Passed);

internal sealed record LanguageSwitchResult(
    string Requested,
    string? RecognitionLanguage,
    string? DetectedLanguage,
    long AfterSwitchMilliseconds,
    long SameLanguageMilliseconds,
    bool Passed,
    string? AfterSwitchEngineId = null,
    bool? AfterSwitchUsedFallback = null,
    string? SameLanguageEngineId = null,
    bool? SameLanguageUsedFallback = null);

internal sealed record MultilingualFixture(int Row, float[] Samples, string ExpectedText, bool LanguageMustBeSet);

internal sealed record FixtureManifest(
    string Dataset,
    string DatasetRevision,
    string License,
    string Source,
    IReadOnlyList<FixtureManifestEntry> Fixtures);

internal sealed record FixtureManifestEntry(
    string File,
    string Config,
    string Split,
    int Row,
    string Transcription,
    string Sha256,
    string? EvaluationTranscription = null,
    string? ReferenceStatus = null);

internal sealed record LanguageResult(
    string ExpectedLanguage,
    int Row,
    long AudioMilliseconds,
    long TranscriptionMilliseconds,
    bool LanguageDetected,
    int ReferenceWordCount,
    int ActualWordCount,
    int EditDistance,
    double WordErrorRate,
    bool Passed,
    string? ReportedEngineId = null,
    bool? UsedFallback = null,
    string? LanguageUsed = null,
    bool ReportOnly = false);

internal sealed record LanguageCorpusSummary(
    string ExpectedLanguage,
    int RowCount,
    int PassedRows,
    int LanguageDetectedRows,
    int ReferenceWordCount,
    int EditDistance,
    double AggregateWordErrorRate,
    int ReportedPrimaryRows,
    int FallbackRows,
    int UnknownExecutionRows);
