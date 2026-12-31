using EnviousWispr.Core.Localization;
using EnviousWispr.Core.Settings;

namespace EnviousWispr.Presentation;

/// <summary>Computed state for Dictionary > Your Words mass-edit selection bar and filters.</summary>
public sealed record DictionarySelectionBarState(
    int SelectedCount,
    int VisibleSelectedCount,
    int HiddenSelectedCount,
    string SelectionSummaryText,
    bool ShowSelectionSummary,
    bool ShowSelectedToggleVisible,
    bool IsShowSelectedActive,
    bool AreSearchAndFiltersEnabled,
    double SearchAndFiltersOpacity,
    string SelectAllButtonText,
    bool CanSelectAll,
    bool CanDeleteSelected);

/// <summary>
/// Pure projection helpers for Dictionary mass-edit selection parity across search, category pills,
/// and Show selected mode.
/// </summary>
public static class DictionarySelectionPresentation
{
    public static string ShowSelectedButtonText => Loc.T("Show selected");
    public static string SelectAllLabel => Loc.T("Select all");
    public static string SelectMatchesLabel => Loc.T("Select matches");

    /// <summary>Removes IDs that are no longer present in the custom words list.</summary>
    public static HashSet<string> PruneSelectedIds(
        IEnumerable<string> selectedIds,
        IEnumerable<CustomWordEntry> allWords)
    {
        ArgumentNullException.ThrowIfNull(selectedIds);
        ArgumentNullException.ThrowIfNull(allWords);

        var existingIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var word in allWords)
        {
            if (!string.IsNullOrEmpty(word.Id))
            {
                existingIds.Add(word.Id);
            }
        }

        var remaining = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in selectedIds)
        {
            if (existingIds.Contains(id))
            {
                remaining.Add(id);
            }
        }

        return remaining;
    }

    /// <summary>Resolves all selected entries in their existing order for bulk actions or Show selected.</summary>
    public static CustomWordEntry[] FilterSelectedWords(
        IEnumerable<CustomWordEntry> allWords,
        IReadOnlySet<string> selectedIds)
    {
        ArgumentNullException.ThrowIfNull(allWords);
        ArgumentNullException.ThrowIfNull(selectedIds);

        if (selectedIds.Count == 0)
        {
            return Array.Empty<CustomWordEntry>();
        }

        var selected = new List<CustomWordEntry>();
        foreach (var word in allWords)
        {
            if (selectedIds.Contains(word.Id))
            {
                selected.Add(word);
            }
        }

        return selected.ToArray();
    }

    /// <summary>Returns whether a search query or non-"all" filter pill is currently narrowing the word list.</summary>
    public static bool IsNarrowed(string? category, string? searchQuery)
    {
        var hasCategory = !string.IsNullOrWhiteSpace(category)
            && !string.Equals(category.Trim(), "all", StringComparison.OrdinalIgnoreCase);
        var hasQuery = !string.IsNullOrWhiteSpace(searchQuery);
        return hasCategory || hasQuery;
    }

    /// <summary>Computes the Dictionary mass-edit selection bar text, toggle visibility, and control states.</summary>
    public static DictionarySelectionBarState Describe(
        int selectedCount,
        int visibleSelectedCount,
        int visibleRowCount,
        int totalWordCount,
        bool isNarrowedBySearchOrFilter,
        bool showSelectedOnly)
    {
        var normalizedSelected = Math.Max(0, selectedCount);
        var normalizedVisibleSelected = Math.Clamp(visibleSelectedCount, 0, normalizedSelected);
        var hiddenCount = Math.Max(0, normalizedSelected - normalizedVisibleSelected);
        var activeShowSelected = showSelectedOnly && normalizedSelected > 0;

        string summary;
        if (normalizedSelected == 0)
        {
            summary = string.Empty;
        }
        else if (!activeShowSelected && hiddenCount > 0)
        {
            summary = Loc.Format("{0} selected ({1} hidden)", normalizedSelected, hiddenCount);
        }
        else
        {
            summary = normalizedSelected > 1 || activeShowSelected
                ? Loc.Format("{0} selected", normalizedSelected)
                : string.Empty;
        }

        var showSummary = !string.IsNullOrEmpty(summary);
        var showSelectedToggleVisible = normalizedSelected > 0 && (hiddenCount > 0 || activeShowSelected);
        var filtersEnabled = !activeShowSelected;
        var selectLabel = isNarrowedBySearchOrFilter && !activeShowSelected
            ? SelectMatchesLabel
            : SelectAllLabel;

        return new DictionarySelectionBarState(
            SelectedCount: normalizedSelected,
            VisibleSelectedCount: normalizedVisibleSelected,
            HiddenSelectedCount: hiddenCount,
            SelectionSummaryText: summary,
            ShowSelectionSummary: showSummary,
            ShowSelectedToggleVisible: showSelectedToggleVisible,
            IsShowSelectedActive: activeShowSelected,
            AreSearchAndFiltersEnabled: filtersEnabled,
            SearchAndFiltersOpacity: filtersEnabled ? 1.0 : 0.45,
            SelectAllButtonText: selectLabel,
            CanSelectAll: activeShowSelected ? visibleRowCount > 0 : totalWordCount > 0 && visibleRowCount > 0,
            CanDeleteSelected: normalizedSelected > 0);
    }
}
