using EnviousWispr.Core.Dictation;
using EnviousWispr.Core.Screen;
using EnviousWispr.Core.Sessions;
using EnviousWispr.Core.Settings;
using EnviousWispr.Services.Screen;

namespace EnviousWispr.App;

/// <summary>"Use what’s on screen": the read a dictation starts, hands to its paste, and drops.</summary>
public partial class App
{
    private WindowsScreenReader? _screenReader;

    private void OnScreenRecordingChanged(bool active)
    {
        // Only a start matters here. The read is kept until the whole dictation ends, after its paste.
        if (!active || _sessionController?.CurrentSession is not { } session || _screenReader is not { } reader)
        {
            return;
        }

        var preferences = (_presentation?.Settings.Current ?? _settings).Preferences;
        // NOTHING IS READ THAT COULD NOT BE USED: only a dictation that is polished and pasted uses it.
        reader.Begin(session.Id, session.Target, new ScreenReadSettings(
            preferences.ScreenAwarenessEnabled &&
                preferences.Polish.Provider != PolishProvider.None &&
                session.PolishIntent != DictationPolishIntent.SkipPolish &&
                !session.DeliveryOptions.CopyInsteadOfPaste,
            preferences.ScreenSkippedApps ?? []));
    }

    private ScreenTake? CurrentScreenTake(DictationSessionId session) =>
        (_presentation?.Settings.Current ?? _settings).Preferences.ScreenAwarenessEnabled
            ? _screenReader?.Ready(session)
            : null;
}
