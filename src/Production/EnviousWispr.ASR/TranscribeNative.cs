using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace EnviousWispr.ASR;

/// <summary>
/// The part of transcribe.h this app calls, for transcribe.cpp 0.6.0. What ships is our fork's
/// Windows build, which adds Cohere's repeat guard and progress, and for Whisper the confidence of a
/// detected language and the segment count of each window. Cohere's progress function is still looked
/// up first, so the maker's build also loads for Cohere. Whisper needs our build, and says so when
/// it opens a model. Ref: #519, #544, #547.
/// </summary>
/// <remarks>
/// There is no .NET binding upstream. The library is checked at load: its version, and the size of
/// every struct passed to it, so another build fails there instead of corrupting memory.
/// </remarks>
internal static class TranscribeNative
{
    public const string ExpectedVersion = "0.6.0";
    public const int BackendCpu = 1;
    public const int BackendVulkan = 3;
    /// <summary>No time marks: one segment for the whole run.</summary>
    public const int TimestampsNone = 0;
    public const int TimestampsSegment = 2;
    public const int TimestampsWord = 3;

    private const string Library = "transcribe";
    private const int ModelLoadParamsAbi = 0;
    private const int SessionParamsAbi = 1;
    private const int RunParamsAbi = 2;
    private const int SegmentAbi = 6;
    private const int WordAbi = 7;
    private const int SpeakerSegmentAbi = 14;

    private static readonly string[] WhisperExports =
    [
        "transcribe_whisper_set_progress_callback",
        "transcribe_whisper_get_detected_language_logprob",
        "transcribe_get_whisper_chunk_count",
        "transcribe_get_whisper_chunk_trace",
        "transcribe_get_whisper_chunk_segment_count",
    ];

    private static readonly object Gate = new();
    private static nint _library;
    private static nint _resolving;
    private static bool _resolverSet;

    [StructLayout(LayoutKind.Sequential)]
    public struct ModelLoadParams
    {
        public ulong StructSize;
        public int Backend;
        public nint Device;
        public byte NoMmap;
        public byte MetadataOnly;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SessionParams
    {
        public ulong StructSize;
        public int Threads;
        public int KvType;
        public int ContextLength;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RunParams
    {
        public ulong StructSize;
        public int Task;
        public int Timestamps;
        public int Punctuation;
        public int InverseTextNormalization;
        public int Diarize;
        public nint Language;
        public nint TargetLanguage;
        public byte KeepSpecialTags;
        public nint Family;
        public int SpeculativeDrafts;
        public nint Vocabulary;
        public int VocabularyCount;
        public nint Prompt;
        public nint Prefix;
        public int TranscriptStyle;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SegmentRow
    {
        public ulong StructSize;
        public long StartMs;
        public long EndMs;
        public int FirstWord;
        public int WordCount;
        public int FirstToken;
        public int TokenCount;
        public nint Text;
        public int SpeakerId;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WordRow
    {
        public ulong StructSize;
        public long StartMs;
        public long EndMs;
        public int SegmentIndex;
        public int FirstToken;
        public int TokenCount;
        public nint Text;
    }

    // The library writes only the fields that fit in StructSize, so this struct needs no size check.
    [StructLayout(LayoutKind.Sequential)]
    public struct WhisperWindowTrace
    {
        public ulong StructSize;
        public long StartMs;
        public long EndMs;
        public float TemperatureUsed;
        public float CompressionRatio;
        public float AverageLogProbability;
        public float NoSpeechProbability;
        public byte NoSpeechTriggered;
        public int Fallbacks;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SpeakerSegmentRow
    {
        public ulong StructSize;
        public long StartMs;
        public long EndMs;
        public int SpeakerId;
        public float Confidence;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    public delegate bool AbortCallback(nint userData);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void ProgressCallback(long doneSamples, long totalSamples, nint userData);

    /// <summary>Loads the library from that folder and registers its backends, once per process.</summary>
    public static void Initialize(string libraryDirectory)
    {
        lock (Gate)
        {
            if (_library != nint.Zero)
            {
                return;
            }

            var path = Path.Combine(Path.GetFullPath(libraryDirectory), "transcribe.dll");
            if (!File.Exists(path))
            {
                throw new TranscribeLibraryException("transcribe.dll is not in the library folder.");
            }

            var library = NativeLibrary.Load(
                path,
                Assembly.GetExecutingAssembly(),
                DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32);

            // The resolver can be set only once in a process, and a refused library must leave a
            // second attempt (the processor behind the card) failing the same readable way.
            if (!_resolverSet)
            {
                NativeLibrary.SetDllImportResolver(
                    Assembly.GetExecutingAssembly(),
                    (name, _, _) => name == Library ? _resolving : nint.Zero);
                _resolverSet = true;
            }

            _resolving = library;
            var version = Marshal.PtrToStringUTF8(Version());
            if (version != ExpectedVersion)
            {
                throw new TranscribeLibraryException($"transcribe.dll is version {version}, not {ExpectedVersion}.");
            }

            CheckSize<ModelLoadParams>(ModelLoadParamsAbi);
            CheckSize<SessionParams>(SessionParamsAbi);
            CheckSize<RunParams>(RunParamsAbi);

            var status = InitBackends(Utf8(Path.GetDirectoryName(path)!));
            if (status != TranscribeStatus.Ok)
            {
                throw new TranscribeLibraryException($"transcribe_init_backends status {status}");
            }

            _library = library;
        }
    }

    /// <summary>Installs the fork's progress hook; a build without it runs without progress.</summary>
    public static void TrySetCohereProgress(nint session, ProgressCallback callback)
    {
        if (NativeLibrary.TryGetExport(_library, "transcribe_cohere_v2_set_progress_callback", out _))
        {
            _ = SetCohereProgressCallback(session, callback, nint.Zero);
        }
    }

    /// <summary>Refuses a library without what Whisper needs. Call after <see cref="Initialize"/>.</summary>
    public static void RequireWhisper()
    {
        foreach (var name in WhisperExports)
        {
            if (!NativeLibrary.TryGetExport(_library, name, out _))
            {
                throw new TranscribeLibraryException($"transcribe.dll has no {name}.");
            }
        }

        CheckSize<SegmentRow>(SegmentAbi);
        CheckSize<WordRow>(WordAbi);
    }

    /// <summary>Refuses a library without speaker detection. Call after <see cref="Initialize"/>.</summary>
    public static void RequireSpeakerDetection()
    {
        if (!NativeLibrary.TryGetExport(_library, "transcribe_diarize_stream_begin", out _))
        {
            throw new TranscribeLibraryException("transcribe.dll has no speaker detection.");
        }

        CheckSize<SpeakerSegmentRow>(SpeakerSegmentAbi);
    }

    /// <summary>A path as the library reads it: UTF-8 ending in a zero byte.</summary>
    public static byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value + '\0');

    private static void CheckSize<T>(int which)
        where T : struct
    {
        var native = (int)AbiStructSize(which);
        if (native != Marshal.SizeOf<T>())
        {
            throw new TranscribeLibraryException(
                $"transcribe.dll lays out {typeof(T).Name} in {native} bytes, not {Marshal.SizeOf<T>()}.");
        }
    }

    [DllImport(Library, EntryPoint = "transcribe_version", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint Version();

    [DllImport(Library, EntryPoint = "transcribe_abi_struct_size", CallingConvention = CallingConvention.Cdecl)]
    private static extern nuint AbiStructSize(int which);

    [DllImport(Library, EntryPoint = "transcribe_init_backends", CallingConvention = CallingConvention.Cdecl)]
    private static extern int InitBackends(byte[] directory);

    [DllImport(Library, EntryPoint = "transcribe_model_load_params_init", CallingConvention = CallingConvention.Cdecl)]
    public static extern void ModelLoadParamsInit(out ModelLoadParams parameters);

    [DllImport(Library, EntryPoint = "transcribe_model_load_file", CallingConvention = CallingConvention.Cdecl)]
    public static extern int ModelLoadFile(
        byte[] path,
        in ModelLoadParams parameters,
        out nint model);

    [DllImport(Library, EntryPoint = "transcribe_model_free", CallingConvention = CallingConvention.Cdecl)]
    public static extern void ModelFree(nint model);

    [DllImport(Library, EntryPoint = "transcribe_session_params_init", CallingConvention = CallingConvention.Cdecl)]
    public static extern void SessionParamsInit(out SessionParams parameters);

    [DllImport(Library, EntryPoint = "transcribe_session_init", CallingConvention = CallingConvention.Cdecl)]
    public static extern int SessionInit(nint model, in SessionParams parameters, out nint session);

    [DllImport(Library, EntryPoint = "transcribe_session_free", CallingConvention = CallingConvention.Cdecl)]
    public static extern void SessionFree(nint session);

    [DllImport(Library, EntryPoint = "transcribe_set_abort_callback", CallingConvention = CallingConvention.Cdecl)]
    public static extern void SetAbortCallback(nint session, AbortCallback? callback, nint userData);

    [DllImport(Library, EntryPoint = "transcribe_cohere_v2_set_progress_callback", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SetCohereProgressCallback(nint session, ProgressCallback callback, nint userData);

    [DllImport(Library, EntryPoint = "transcribe_run_params_init", CallingConvention = CallingConvention.Cdecl)]
    public static extern void RunParamsInit(out RunParams parameters);

    [DllImport(Library, EntryPoint = "transcribe_run", CallingConvention = CallingConvention.Cdecl)]
    public static extern int Run(nint session, float[] samples, int sampleCount, in RunParams parameters);

    [DllImport(Library, EntryPoint = "transcribe_full_text", CallingConvention = CallingConvention.Cdecl)]
    public static extern nint FullText(nint session);

    [DllImport(Library, EntryPoint = "transcribe_model_backend", CallingConvention = CallingConvention.Cdecl)]
    public static extern nint ModelBackend(nint model);

    [DllImport(Library, EntryPoint = "transcribe_whisper_set_progress_callback", CallingConvention = CallingConvention.Cdecl)]
    public static extern int SetWhisperProgressCallback(nint session, ProgressCallback? callback, nint userData);

    [DllImport(Library, EntryPoint = "transcribe_n_segments", CallingConvention = CallingConvention.Cdecl)]
    public static extern int SegmentCount(nint session);

    [DllImport(Library, EntryPoint = "transcribe_get_segment", CallingConvention = CallingConvention.Cdecl)]
    public static extern int GetSegment(nint session, int index, ref SegmentRow row);

    [DllImport(Library, EntryPoint = "transcribe_n_words", CallingConvention = CallingConvention.Cdecl)]
    public static extern int WordCount(nint session);

    [DllImport(Library, EntryPoint = "transcribe_get_word", CallingConvention = CallingConvention.Cdecl)]
    public static extern int GetWord(nint session, int index, ref WordRow row);

    [DllImport(Library, EntryPoint = "transcribe_detected_language", CallingConvention = CallingConvention.Cdecl)]
    public static extern nint DetectedLanguage(nint session);

    [DllImport(Library, EntryPoint = "transcribe_whisper_get_detected_language_logprob", CallingConvention = CallingConvention.Cdecl)]
    public static extern int GetDetectedLanguageLogProbability(nint session, out float logProbability);

    [DllImport(Library, EntryPoint = "transcribe_get_whisper_chunk_count", CallingConvention = CallingConvention.Cdecl)]
    public static extern int WhisperWindowCount(nint session);

    [DllImport(Library, EntryPoint = "transcribe_get_whisper_chunk_trace", CallingConvention = CallingConvention.Cdecl)]
    public static extern int GetWhisperWindow(nint session, int index, ref WhisperWindowTrace trace);

    [DllImport(Library, EntryPoint = "transcribe_get_whisper_chunk_segment_count", CallingConvention = CallingConvention.Cdecl)]
    public static extern int WhisperWindowSegmentCount(nint session, int index);

    // Speaker detection (transcribe/diarize.h). A null parameter pointer takes the library's defaults, which are
    // the offline ones the models were measured with.
    [DllImport(Library, EntryPoint = "transcribe_diarize_session_init", CallingConvention = CallingConvention.Cdecl)]
    public static extern int DiarizeSessionInit(nint model, nint parameters, out nint session);

    [DllImport(Library, EntryPoint = "transcribe_diarize_session_free", CallingConvention = CallingConvention.Cdecl)]
    public static extern void DiarizeSessionFree(nint session);

    [DllImport(Library, EntryPoint = "transcribe_diarize_stream_begin", CallingConvention = CallingConvention.Cdecl)]
    public static extern int DiarizeStreamBegin(nint session, nint parameters);

    [DllImport(Library, EntryPoint = "transcribe_diarize_stream_feed", CallingConvention = CallingConvention.Cdecl)]
    public static extern int DiarizeStreamFeed(nint session, float[] samples, int sampleCount);

    [DllImport(Library, EntryPoint = "transcribe_diarize_stream_flush", CallingConvention = CallingConvention.Cdecl)]
    public static extern int DiarizeStreamFlush(nint session);

    [DllImport(Library, EntryPoint = "transcribe_diarize_n_segments", CallingConvention = CallingConvention.Cdecl)]
    public static extern int DiarizeSegmentCount(nint session);

    [DllImport(Library, EntryPoint = "transcribe_diarize_get_segment", CallingConvention = CallingConvention.Cdecl)]
    public static extern int DiarizeGetSegment(nint session, int index, ref SpeakerSegmentRow row);
}
