using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Errors;
using EnviousWispr.Core.Runtime;

namespace EnviousWispr.ASR;

public sealed record CohereEngineCreationResult(
    ITranscriptionEngine Engine,
    bool UsedFallback,
    AppError? DegradedError = null);

/// <summary>A graphics card engine with the same size on the processor behind it.</summary>
public sealed class CohereEngineFactory
{
    private readonly Func<CohereEngineOptions, ITranscriptionEngine> _createEngine;

    public CohereEngineFactory()
        : this(options => new CohereTranscriptionEngine(options))
    {
    }

    internal CohereEngineFactory(Func<CohereEngineOptions, ITranscriptionEngine> createEngine)
    {
        _createEngine = createEngine;
    }

    public CohereEngineCreationResult Create(
        CohereEngineOptions primary,
        CohereEngineOptions? cpuFallback = null)
    {
        ArgumentNullException.ThrowIfNull(primary);
        if (cpuFallback is { Provider: not RuntimeProviderKind.Cpu })
        {
            throw new ArgumentException("The fallback engine must use the CPU provider.", nameof(cpuFallback));
        }

        try
        {
            var primaryEngine = _createEngine(primary);
            return cpuFallback is null || primary.Provider == RuntimeProviderKind.Cpu
                ? new CohereEngineCreationResult(primaryEngine, UsedFallback: false)
                : new CohereEngineCreationResult(
                    new FallbackTranscriptionEngine(primaryEngine, () => _createEngine(cpuFallback)),
                    UsedFallback: false);
        }
        catch (TranscriptionEngineException exception) when (
            cpuFallback is not null &&
            primary.Provider != RuntimeProviderKind.Cpu &&
            exception.Error.CanRetry)
        {
            return new CohereEngineCreationResult(
                _createEngine(cpuFallback),
                UsedFallback: true,
                exception.Error);
        }
    }
}
