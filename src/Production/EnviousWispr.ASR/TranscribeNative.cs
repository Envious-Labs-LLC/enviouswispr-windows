using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace EnviousWispr.ASR;

/// <summary>
/// The part of transcribe.h this app calls, for transcribe.cpp 0.6.0. The maker's build is what
/// ships today; our fork of it (tag ew-5414-v0.6.0.1) adds Cohere's repeat guard and progress, so
/// its extra function is looked up before it is called and its extra status may never arrive. Ref: #519.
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

    private const string Library = "transcribe";
    private const int ModelLoadParamsAbi = 0;
    private const int SessionParamsAbi = 1;
    private const int RunParamsAbi = 2;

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
    public static extern void SetAbortCallback(nint session, AbortCallback callback, nint userData);

    [DllImport(Library, EntryPoint = "transcribe_cohere_v2_set_progress_callback", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SetCohereProgressCallback(nint session, ProgressCallback callback, nint userData);

    [DllImport(Library, EntryPoint = "transcribe_run_params_init", CallingConvention = CallingConvention.Cdecl)]
    public static extern void RunParamsInit(out RunParams parameters);

    [DllImport(Library, EntryPoint = "transcribe_run", CallingConvention = CallingConvention.Cdecl)]
    public static extern int Run(nint session, float[] samples, int sampleCount, in RunParams parameters);

    [DllImport(Library, EntryPoint = "transcribe_full_text", CallingConvention = CallingConvention.Cdecl)]
    public static extern nint FullText(nint session);
}
