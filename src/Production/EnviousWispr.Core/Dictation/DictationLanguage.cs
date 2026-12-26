using EnviousWispr.Core.Diagnostics;
using EnviousWispr.Core.Errors;

namespace EnviousWispr.Core.Dictation;

/// <summary>
/// Holds one dictation to one language while it is read in pieces with the language on automatic. The engine picks a
/// language for every piece on its own, so a short or noisy piece can come back in a language nobody spoke. A piece
/// that disagrees with the rest, and that the engine is not sure of, is read once more in the dictation's language.
/// One instance per reading of one dictation. Ref: #598.
/// </summary>
/// <remarks>
/// Only a reading that carries a certainty counts, which is automatic language on an engine that reports one: a locked
/// language and the other engines pass through untouched. The second reading is a limb: with no words, words cut short,
/// a refusal or no time left, the first one is typed.
/// </remarks>
public sealed class DictationLanguage
{
    // A piece counts toward the dictation's language when the engine was at least this sure of it.
    private const double SureEnoughToCount = 0.95;

    // A piece in another language stands when the engine was at least this sure of it,
    private const double SureEnoughToStand = 0.97;

    // or when the piece before was heard in the same language and both were at least this sure.
    private const double SureEnoughTwiceInARow = 0.5;

    // A second reading gets twice what the first took, at least the floor. It is not started when that is more than the
    // longest, or than what is left of the allowance all of one dictation's share: the release limit starts at 3 minutes.
    private static readonly TimeSpan ShortestLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LongestSecondReading = TimeSpan.FromSeconds(40);
    private static readonly TimeSpan SecondReadingsAllowance = TimeSpan.FromSeconds(60);

    private readonly TimeProvider _time;
    private Dictionary<string, long> _heard = [];   // Samples of sure speech, by the language first heard.
    private Dictionary<string, long> _typed = [];   // Samples of typed pieces, by the language they were typed in.
    private (string? Language, double Certainty) _before;
    private TimeSpan _secondReadings;

    public DictationLanguage(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <summary>The same so far, and separate from here on: for a reading that may be thrown away.</summary>
    public DictationLanguage Copy() => new(_time)
    {
        _heard = new(_heard),
        _typed = new(_typed),
        _before = _before,
        _secondReadings = _secondReadings,
    };

    /// <summary>The words to type for one piece: its reading, or a second one in the dictation's language.</summary>
    public async Task<Transcript> ReadAsync(
        CapturedAudio piece,
        Func<CapturedAudio, CancellationToken, Task<Transcript>> read,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(piece);
        ArgumentNullException.ThrowIfNull(read);
        using var dictation = DictationScope.Begin(piece.SessionId.Value);
        var started = _time.GetTimestamp();
        var first = await read(piece, cancellationToken).ConfigureAwait(false);
        var took = _time.GetElapsedTime(started);
        if (string.IsNullOrWhiteSpace(first.Text))
        {
            return first;
        }

        if (first.DetectedLanguage is not { } heard || first.DetectedLanguageConfidence is not { } certainty)
        {
            _before = default;
            return first;
        }

        var main = _heard.Count == 0 ? null : _heard.MaxBy(pair => pair.Value).Key;
        var stands = main is null || heard == main || certainty >= SureEnoughToStand ||
            (heard == _before.Language && certainty >= SureEnoughTwiceInARow && _before.Certainty >= SureEnoughTwiceInARow);
        var typed = stands
            ? first
            : await ReadAgainAsync(piece with { Language = main }, first, took, read, cancellationToken)
                .ConfigureAwait(false);

        if (certainty >= SureEnoughToCount)
        {
            _heard[heard] = _heard.GetValueOrDefault(heard) + piece.Samples.Length;
        }

        var language = typed.DetectedLanguage ?? heard;
        _typed[language] = _typed.GetValueOrDefault(language) + piece.Samples.Length;
        _before = (heard, certainty);
        return typed;
    }

    /// <summary>The whole dictation's result, carrying the language most of what was typed is in.</summary>
    public Transcript Stamp(Transcript whole)
    {
        ArgumentNullException.ThrowIfNull(whole);
        return _typed.Count == 0
            ? whole
            : whole with
            {
                DetectedLanguage = _typed.MaxBy(pair => pair.Value).Key,
                // Two languages in one dictation are no evidence for locking either of them.
                DetectedLanguageConfidence = _typed.Count > 1 ? 0 : whole.DetectedLanguageConfidence,
            };
    }

    private async Task<Transcript> ReadAgainAsync(
        CapturedAudio piece,
        Transcript first,
        TimeSpan took,
        Func<CapturedAudio, CancellationToken, Task<Transcript>> read,
        CancellationToken cancellationToken)
    {
        using var dictation = DictationScope.Begin(piece.SessionId.Value);
        cancellationToken.ThrowIfCancellationRequested();
        var limit = took + took > ShortestLimit ? took + took : ShortestLimit;
        if (limit > LongestSecondReading || _secondReadings + limit > SecondReadingsAllowance)
        {
            return first;
        }

        using var timer = new CancellationTokenSource(limit, _time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        var started = _time.GetTimestamp();
        try
        {
            var second = await read(piece, either.Token).ConfigureAwait(false);
            // RecognitionLanguage says what the person chose, and that is still automatic.
            return string.IsNullOrWhiteSpace(second.Text) || second.CutShort
                ? first
                : second with { RecognitionLanguage = first.RecognitionLanguage };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return first;
        }
        catch (TranscriptionEngineException exception) when (
            exception.Error.Code != AppErrorCode.RuntimeWorkerFailed &&
            exception.Error.Stage != AppErrorStage.RuntimeWorker)
        {
            // A speech process that died is passed on, so the usual recovery reads the take again.
            return first;
        }
        finally
        {
            _secondReadings += _time.GetElapsedTime(started);
        }
    }
}
