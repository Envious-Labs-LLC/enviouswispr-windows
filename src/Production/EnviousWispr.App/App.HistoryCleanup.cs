namespace EnviousWispr.App;

/// <summary>
/// Words deleted before History erased as it went are still in its file. It is cleaned once, in the background,
/// while the app has nothing else to do. Ref: #653.
/// </summary>
public partial class App
{
    private async Task RemoveDeletedHistoryTextWhenIdleAsync(CancellationToken cancellationToken)
    {
        var wait = TimeSpan.FromMinutes(1);
        try
        {
            while (true)
            {
                await Task.Delay(wait, cancellationToken).ConfigureAwait(true);
                if (IsSpeechEngineBusy)
                {
                    wait = TimeSpan.FromMinutes(1);
                    continue;
                }

                // False is a file another program holds, a full disk, or History work that came first.
                if (await _historyStore.RemoveDeletedTextAsync(cancellationToken).ConfigureAwait(true))
                {
                    return;
                }

                wait = TimeSpan.FromMinutes(10);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException)
        {
            // The app is closing; it is tried again at the next start.
        }
    }
}
