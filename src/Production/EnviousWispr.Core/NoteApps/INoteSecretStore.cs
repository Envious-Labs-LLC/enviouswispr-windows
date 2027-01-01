using EnviousWispr.Core.Credentials;

namespace EnviousWispr.Core.NoteApps;

/// <summary>One secret a notes app keeps between runs. It is never logged. Ref: #842.</summary>
public interface INoteSecretStore
{
    ApiKeyReadResult Read();

    /// <summary>False when it was not kept: Windows refused it, or it is longer than Windows holds.</summary>
    bool Write(string secret);

    /// <summary>True when nothing is kept afterwards.</summary>
    bool Delete();
}
