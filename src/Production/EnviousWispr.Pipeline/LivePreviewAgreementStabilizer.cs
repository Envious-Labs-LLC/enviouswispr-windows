using System.Text;
using EnviousWispr.Core.Audio;
using EnviousWispr.Core.Dictation;
using EnviousWispr.PostProcessing;

namespace EnviousWispr.Pipeline;

/// <summary>Thread-safe snapshot of committed streaming progress shared with live preview.</summary>
public sealed record StreamingProgressSnapshot(
    DictationSessionId SessionId,
    int CommittedThroughSample,
    string CommittedPrefix)
{
    public StreamingProgressSnapshot(Guid sessionValue, int committedThroughSample, string committedPrefix)
        : this(new Core.Dictation.DictationSessionId(sessionValue), committedThroughSample, committedPrefix)
    {
    }
}

/// <summary>
/// UFAL <c>LocalAgreement-2</c> word-unit stabilizer for live preview over a rolling window,
/// anchored behind any streaming quiet-valley chunks already finalized by ASR.
/// </summary>
public sealed class LivePreviewAgreementStabilizer
{
    public readonly record struct WordUnit(string RawSegment, string Key);

    private int _lastAnchoredSample;
    private string _anchoredPrefix = string.Empty;
    private readonly List<WordUnit> _agreedTail = [];
    private List<WordUnit> _previousHypothesis = [];
    private TimeSpan? _previousHeardAt;
    private readonly TimeSpan _agreementSpan;

    /// <summary>Recording time that must separate two hypotheses before their agreement locks a word.</summary>
    /// <remarks>
    /// AGREEMENT IS EVIDENCE ONLY WHEN THE SECOND PASS HEARD SOMETHING NEW. Two passes half a second
    /// apart decode nearly the same audio and agree on a half-heard word, which then never changes
    /// again. Faster updates (#497) still show every new word at once; only the locking waits.
    /// </remarks>
    public static readonly TimeSpan DefaultAgreementSpan = TimeSpan.FromMilliseconds(2_400);

    /// <summary>After this much recording since the last wordless pass, the first words show whether or
    /// not two passes agree.</summary>
    /// <remarks>A slow engine's second pass is seconds away, and nothing on screen reads as broken.</remarks>
    public static readonly TimeSpan OpeningHoldLimit = TimeSpan.FromSeconds(3);

    private readonly bool _holdOpeningWords;
    private readonly bool _holdNewestWord;
    private bool _opened;
    private TimeSpan _silentUntil;
    private string? _openingKey;
    private List<WordUnit> _lastUnlocked = [];

    /// <param name="holdOpeningWords">Show nothing until two passes agree on the first word: a guess from
    /// a fraction of a second of audio is often a different sentence.</param>
    /// <param name="holdNewestWord">Leave the newest unlocked word off until the next pass repeats it, for
    /// an engine that rewrites its last word on most passes.</param>
    public LivePreviewAgreementStabilizer(
        TimeSpan? agreementSpan = null,
        bool holdOpeningWords = false,
        bool holdNewestWord = false)
    {
        _agreementSpan = agreementSpan ?? DefaultAgreementSpan;
        _holdOpeningWords = holdOpeningWords;
        _holdNewestWord = holdNewestWord;
    }

    public IReadOnlyList<WordUnit> AgreedTail => _agreedTail;

    public string AnchoredPrefix => _anchoredPrefix;

    public int LastAnchoredSample => _lastAnchoredSample;

    /// <summary>
    /// Advances stabilization with a newly decoded trailing hypothesis and optional committed-prefix mark.
    /// </summary>
    /// <param name="heardAt">How far into the recording this hypothesis heard; null locks on any two calls.</param>
    public string Stabilize(
        string rawTrailingHypothesis,
        string? committedPrefix = null,
        int committedThroughSample = 0,
        TimeSpan? heardAt = null)
    {
        if (committedThroughSample > _lastAnchoredSample)
        {
            _lastAnchoredSample = committedThroughSample;
            _anchoredPrefix = committedPrefix?.Trim() ?? string.Empty;
            // Committed chunks moved out of the trailing preview slice; start trailing agreement fresh.
            _agreedTail.Clear();
            _previousHypothesis.Clear();
            _previousHeardAt = null;
            _lastUnlocked = [];
        }
        else if (!string.IsNullOrWhiteSpace(committedPrefix) && string.IsNullOrEmpty(_anchoredPrefix))
        {
            _anchoredPrefix = committedPrefix.Trim();
        }

        var units = TokenizeUnits(rawTrailingHypothesis);
        if (units.Count == 0)
        {
            _silentUntil = heardAt ?? _silentUntil;
            var fallbackTail = JoinUnits(_agreedTail);
            return CombineAnchoredAndTail(_anchoredPrefix, fallbackTail);
        }

        if (_holdOpeningWords && !_opened)
        {
            _opened = _anchoredPrefix.Length > 0 || heardAt - _silentUntil >= OpeningHoldLimit ||
                string.Equals(units[0].Key, _openingKey, StringComparison.Ordinal);
            _openingKey = units[0].Key;
        }

        var cut = ComputeCommittedCutIndex(_agreedTail, units, _previousHypothesis);
        var fresh = units.GetRange(cut, units.Count - cut);

        // TOO SOON TO LOCK: show the newest words and keep the older hypothesis as the witness.
        if (heardAt is { } now &&
            _previousHeardAt is { } witnessed &&
            _previousHypothesis.Count > 0 &&
            now - witnessed < _agreementSpan)
        {
            return Shown(fresh);
        }

        var agreed = 0;
        while (agreed < fresh.Count &&
               agreed < _previousHypothesis.Count &&
               string.Equals(fresh[agreed].Key, _previousHypothesis[agreed].Key, StringComparison.Ordinal))
        {
            agreed++;
        }

        for (var i = 0; i < agreed; i++)
        {
            _agreedTail.Add(fresh[i]);
        }

        _previousHypothesis = fresh.GetRange(agreed, fresh.Count - agreed);
        _previousHeardAt = heardAt;

        // The newest-word check compares by position, so the words that just locked leave that list too.
        _lastUnlocked.RemoveRange(0, Math.Min(agreed, _lastUnlocked.Count));

        return Shown(_previousHypothesis);
    }

    // DISPLAY ONLY: what is locked, and what the next pass is compared with, never changes here.
    private string Shown(List<WordUnit> unlocked)
    {
        if (_holdOpeningWords && !_opened)
        {
            _lastUnlocked = [.. unlocked];
            return _anchoredPrefix;
        }

        var shown = new List<WordUnit>(unlocked);
        var newest = shown.Count - 1;
        if (_holdNewestWord && newest >= 0 &&
            !(newest < _lastUnlocked.Count &&
              string.Equals(_lastUnlocked[newest].Key, shown[newest].Key, StringComparison.Ordinal)))
        {
            shown.RemoveAt(newest);
        }

        _lastUnlocked = [.. unlocked];

        // A FULL STOP ON A WORD STILL BEING SPOKEN comes and goes on each pass, so the open end of
        // the text carries none until the word locks or more words follow it.
        if (shown.Count > 0)
        {
            var last = shown[^1];
            shown[^1] = last with { RawSegment = last.RawSegment.TrimEnd(SentenceEnds) };
        }

        return CombineAnchoredAndTail(_anchoredPrefix, JoinUnits(_agreedTail, shown));
    }

    private static readonly char[] SentenceEnds = ['.', '?', '!', '。', '？', '！'];

    internal static int ComputeCommittedCutIndex(
        IReadOnlyList<WordUnit> committed,
        IReadOnlyList<WordUnit> hypothesis,
        IReadOnlyList<WordUnit>? previousHypothesis = null)
    {
        if (committed.Count == 0 || hypothesis.Count == 0)
        {
            return 0;
        }

        // Exact prefix match first (most common rolling decode case).
        var maxPrefix = Math.Min(committed.Count, hypothesis.Count);
        var exact = 0;
        while (exact < maxPrefix &&
               string.Equals(committed[exact].Key, hypothesis[exact].Key, StringComparison.Ordinal))
        {
            exact++;
        }

        if (exact == committed.Count)
        {
            return exact;
        }

        // When committed words were revised (including the single-word case), check whether the word
        // immediately after committed.Count aligns with the previous unconfirmed hypothesis head.
        if (previousHypothesis is { Count: > 0 } &&
            hypothesis.Count > committed.Count &&
            string.Equals(hypothesis[committed.Count].Key, previousHypothesis[0].Key, StringComparison.Ordinal))
        {
            return committed.Count;
        }

        // Allow at most 1 acoustic revision inside the already-committed head window when aligned afterwards
        // so minor revisions (e.g., "thermal" -> "formal") do not re-emit previously locked words.
        if (committed.Count >= 2 && hypothesis.Count >= committed.Count)
        {
            var matches = 0;
            for (var i = 0; i < committed.Count; i++)
            {
                if (string.Equals(committed[i].Key, hypothesis[i].Key, StringComparison.Ordinal))
                {
                    matches++;
                }
            }

            if (matches >= committed.Count - 1)
            {
                return committed.Count;
            }
        }

        // When a sliding window trimmed off older committed words, look for suffix-of-committed == prefix-of-hypothesis.
        var maxOverlap = Math.Min(committed.Count, hypothesis.Count);
        for (var overlap = maxOverlap; overlap >= 1; overlap--)
        {
            var start = committed.Count - overlap;
            var aligned = true;
            for (var i = 0; i < overlap; i++)
            {
                if (!string.Equals(committed[start + i].Key, hypothesis[i].Key, StringComparison.Ordinal))
                {
                    aligned = false;
                    break;
                }
            }

            if (aligned)
            {
                return overlap;
            }
        }

        // A SLID WINDOW WHOSE LOCKED ENDING WAS REWORDED has no exact ending to overlap, so the whole
        // hypothesis read as new and the locked words were said twice (#497). The longest shared run
        // near the end of the locked words says where the new decode has got to. LAST, so it only
        // answers where nothing exact did: a repeated phrase also matches further back.
        return CutAfterSharedRun(committed, hypothesis) ?? exact;
    }

    private const int MinimumSharedRun = 3;
    private const int MaximumRewordedTail = 4;

    private static int? CutAfterSharedRun(IReadOnlyList<WordUnit> committed, IReadOnlyList<WordUnit> hypothesis)
    {
        var longest = 0;
        int? cut = null;
        for (var i = 0; i < committed.Count; i++)
        {
            for (var j = 0; j < hypothesis.Count; j++)
            {
                var length = 0;
                while (i + length < committed.Count && j + length < hypothesis.Count &&
                       string.Equals(committed[i + length].Key, hypothesis[j + length].Key, StringComparison.Ordinal))
                {
                    length++;
                }

                var rewordedTail = committed.Count - (i + length);
                if (length >= MinimumSharedRun && rewordedTail <= MaximumRewordedTail && length > longest &&
                    FollowsLockedText(committed, i, hypothesis, j))
                {
                    longest = length;
                    cut = Math.Min(hypothesis.Count, j + length + rewordedTail);
                }
            }
        }

        return cut;
    }

    // NEW SPEECH AHEAD OF THE RUN MEANS THE SPEAKER SAID IT AGAIN, and cutting there would swallow it.
    // What precedes a resumed run must itself be mostly the locked words at the same distance back.
    private static bool FollowsLockedText(
        IReadOnlyList<WordUnit> committed,
        int committedStart,
        IReadOnlyList<WordUnit> hypothesis,
        int hypothesisStart)
    {
        if (hypothesisStart > committedStart)
        {
            return false;
        }

        var matches = 0;
        for (var back = 1; back <= hypothesisStart; back++)
        {
            if (string.Equals(committed[committedStart - back].Key, hypothesis[hypothesisStart - back].Key, StringComparison.Ordinal))
            {
                matches++;
            }
        }

        return 2 * matches >= hypothesisStart;
    }

    internal static List<WordUnit> TokenizeUnits(string? text)
    {
        var units = new List<WordUnit>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return units;
        }

        var span = text.AsSpan();
        var index = 0;
        while (index < span.Length)
        {
            var tokenStart = index;
            while (index < span.Length && char.IsWhiteSpace(span[index]))
            {
                index++;
            }

            if (index >= span.Length)
            {
                break;
            }

            var wordStart = index;
            while (index < span.Length && !char.IsWhiteSpace(span[index]))
            {
                index++;
            }

            var rawSegment = span[tokenStart..index].ToString();
            var wordSpan = span[wordStart..index];
            var key = NormalizeWordKey(wordSpan);
            if (key.Length == 0)
            {
                key = wordSpan.ToString().ToLowerInvariant();
            }

            units.Add(new WordUnit(rawSegment, key));
        }

        return units;
    }

    private static string NormalizeWordKey(ReadOnlySpan<char> token)
    {
        var start = 0;
        while (start < token.Length && char.IsPunctuation(token[start]))
        {
            start++;
        }

        var end = token.Length - 1;
        while (end >= start && char.IsPunctuation(token[end]))
        {
            end--;
        }

        if (end < start)
        {
            return string.Empty;
        }

        return token[start..(end + 1)].ToString().ToLowerInvariant();
    }

    private static string JoinUnits(IReadOnlyList<WordUnit> committed, IReadOnlyList<WordUnit>? inProgress = null)
    {
        var sb = new StringBuilder();
        AppendUnits(sb, committed);
        if (inProgress is not null)
        {
            AppendUnits(sb, inProgress);
        }

        return sb.ToString().Trim();
    }

    private static void AppendUnits(StringBuilder sb, IReadOnlyList<WordUnit> units)
    {
        foreach (var unit in units)
        {
            if (string.IsNullOrEmpty(unit.RawSegment))
            {
                continue;
            }

            var segment = unit.RawSegment;
            if (sb.Length == 0)
            {
                sb.Append(segment.TrimStart());
                continue;
            }

            var needsSpace = !char.IsWhiteSpace(sb[^1]) && !char.IsWhiteSpace(segment[0]);
            if (needsSpace)
            {
                sb.Append(' ');
            }

            sb.Append(segment);
        }
    }

    private static string CombineAnchoredAndTail(string anchored, string tail)
    {
        if (string.IsNullOrWhiteSpace(anchored))
        {
            return tail;
        }

        if (string.IsNullOrWhiteSpace(tail))
        {
            return anchored;
        }

        var acc = new StreamingTranscriptAccumulator();
        acc.Append(anchored);
        // Display only, so a word list that is not loaded yet is not waited for.
        acc.Append(tail, PieceSeamCasing.For(reading: null, SeamCasingOracleRuntime.Shared.NonBlockingOracle));
        return acc.ToString();
    }
}
