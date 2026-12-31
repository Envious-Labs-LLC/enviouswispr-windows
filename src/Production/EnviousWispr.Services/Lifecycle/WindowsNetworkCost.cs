using Windows.Networking.Connectivity;

namespace EnviousWispr.Services.Lifecycle;

/// <summary>Asks Windows whether the connection in use costs money by use, so a download nobody asked for may wait.</summary>
public static class WindowsNetworkCost
{
    /// <summary>Whether the connection in use is metered. No connection, or no answer, counts as one: the download then waits.</summary>
    public static bool IsMetered()
    {
        try
        {
            return NetworkInformation.GetInternetConnectionProfile()?.GetConnectionCost() is not { } cost ||
                IsMetered(cost.NetworkCostType, cost.Roaming);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
        {
            return true;
        }
    }

    /// <summary>Calls back, on a thread of its own, when the connection in use or its cost changes, until it is disposed.</summary>
    public static IDisposable Watch(Action changed)
    {
        ArgumentNullException.ThrowIfNull(changed);
        return new Watcher(changed);
    }

    /// <summary>What a cost means. Windows says Unknown about ordinary home networks, so that one is not metered.</summary>
    internal static bool IsMetered(NetworkCostType type, bool roaming) =>
        roaming || type is NetworkCostType.Fixed or NetworkCostType.Variable;

    private sealed class Watcher : IDisposable
    {
        private readonly NetworkStatusChangedEventHandler? _handler;

        public Watcher(Action changed)
        {
            try
            {
                NetworkStatusChangedEventHandler handler = _ => changed();
                NetworkInformation.NetworkStatusChanged += handler;
                _handler = handler;
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
            {
                // Windows will not say. Whoever asks from time to time still learns it.
            }
        }

        public void Dispose()
        {
            if (_handler is null)
            {
                return;
            }

            try
            {
                NetworkInformation.NetworkStatusChanged -= _handler;
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException))
            {
                // The app is leaving, and the process takes the watch with it.
            }
        }
    }
}
