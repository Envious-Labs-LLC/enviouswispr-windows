using EnviousWispr.Core.Credentials;
using EnviousWispr.Core.NoteApps;

namespace EnviousWispr.Services.Credentials;

/// <summary>One notes app secret in Windows Credential Manager. Ref: #842.</summary>
internal sealed class WindowsCredentialNoteSecretStore(string targetName) : INoteSecretStore
{
    internal string TargetName { get; } = targetName;

    public ApiKeyReadResult Read() => throw new NotSupportedException();

    public bool Write(string secret) => throw new NotSupportedException();

    public bool Delete() => throw new NotSupportedException();
}
