using EnviousWispr.Core.History;
using EnviousWispr.Core.Speakers;
using EnviousWispr.Presentation;

namespace EnviousWispr.App;

/// <summary>The speakers' names on the Transcribe a File page, and how they are kept in History. Ref: #836.</summary>
public sealed partial class MainWindow
{
    private Task _speakerNameWrites = Task.CompletedTask;

    // The page, Copy and the files take the name at once; History is written behind it, one name at a time.
    private void RenameTranscribeFileSpeaker(string documentId, int voice, string typed)
    {
        if (_fileDocument is not { Result.Speakers: { } labels } document || document.Id != documentId)
        {
            return;
        }

        var renamed = labels.WithName(voice, typed);
        // A name that was not saved is sent again, though it is the same name.
        var again = TranscribeFileView?.DoneStep.TakeUnsaved(voice) == true;
        if (renamed.Equals(labels) && !again)
        {
            return;
        }

        document.Name(renamed);
        RefreshTranscribeFilePage();
        if (document.Result.SavedHistoryEntryId is { } id)
        {
            _speakerNameWrites = SaveSpeakerNameAsync(_speakerNameWrites, document, id, renamed, voice, typed);
        }
    }

    private async Task SaveSpeakerNameAsync(
        Task earlier, FileDocument document, Guid entryId, SpeakerLabels shown, int voice, string typed)
    {
        var saved = false;
        try
        {
            await earlier.ConfigureAwait(true);
            saved = await _session.History.RenameSpeakerAsync(entryId, shown, voice, typed).ConfigureAwait(true)
                == HistoryMutationResult.Applied;
            if (saved)
            {
                // Not waited for: the next name must not sit behind History's redraw.
                _ = NotifyHistoryChangedAsync();
            }
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
        }

        if (ReferenceEquals(document, _fileDocument))
        {
            // Writes run one after another, so the last one for a voice says how that voice stands.
            TranscribeFileView?.DoneStep.Saved(voice, saved);
        }
    }
}
