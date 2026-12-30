using System.Security.Cryptography;
using System.Text;

namespace EnviousWispr.Services.Lifecycle;

/// <summary>Keeps a second copy from starting for as long as this one holds the name.</summary>
/// <remarks>
/// THE OPEN NAME IS THE LOCK, not the ownership of the mutex. Windows lets only the owning thread release an owned mutex,
/// and a forced exit lets go from another thread.
/// </remarks>
public sealed class SingleInstanceLock : IDisposable
{
    private readonly Mutex _mutex;

    private SingleInstanceLock(Mutex mutex) => _mutex = mutex;

    public static string ResolveKey(string baseKey, string? customDataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseKey);
        if (string.IsNullOrWhiteSpace(customDataDirectory))
        {
            return baseKey;
        }

        var normalized = Path.GetFullPath(customDataDirectory).TrimEnd('\\', '/').ToLowerInvariant();
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        var hash = Convert.ToHexString(hashBytes.AsSpan(0, 8)).ToLowerInvariant();
        return $"{baseKey}-{hash}";
    }

    public static bool IsHeld(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        try
        {
            if (!Mutex.TryOpenExisting($@"Local\{key}", out var existing))
            {
                return false;
            }

            existing.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    public static bool TryAcquire(string key, out SingleInstanceLock? instanceLock)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        var mutex = new Mutex(initiallyOwned: false, $@"Local\{key}", out var createdNew);
        if (!createdNew)
        {
            mutex.Dispose();
            instanceLock = null;
            return false;
        }

        instanceLock = new SingleInstanceLock(mutex);
        return true;
    }

    public void Dispose() => _mutex.Dispose();
}
