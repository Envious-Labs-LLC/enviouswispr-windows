using System.Globalization;
using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Meetings;
using EnviousWispr.Core.History;
using EnviousWispr.Core.Runtime;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Presentation;

/// <summary>Relative local-calendar date range filter for History diary entries.</summary>
public enum HistoryDateRangeFilter
{
    AnyTime,
    Today,
    Yesterday,
    Last7Days,
    Last30Days,
}

/// <summary>Display option for one <see cref="HistoryDateRangeFilter"/> value.</summary>
public sealed record HistoryDateRangeOption(HistoryDateRangeFilter Filter, string Label);

/// <summary>Formatted day-section header for a group of History entries.</summary>
public sealed record HistoryDayHeader(
    DateOnly Day,
    string PrimaryTitle,
    string? SecondaryDateLabel,
    string? RelativeLabel,
    string AccessibilityLabel);

/// <summary>Entries sharing a single local calendar day in the chronological diary.</summary>
public sealed record HistoryDayGroup(
    HistoryDayHeader Header,
    IReadOnlyList<DictationHistoryEntry> Entries);

/// <summary>One bounded slice of filtered history entries plus how many older entries remain.</summary>
public sealed record HistoryPagedResult(
    IReadOnlyList<DictationHistoryEntry> Items,
    int RemainingCount)
{
    /// <summary>Whether older matching entries exist beyond the loaded slice.</summary>
    public bool HasMore => RemainingCount > 0;
}

/// <summary>One explanatory row inside the History help flyout.</summary>
public sealed record HistoryHelpItem(string Glyph, string Title, string Body)
{
    public override string ToString() => $"{Title}. {Body}";
}

/// <summary>Pure presentation helpers for the chronological History card diary.</summary>
public static class HistoryDiaryPresentation
{
    /// <summary>Number of history cards rendered initially and added per page step.</summary>
    public const int DefaultPageSize = 30;

    /// <summary>Date filter options ordered for dropdown menus.</summary>
    public static IReadOnlyList<HistoryDateRangeOption> DateRangeOptions =>
    [
        new(HistoryDateRangeFilter.AnyTime, DateRangeLabel(HistoryDateRangeFilter.AnyTime)),
        new(HistoryDateRangeFilter.Today, DateRangeLabel(HistoryDateRangeFilter.Today)),
        new(HistoryDateRangeFilter.Yesterday, DateRangeLabel(HistoryDateRangeFilter.Yesterday)),
        new(HistoryDateRangeFilter.Last7Days, DateRangeLabel(HistoryDateRangeFilter.Last7Days)),
        new(HistoryDateRangeFilter.Last30Days, DateRangeLabel(HistoryDateRangeFilter.Last30Days)),
    ];

    /// <summary>Human-readable label for a <see cref="HistoryDateRangeFilter"/>.</summary>
    public static string DateRangeLabel(HistoryDateRangeFilter filter) => filter switch
    {
        HistoryDateRangeFilter.Today => Loc.T("Today"),
        HistoryDateRangeFilter.Yesterday => Loc.T("Yesterday"),
        HistoryDateRangeFilter.Last7Days => Loc.T("Last 7 days"),
        HistoryDateRangeFilter.Last30Days => Loc.T("Last 30 days"),
        _ => Loc.T("Any time"),
    };

    /// <summary>Search box placeholder copy scoped to the active History tab.</summary>
    public static string SearchPlaceholder(HistoryKindFilter filter) => filter switch
    {
        HistoryKindFilter.TranscribeFile => Loc.T("Search transcripts"),
        HistoryKindFilter.Meeting => Loc.T("Search meetings"),
        _ => Loc.T("Search history"),
    };

    /// <summary>Accessible name for the History search box scoped to the active History tab.</summary>
    public static string SearchAccessibleName(HistoryKindFilter filter) => SearchPlaceholder(filter);

    /// <summary>Matches transcript text, unpolished original words, speech engine, or polish model names.</summary>
    public static bool MatchesSearch(DictationHistoryEntry entry, string trimmedQuery)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(trimmedQuery);
        if (trimmedQuery.Length == 0)
        {
            return true;
        }

        if (HistorySearch.Finds(entry.Text, trimmedQuery))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(entry.OriginalText)
            && HistorySearch.Finds(entry.OriginalText, trimmedQuery))
        {
            return true;
        }

        if (entry.Speakers is { } speakers && speakers.Names.Values.Any(name => HistorySearch.Finds(name, trimmedQuery)))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(entry.EngineId))
        {
            if (entry.EngineId.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var displayEngine = FormatEngineDisplayName(entry.EngineId);
            if (!string.IsNullOrWhiteSpace(displayEngine)
                && HistorySearch.Finds(displayEngine, trimmedQuery))
            {
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(entry.PolishModelId))
        {
            if (HistorySearch.Finds(entry.PolishModelId, trimmedQuery))
            {
                return true;
            }

            var displayPolishModel = FormatPolishModelLabel(
                entry.PolishModelId,
                ParsePolishProviderId(entry.PolishProviderId));
            if (!string.IsNullOrWhiteSpace(displayPolishModel)
                && HistorySearch.Finds(displayPolishModel, trimmedQuery))
            {
                return true;
            }
        }

        var displayProvider = FormatPolishProviderLabel(entry.PolishProviderId);
        if (!string.IsNullOrWhiteSpace(displayProvider)
            && HistorySearch.Finds(displayProvider, trimmedQuery))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(entry.LanguageCode))
        {
            var displayLanguage = LanguageCatalog.DisplayNameFor(entry.LanguageCode);
            if (!string.IsNullOrWhiteSpace(displayLanguage)
                && HistorySearch.Finds(displayLanguage, trimmedQuery))
            {
                return true;
            }
        }

        if (LanguageScreenNames.ShownNameContains(entry.LanguageCode, trimmedQuery))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(entry.TargetAppName)
            && HistorySearch.Finds(entry.TargetAppName, trimmedQuery))
        {
            return true;
        }

        if (entry.MeetingId is not null && MeetingShownText.ShownNameContains(entry.TargetAppName, trimmedQuery))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(entry.SearchKeywords)
            && HistorySearch.Finds(entry.SearchKeywords, trimmedQuery))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(entry.SourceFilePath))
        {
            var sourceFileName = Path.GetFileName(entry.SourceFilePath);
            if (!string.IsNullOrWhiteSpace(sourceFileName)
                && HistorySearch.Finds(sourceFileName, trimmedQuery))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Formats a stored speech engine ID into a user-facing label.</summary>
    public static string FormatEngineDisplayName(string engineId)
    {
        ArgumentNullException.ThrowIfNull(engineId);
        var raw = TranscriptionEngineNames.DisplayName(engineId);
        if (!string.Equals(raw, engineId, StringComparison.Ordinal))
        {
            return raw;
        }

        if (engineId.Contains("parakeet", StringComparison.OrdinalIgnoreCase))
        {
            return TranscriptionEngineNames.Parakeet;
        }

        if (engineId.Contains("whisper", StringComparison.OrdinalIgnoreCase))
        {
            return TranscriptionEngineNames.Whisper;
        }

        return raw;
    }

    /// <summary>Formats a stored AI polish model ID into its display label (#5407).</summary>
    public static string? FormatPolishModelLabel(string? modelId) =>
        FormatPolishModelLabel(modelId, provider: null);

    /// <summary>Formats a stored AI polish model ID into its display label using recorded provider context (#5407).</summary>
    public static string? FormatPolishModelLabel(string? modelId, PolishProvider? provider)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return null;
        }

        return EnviousWispr.Core.Polish.CloudModelDisplayNames.Format(modelId, provider);
    }

    /// <summary>Parses a stored AI polish provider identifier when available.</summary>
    public static PolishProvider? ParsePolishProviderId(string? providerId) =>
        providerId?.Trim().ToLowerInvariant() switch
        {
            "openai" => PolishProvider.OpenAI,
            "anthropic" => PolishProvider.Anthropic,
            "gemini" => PolishProvider.Gemini,
            "ollama" => PolishProvider.Ollama,
            "eg_one" or "egone" or "eg-one" => PolishProvider.EgOne,
            "s1-mini" or "s1mini" => PolishProvider.S1Mini,
            "none" => PolishProvider.None,
            _ => null,
        };

    /// <summary>Formats a stored AI polish provider ID into its display label.</summary>
    public static string? FormatPolishProviderLabel(string? providerId) =>
        providerId?.Trim().ToLowerInvariant() switch
        {
            "eg_one" or "egone" or "enviousegone" => "EG-1",
            "s1-mini" or "s1mini" => "S1-mini",
            "ollama" => "Ollama",
            "openai" => "OpenAI",
            "anthropic" => "Anthropic",
            "gemini" => "Gemini",
            _ => null,
        };

    /// <summary>Converts a relative date filter into inclusive-start, exclusive-end UTC bounds in the local time zone.</summary>
    public static (DateTimeOffset? FromUtc, DateTimeOffset? ToUtcExclusive) GetDateRangeUtcBounds(
        HistoryDateRangeFilter dateRange,
        DateTimeOffset localNow,
        TimeZoneInfo? localTimeZone = null)
    {
        if (dateRange == HistoryDateRangeFilter.AnyTime)
        {
            return (null, null);
        }

        var zone = localTimeZone ?? TimeZoneInfo.Local;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(localNow, zone).DateTime);
        var (startDay, endExclusiveDay) = dateRange switch
        {
            HistoryDateRangeFilter.Today => (today, today.AddDays(1)),
            HistoryDateRangeFilter.Yesterday => (today.AddDays(-1), today),
            HistoryDateRangeFilter.Last7Days => (today.AddDays(-6), today.AddDays(1)),
            HistoryDateRangeFilter.Last30Days => (today.AddDays(-29), today.AddDays(1)),
            _ => (today, today.AddDays(1)),
        };

        var startLocal = startDay.ToDateTime(TimeOnly.MinValue);
        var endLocal = endExclusiveDay.ToDateTime(TimeOnly.MinValue);
        var fromUtc = new DateTimeOffset(startLocal, zone.GetUtcOffset(startLocal)).ToUniversalTime();
        var toUtc = new DateTimeOffset(endLocal, zone.GetUtcOffset(endLocal)).ToUniversalTime();
        return (fromUtc, toUtc);
    }

    /// <summary>Evaluates whether <paramref name="entry"/> falls within <paramref name="dateRange"/> in local time.</summary>
    public static bool MatchesDateRange(
        DictationHistoryEntry entry,
        HistoryDateRangeFilter dateRange,
        DateTimeOffset localNow,
        TimeZoneInfo? localTimeZone = null)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (dateRange == HistoryDateRangeFilter.AnyTime)
        {
            return true;
        }

        var zone = localTimeZone ?? TimeZoneInfo.Local;
        var entryDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(entry.CreatedAt, zone).DateTime);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(localNow, zone).DateTime);

        return dateRange switch
        {
            HistoryDateRangeFilter.Today => entryDay == today,
            HistoryDateRangeFilter.Yesterday => entryDay == today.AddDays(-1),
            HistoryDateRangeFilter.Last7Days => entryDay >= today.AddDays(-6) && entryDay <= today,
            HistoryDateRangeFilter.Last30Days => entryDay >= today.AddDays(-29) && entryDay <= today,
            _ => true,
        };
    }

    /// <summary>Whether an entry has meaningful AI Polish edits distinct from its original words.</summary>
    public static bool HasPolishEdits(DictationHistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.WasPolished
            && !string.IsNullOrWhiteSpace(entry.OriginalText)
            && !string.Equals(entry.OriginalText, entry.Text, StringComparison.Ordinal);
    }

    /// <summary>The most of one text a History card or dialog draws. Copy, Paste and saving give all of it.</summary>
    public const int MaximumShownLength = 100_000;

    public static string ShownText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length <= MaximumShownLength)
        {
            return text;
        }

        // Never half of a character that takes two places.
        var end = char.IsHighSurrogate(text[MaximumShownLength - 1]) ? MaximumShownLength - 1 : MaximumShownLength;
        return text[..end];
    }

    /// <summary>The word-by-word comparison is offered only for texts the card draws whole: its cost grows fast.</summary>
    public static bool CanCompareEdits(DictationHistoryEntry entry) =>
        HasPolishEdits(entry) &&
        entry.Text.Length <= MaximumShownLength &&
        entry.OriginalText!.Length <= MaximumShownLength;

    /// <summary>Formats day-section headings matching macOS diary conventions ("Today", "Yesterday", "Monday, November 24").</summary>
    public static HistoryDayHeader FormatDayHeader(
        DateOnly day,
        DateOnly today,
        CultureInfo? culture = null)
    {
        var activeCulture = culture ?? Loc.Dates;
        // The PC's own order of day and month: "Monday, November 24", "Montag, 24. November".
        var format = day.Year == today.Year
            ? "dddd, " + activeCulture.DateTimeFormat.MonthDayPattern
            : activeCulture.DateTimeFormat.LongDatePattern;
        var dateLabel = day.ToDateTime(TimeOnly.MinValue).ToString(format, activeCulture);

        string? relativeLabel = day == today
            ? Loc.T("Today")
            : day == today.AddDays(-1)
                ? Loc.T("Yesterday")
                : null;

        var primaryTitle = relativeLabel ?? dateLabel;
        var secondaryDateLabel = relativeLabel is not null ? dateLabel : null;
        var accessibilityLabel = secondaryDateLabel is not null
            ? $"{primaryTitle}, {secondaryDateLabel}"
            : primaryTitle;

        return new HistoryDayHeader(day, primaryTitle, secondaryDateLabel, relativeLabel, accessibilityLabel);
    }

    /// <summary>Groups entries by local calendar day while preserving entry order within each day.</summary>
    public static IReadOnlyList<HistoryDayGroup> GroupByDay(
        IReadOnlyList<DictationHistoryEntry> entries,
        DateTimeOffset localNow,
        TimeZoneInfo? localTimeZone = null,
        CultureInfo? culture = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
        {
            return Array.Empty<HistoryDayGroup>();
        }

        var zone = localTimeZone ?? TimeZoneInfo.Local;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(localNow, zone).DateTime);
        var groupsByDay = new Dictionary<DateOnly, List<DictationHistoryEntry>>();
        var orderedDays = new List<DateOnly>();

        foreach (var entry in entries)
        {
            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(entry.CreatedAt, zone).DateTime);
            if (!groupsByDay.TryGetValue(day, out var bucket))
            {
                bucket = new List<DictationHistoryEntry>();
                groupsByDay[day] = bucket;
                orderedDays.Add(day);
            }

            bucket.Add(entry);
        }

        var result = new List<HistoryDayGroup>(orderedDays.Count);
        foreach (var day in orderedDays)
        {
            result.Add(new HistoryDayGroup(FormatDayHeader(day, today, culture), groupsByDay[day]));
        }

        return result;
    }

    /// <summary>Counts total matching entries per local calendar day across the full unpaged result set.</summary>
    public static IReadOnlyDictionary<DateOnly, int> CountByDay(
        IReadOnlyList<DictationHistoryEntry> entries,
        TimeZoneInfo? localTimeZone = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var counts = new Dictionary<DateOnly, int>();
        if (entries.Count == 0)
        {
            return counts;
        }

        var zone = localTimeZone ?? TimeZoneInfo.Local;
        foreach (var entry in entries)
        {
            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(entry.CreatedAt, zone).DateTime);
            counts[day] = counts.TryGetValue(day, out var count) ? count + 1 : 1;
        }

        return counts;
    }

    /// <summary>Formats an entry count badge for a day header or selection bar.</summary>
    public static string FormatItemCount(int count) =>
        Loc.Plural(count, "{0} item", "{0} items");

    /// <summary>Formats the selection count headline shown in the selection toolbar.</summary>
    public static string FormatSelectionCount(int count) =>
        count == 1 ? Loc.T("1 selected") : count == 0 ? Loc.T("0 selected") : Loc.Format("{0} selected", count);

    /// <summary>Returns at most <paramref name="maxCount"/> entries along with how many remain.</summary>
    public static HistoryPagedResult TakePage(IReadOnlyList<DictationHistoryEntry> entries, int maxCount)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var limit = Math.Max(0, maxCount);
        if (entries.Count <= limit)
        {
            return new HistoryPagedResult(entries, 0);
        }

        return new HistoryPagedResult(entries.Take(limit).ToArray(), entries.Count - limit);
    }

    /// <summary>Keeps only selected IDs whose entries still remain after a delete attempt.</summary>
    public static IReadOnlySet<Guid> ReconcileSelectionAfterDelete(
        IReadOnlyCollection<Guid> selectedIds,
        IEnumerable<DictationHistoryEntry> remainingEntries)
    {
        ArgumentNullException.ThrowIfNull(selectedIds);
        ArgumentNullException.ThrowIfNull(remainingEntries);
        if (selectedIds.Count == 0)
        {
            return new HashSet<Guid>();
        }

        var surviving = new HashSet<Guid>(remainingEntries.Select(entry => entry.Id));
        var next = new HashSet<Guid>();
        foreach (var id in selectedIds)
        {
            if (surviving.Contains(id))
            {
                next.Add(id);
            }
        }

        return next;
    }

    /// <summary>Returns the help items displayed in the "How History works" flyout.</summary>
    public static IReadOnlyList<HistoryHelpItem> HelpItems(int historyRetentionDays)
    {
        var retentionBody = historyRetentionDays switch
        {
            <= 0 => Loc.T("History stays on this PC until you delete it. Escape Recovery copies expire after 24 hours unless you choose Keep. Change retention anytime in Settings > App Settings > Recordings."),
            1 => Loc.T("History stays on this PC for 1 day. Meetings stay until you delete them. Escape Recovery copies expire after 24 hours unless you choose Keep, which keeps them under your 1-day history retention. Change retention anytime in Settings > App Settings > Recordings."),
            _ => Loc.Format("History stays on this PC for {0} days. Meetings stay until you delete them. Escape Recovery copies expire after 24 hours unless you choose Keep, which keeps them under that {0}-day retention. Change retention anytime in Settings > App Settings > Recordings.", historyRetentionDays),
        };

        return
        [
            new(
                "\uE721",
                Loc.T("Search and filters"),
                Loc.T("Search polished text, unpolished words, speech engines, or AI models. Narrow results by tab or date range.")),
            new(
                "\uE70F",
                Loc.T("Show edits and re-polish"),
                Loc.T("Compare what AI Polish changed against your original unpolished words right on a card, or re-polish older dictations anytime.")),
            new(
                "\uE72E",
                Loc.T("Stored locally on this PC"),
                retentionBody),
            new(
                "\uE73A",
                Loc.T("Delete several at once"),
                Loc.T("Choose Select, tick the cards you want or use Select all matching, then delete them together.")),
        ];
    }

    /// <summary>
    /// Incrementally reconciles observable history rows by stable identity using O(1) prefix inserts,
    /// replacements, and stale removals so prepending new dictations does not reset or rebuild existing tail cards.
    /// </summary>
    public static void ReconcileRows<TKey>(
        IList<object> currentRows,
        IReadOnlyList<object> nextRows,
        Func<object, TKey> keySelector,
        Func<object, object, bool> areItemsEquivalent)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(currentRows);
        ArgumentNullException.ThrowIfNull(nextRows);
        ArgumentNullException.ThrowIfNull(keySelector);
        ArgumentNullException.ThrowIfNull(areItemsEquivalent);

        if (nextRows.Count == 0)
        {
            currentRows.Clear();
            return;
        }

        var remainingTargetCounts = new Dictionary<TKey, int>();
        foreach (var row in nextRows)
        {
            var key = keySelector(row);
            remainingTargetCounts[key] = remainingTargetCounts.TryGetValue(key, out var count) ? count + 1 : 1;
        }

        for (var targetIdx = 0; targetIdx < nextRows.Count; targetIdx++)
        {
            var next = nextRows[targetIdx];
            var nextKey = keySelector(next);

            if (targetIdx < currentRows.Count)
            {
                var current = currentRows[targetIdx];
                if (EqualityComparer<TKey>.Default.Equals(keySelector(current), nextKey))
                {
                    if (!ReferenceEquals(current, next) && !areItemsEquivalent(current, next))
                    {
                        currentRows[targetIdx] = next;
                    }

                    DecrementTargetCount(remainingTargetCounts, nextKey);
                    continue;
                }

                // Prune any leading stale rows at targetIdx that do not appear in the remaining target suffix;
                // keeping nextKey in remainingTargetCounts stops pruning cleanly once the matching row is reached.
                while (targetIdx < currentRows.Count
                    && !remainingTargetCounts.ContainsKey(keySelector(currentRows[targetIdx])))
                {
                    currentRows.RemoveAt(targetIdx);
                }

                if (targetIdx < currentRows.Count
                    && EqualityComparer<TKey>.Default.Equals(keySelector(currentRows[targetIdx]), nextKey))
                {
                    if (!ReferenceEquals(currentRows[targetIdx], next) && !areItemsEquivalent(currentRows[targetIdx], next))
                    {
                        currentRows[targetIdx] = next;
                    }

                    DecrementTargetCount(remainingTargetCounts, nextKey);
                    continue;
                }
            }

            DecrementTargetCount(remainingTargetCounts, nextKey);

            var existingMatchIndex = -1;
            for (var scan = targetIdx + 1; scan < currentRows.Count; scan++)
            {
                if (EqualityComparer<TKey>.Default.Equals(keySelector(currentRows[scan]), nextKey))
                {
                    existingMatchIndex = scan;
                    break;
                }
            }

            if (existingMatchIndex > targetIdx)
            {
                currentRows.RemoveAt(existingMatchIndex);
            }

            currentRows.Insert(targetIdx, next);
        }

        while (currentRows.Count > nextRows.Count)
        {
            currentRows.RemoveAt(currentRows.Count - 1);
        }

        static void DecrementTargetCount(Dictionary<TKey, int> counts, TKey key)
        {
            if (!counts.TryGetValue(key, out var remaining))
            {
                return;
            }

            if (remaining <= 1)
            {
                counts.Remove(key);
            }
            else
            {
                counts[key] = remaining - 1;
            }
        }
    }
}
