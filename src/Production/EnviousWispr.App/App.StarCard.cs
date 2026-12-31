using EnviousWispr.Core.History;
using EnviousWispr.Core.Presentation;
using EnviousWispr.Core.Settings;
using EnviousWispr.Presentation;
using EnviousWispr.Services.Shell;
using EnviousWispr.Storage.Settings;

namespace EnviousWispr.App;

/// <summary>Composes the one-time GitHub star card: its saved state and what it asks of the app. Ref: #845.</summary>
public partial class App
{
    private StarCardPresenter? _starCard;
    private bool _starCardSawRecording;

    private void ComposeStarCard(SettingsLoadStatus loadStatus, AppSettings settings)
    {
        _starCard = new StarCardPresenter(
            new JsonStarCardStore(Path.Combine(_dataDirectory, JsonStarCardStore.FileName)),
            new StarCardHost(
                IsSetupComplete: () => _settings.HasCompletedOnboarding && _window is { IsSetupOnScreen: false },
                IsMeetingRecording: () => _meetingCoordinator?.IsRecording == true,
                // A press that is still starting counts: the browser must not come forward under it.
                IsDictationActive: () => HasActiveOrStartingDictation() || IsSpeechEngineBusy,
                CountWords: WindowsWordCount.Count,
                SavedWords: CountSavedDictationWordsAsync,
                TryShow: (words, spend) => !Leaving && _window?.TryShowStarCard(words, spend) == true,
                IsCardUp: () => _window?.IsStarCardUp == true,
                CloseCard: () => _window?.CloseStarCard() == true,
                AnimationsEnabled: () => _window?.OverlayAnimationsEnabled == true,
                OpenPage: DesktopWebLink.OpenAsync),
            TimeProvider.System);

        // Settings this version could not read say nothing about whether setup was done.
        if (loadStatus is not (SettingsLoadStatus.NewerVersion or SettingsLoadStatus.Unavailable))
        {
            _starCard.Begin(settings.HasCompletedOnboarding);
        }
    }

    // A new recording removes the card and ends a pending opening of the page.
    private void ObserveStatusForStarCard(DictationStatus status)
    {
        var recording = status.State == DictationOverlayState.Recording;
        if (recording && !_starCardSawRecording)
        {
            _starCard?.RecordingStarted();
        }

        _starCardSawRecording = recording;
    }

    // Dictations only: a file or a meeting is not something the person dictated. Read off the screen's thread,
    // with retention off, so that counting never removes anything.
    private Task<long?> CountSavedDictationWordsAsync(CancellationToken cancellationToken) =>
        Task.Run(
            async () =>
            {
                try
                {
                    var history = await _historyStore.LoadAsync(0, DateTimeOffset.UtcNow, cancellationToken)
                        .ConfigureAwait(false);
                    return (long?)WindowsWordCount.Total(history.Entries
                        .Where(entry => entry.MeetingId is null && !HistoryEntryKinds.IsFileTranscription(entry))
                        .Select(entry => entry.Text));
                }
                catch (Exception exception) when (exception is not (
                    OperationCanceledException or OutOfMemoryException or StackOverflowException))
                {
                    // The running count stands in; the card is never worth a fault.
                    return null;
                }
            },
            cancellationToken);
}
