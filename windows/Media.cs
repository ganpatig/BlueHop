using Windows.Media.Control;

namespace BlueHop;

/// <summary>Pauses whatever is playing (music apps, browsers) through Windows' media controls.</summary>
public static class Media
{
    public static async Task PauseAll()
    {
        try
        {
            var mgr = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            foreach (var s in mgr.GetSessions())
            {
                var info = s.GetPlaybackInfo();
                if (info?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                {
                    Log.Write($"pausing {s.SourceAppUserModelId}");
                    await s.TryPauseAsync();
                }
            }
        }
        catch (Exception e) { Log.Write("pause: " + e.Message); }
    }
}
