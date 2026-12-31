using System.ComponentModel;
using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.NoteApps;

namespace EnviousWispr.Services.Credentials;

/// <summary>One notes app secret in Windows Credential Manager. Ref: #842.</summary>
internal sealed class WindowsCredentialNoteSecretStore(string targetName) : INoteSecretStore
{
    internal string TargetName { get; } = targetName;

    public ApiKeyReadResult Read() => WindowsCredentialApiKeyStore.ReadTarget(TargetName);

    public bool Write(string secret)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(secret);
        if (!WindowsCredentialApiKeyStore.Fits(secret))
        {
            return false;
        }

        try
        {
            WindowsCredentialApiKeyStore.WriteTarget(TargetName, secret);
            return true;
        }
        catch (Win32Exception)
        {
            return false;
        }
    }

    public bool Delete()
    {
        try
        {
            WindowsCredentialApiKeyStore.DeleteTarget(TargetName);
            return true;
        }
        catch (Win32Exception)
        {
            return false;
        }
    }
}
