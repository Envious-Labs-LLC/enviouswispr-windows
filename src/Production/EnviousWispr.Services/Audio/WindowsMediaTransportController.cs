using System.Runtime.InteropServices;
using EnviousWispr.Core.Audio;
using Windows.ApplicationModel;
using Windows.Media.Control;

namespace EnviousWispr.Services.Audio;

/// <summary>
/// Controls Windows Global System Media Transport Controls (SMTC) sessions to pause active
/// non-self media during dictation and resume only the exact sessions we paused.
/// </summary>
public sealed class WindowsMediaTransportController : IMediaPlaybackController
{
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromMilliseconds(1500);

    public async Task<IReadOnlyList<HeldMediaSessionRecord>> PausePlayingSessionsAsync(
        int excludedProcessId,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return [];
        }

        var manager = await TryRequestSessionManagerAsync(cancellationToken).ConfigureAwait(false);
        if (manager is null || cancellationToken.IsCancellationRequested)
        {
            return [];
        }

        IReadOnlyList<GlobalSystemMediaTransportControlsSession> sessions;
        try
        {
            sessions = manager.GetSessions();
        }
        catch (COMException)
        {
            return [];
        }

        var selfProcessName = TryGetCurrentProcessName();
        var selfPackageFamilyName = TryGetCurrentPackageFamilyName();
        var paused = new List<HeldMediaSessionRecord>();

        foreach (var session in sessions)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (session is null)
            {
                continue;
            }

            string sourceAppId;
            GlobalSystemMediaTransportControlsSessionPlaybackInfo? playbackInfo;
            try
            {
                sourceAppId = session.SourceAppUserModelId ?? string.Empty;
                playbackInfo = session.GetPlaybackInfo();
            }
            catch (COMException)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(sourceAppId) ||
                IsSelfMediaSession(sourceAppId, selfProcessName, selfPackageFamilyName))
            {
                continue;
            }

            if (playbackInfo is null ||
                playbackInfo.PlaybackStatus != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing ||
                !playbackInfo.Controls.IsPauseEnabled)
            {
                continue;
            }

            var (title, artist) = await TryReadMediaPropertiesAsync(session, cancellationToken).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            var pausedSession = await TryPauseAsync(session).ConfigureAwait(false);
            if (pausedSession)
            {
                paused.Add(new HeldMediaSessionRecord(
                    sourceAppId.Trim(),
                    NormalizeMediaField(title),
                    NormalizeMediaField(artist)));
            }
        }

        return paused;
    }

    public async Task<int> ResumePausedSessionsAsync(
        IReadOnlyList<HeldMediaSessionRecord> sessions,
        CancellationToken cancellationToken)
    {
        if (sessions.Count == 0 || cancellationToken.IsCancellationRequested)
        {
            return 0;
        }

        var manager = await TryRequestSessionManagerAsync(cancellationToken).ConfigureAwait(false);
        if (manager is null || cancellationToken.IsCancellationRequested)
        {
            return 0;
        }

        IReadOnlyList<GlobalSystemMediaTransportControlsSession> liveSessions;
        try
        {
            liveSessions = manager.GetSessions();
        }
        catch (COMException)
        {
            return 0;
        }

        var candidates = new List<LiveMediaCandidate>(liveSessions.Count);
        foreach (var live in liveSessions)
        {
            if (live is null || cancellationToken.IsCancellationRequested)
            {
                continue;
            }

            try
            {
                var appId = live.SourceAppUserModelId ?? string.Empty;
                var playback = live.GetPlaybackInfo();
                var isPaused = playback is not null &&
                    playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused &&
                    playback.Controls.IsPlayEnabled;
                if (!isPaused || string.IsNullOrWhiteSpace(appId))
                {
                    continue;
                }

                var (title, artist) = await TryReadMediaPropertiesAsync(live, cancellationToken).ConfigureAwait(false);
                candidates.Add(new LiveMediaCandidate(live, appId.Trim(), NormalizeMediaField(title), NormalizeMediaField(artist)));
            }
            catch (COMException)
            {
            }
        }

        var usedIndices = new bool[candidates.Count];
        var resumedCount = 0;

        foreach (var held in sessions)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            var matchIndex = FindMatchingCandidateIndex(held, candidates, usedIndices);
            if (matchIndex < 0)
            {
                continue;
            }

            usedIndices[matchIndex] = true;
            if (await TryPlayAsync(candidates[matchIndex].Session).ConfigureAwait(false))
            {
                resumedCount++;
            }
        }

        return resumedCount;
    }

    public static bool DoesPausedMediaSessionMatch(
        HeldMediaSessionRecord held,
        string? liveSourceAppUserModelId,
        bool isLivePausedAndPlayable,
        string? liveTitle,
        string? liveArtist)
    {
        ArgumentNullException.ThrowIfNull(held);

        if (!isLivePausedAndPlayable ||
            string.IsNullOrWhiteSpace(held.SourceAppUserModelId) ||
            string.IsNullOrWhiteSpace(liveSourceAppUserModelId))
        {
            return false;
        }

        if (!string.Equals(
                held.SourceAppUserModelId.Trim(),
                liveSourceAppUserModelId.Trim(),
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var normalizedHeldTitle = NormalizeMediaField(held.MediaTitle);
        var normalizedHeldArtist = NormalizeMediaField(held.MediaArtist);
        if (normalizedHeldTitle is null && normalizedHeldArtist is null)
        {
            return true;
        }

        var normalizedLiveTitle = NormalizeMediaField(liveTitle);
        var normalizedLiveArtist = NormalizeMediaField(liveArtist);

        if (normalizedHeldTitle is not null &&
            !string.Equals(normalizedHeldTitle, normalizedLiveTitle, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (normalizedHeldArtist is not null &&
            !string.Equals(normalizedHeldArtist, normalizedLiveArtist, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    public static bool IsSelfMediaSession(
        string? sourceAppUserModelId,
        string? currentProcessFileName = null,
        string? currentPackageFamilyName = null)
    {
        if (string.IsNullOrWhiteSpace(sourceAppUserModelId))
        {
            return false;
        }

        var normalized = sourceAppUserModelId.Trim();
        if (normalized.Contains("EnviousWispr", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(currentPackageFamilyName) &&
            normalized.StartsWith(currentPackageFamilyName.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(currentProcessFileName) &&
            string.Equals(normalized, currentProcessFileName.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static int FindMatchingCandidateIndex(
        HeldMediaSessionRecord held,
        List<LiveMediaCandidate> candidates,
        bool[] usedIndices)
    {
        for (var i = 0; i < candidates.Count; i++)
        {
            if (usedIndices[i])
            {
                continue;
            }

            var candidate = candidates[i];
            if (DoesPausedMediaSessionMatch(
                    held,
                    candidate.SourceAppUserModelId,
                    isLivePausedAndPlayable: true,
                    candidate.Title,
                    candidate.Artist))
            {
                return i;
            }
        }

        return -1;
    }

    private static async Task<GlobalSystemMediaTransportControlsSessionManager?> TryRequestSessionManagerAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            return await GlobalSystemMediaTransportControlsSessionManager
                .RequestAsync()
                .AsTask(cancellationToken)
                .WaitAsync(OperationTimeout, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (TimeoutException)
        {
            return null;
        }
        catch (COMException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static async Task<(string? Title, string? Artist)> TryReadMediaPropertiesAsync(
        GlobalSystemMediaTransportControlsSession session,
        CancellationToken cancellationToken)
    {
        try
        {
            var props = await session
                .TryGetMediaPropertiesAsync()
                .AsTask(cancellationToken)
                .WaitAsync(OperationTimeout, cancellationToken)
                .ConfigureAwait(false);
            return (props?.Title, props?.Artist);
        }
        catch (OperationCanceledException)
        {
            return (null, null);
        }
        catch (TimeoutException)
        {
            return (null, null);
        }
        catch (COMException)
        {
            return (null, null);
        }
    }

    private static async Task<bool> TryPauseAsync(GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            return await session
                .TryPauseAsync()
                .AsTask()
                .WaitAsync(OperationTimeout)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (COMException)
        {
            return false;
        }
    }

    private static async Task<bool> TryPlayAsync(GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            return await session
                .TryPlayAsync()
                .AsTask()
                .WaitAsync(OperationTimeout)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (COMException)
        {
            return false;
        }
    }

    private static string? NormalizeMediaField(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Trim();
    }

    private static string? TryGetCurrentProcessName()
    {
        try
        {
            return Path.GetFileName(Environment.ProcessPath);
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    private static string? TryGetCurrentPackageFamilyName()
    {
        try
        {
            return Package.Current?.Id?.FamilyName;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        catch (COMException)
        {
            return null;
        }
    }

    private sealed record LiveMediaCandidate(
        GlobalSystemMediaTransportControlsSession Session,
        string SourceAppUserModelId,
        string? Title,
        string? Artist);
}
