using System.ComponentModel;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EnviousWispr.Core.Polish;
using EnviousWispr.Services.Reliability;
using EnviousWispr.Services.Settings;

namespace EnviousWispr.Storage.Credentials;

/// <summary>
/// Persists the ChatGPT OAuth session encrypted under Windows DPAPI in local app storage instead of
/// Win32 Credential Manager, because <c>CredWrite</c> truncates/rejects blobs over 2,560 bytes while
/// ChatGPT OAuth JWT payloads (access + refresh tokens) regularly exceed that ceiling.
/// </summary>
public sealed class DpapiChatGptSessionStorage : IChatGptSessionStorage, IDisposable
{
    private const int CurrentEnvelopeVersion = 1;
    private const int MaximumEnvelopeBytes = 512 * 1024;
    private const string ProtectionDescription = "EnviousWispr ChatGPT session";

    private static readonly byte[] OptionalEntropy =
        Encoding.UTF8.GetBytes("EnviousLabs.EnviousWispr.ChatGptSession.v1");

    private readonly string _path;
    private readonly Func<byte[], byte[], byte[]> _protect;
    private readonly Func<byte[], byte[], byte[]> _unprotect;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;

    public DpapiChatGptSessionStorage(string path)
        : this(
            path,
            protect: static (plaintext, entropy) =>
                WindowsDataProtection.Protect(plaintext, entropy, ProtectionDescription),
            unprotect: static (ciphertext, entropy) =>
                WindowsDataProtection.Unprotect(ciphertext, entropy))
    {
    }

    internal DpapiChatGptSessionStorage(
        string path,
        Func<byte[], byte[], byte[]> protect,
        Func<byte[], byte[], byte[]> unprotect)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(protect);
        ArgumentNullException.ThrowIfNull(unprotect);
        _path = Path.GetFullPath(path);
        _protect = protect;
        _unprotect = unprotect;
    }

    public async Task<ChatGptStoredSession?> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!File.Exists(_path))
            {
                return null;
            }

            var info = new FileInfo(_path);
            if (info.Length is <= 0 or > MaximumEnvelopeBytes)
            {
                throw new ChatGptSessionStorageException("Saved ChatGPT session file size is invalid.");
            }

            var envelopeJson = await File.ReadAllTextAsync(_path, cancellationToken).ConfigureAwait(false);
            var envelope = JsonSerializer.Deserialize<SessionEnvelope>(
                envelopeJson,
                JsonSettingsStore.SerializerOptions);
            if (envelope is not
                {
                    SchemaVersion: CurrentEnvelopeVersion,
                    ProtectedPayload.Length: > 0,
                })
            {
                throw new ChatGptSessionStorageException("Saved ChatGPT session envelope is invalid.");
            }

            var protectedBytes = Convert.FromBase64String(envelope.ProtectedPayload);
            if (protectedBytes.Length is <= 0 or > MaximumEnvelopeBytes)
            {
                CryptographicOperations.ZeroMemory(protectedBytes);
                throw new ChatGptSessionStorageException("Saved ChatGPT session payload is invalid.");
            }

            byte[] plaintextBytes;
            try
            {
                plaintextBytes = _unprotect(protectedBytes, OptionalEntropy);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(protectedBytes);
            }

            try
            {
                var session = JsonSerializer.Deserialize<ChatGptStoredSession>(
                    plaintextBytes,
                    JsonSettingsStore.SerializerOptions);
                if (session is null || string.IsNullOrWhiteSpace(session.ClientId))
                {
                    throw new ChatGptSessionStorageException("Saved ChatGPT session payload could not be decoded.");
                }

                return session;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintextBytes);
            }
        }
        catch (ChatGptSessionStorageException)
        {
            throw;
        }
        catch (Exception exception) when (exception is
            JsonException or
            FormatException or
            CryptographicException or
            Win32Exception or
            IOException or
            UnauthorizedAccessException or
            SecurityException)
        {
            throw new ChatGptSessionStorageException("Saved ChatGPT session could not be read.", exception);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(
        ChatGptStoredSession session,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (string.IsNullOrWhiteSpace(session.ClientId))
        {
            throw new ArgumentException("ChatGPT session must carry a client ID.", nameof(session));
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var plaintextBytes = JsonSerializer.SerializeToUtf8Bytes(
                session,
                JsonSettingsStore.CompactSerializerOptions);
            byte[] protectedBytes;
            try
            {
                protectedBytes = _protect(plaintextBytes, OptionalEntropy);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintextBytes);
            }

            try
            {
                var envelope = new SessionEnvelope(
                    CurrentEnvelopeVersion,
                    Convert.ToBase64String(protectedBytes));
                await JsonSettingsStore.WriteAtomicallyAsync(
                    envelope,
                    _path,
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(protectedBytes);
            }
        }
        catch (Exception exception) when (exception is
            IOException or
            UnauthorizedAccessException or
            SecurityException or
            CryptographicException or
            Win32Exception)
        {
            throw new ChatGptSessionStorageException("ChatGPT session could not be saved.", exception);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (File.Exists(_path))
            {
                File.Delete(_path);
            }
        }
        catch (Exception exception) when (exception is
            IOException or
            UnauthorizedAccessException or
            SecurityException)
        {
            throw new ChatGptSessionStorageException("Saved ChatGPT session could not be deleted.", exception);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _gate.Dispose();
    }

    private sealed record SessionEnvelope(
        int SchemaVersion,
        string ProtectedPayload);
}
