using System;

namespace Bragi.Client.Audio;

/// <summary>Where this login session's screen is: at the computer, over Remote Desktop, or nowhere.</summary>
public enum SessionPlace
{
    Console,
    Remote,
    Disconnected,
}

/// <summary>One health-check tick's verdict: why to start the audio over (null: don't),
/// and whether the capture looks stuck without a restart left to try right now.</summary>
public readonly record struct WatchResult(string? RestartReason, bool Stuck);

/// <summary>
/// Decides when the Windows VBAN link (VbanLink) starts its audio over. No
/// Windows calls in here, so the rules can be tested anywhere.
///
/// A capture can go silent without failing: after a Remote Desktop session
/// took over the login session and gave it back, the loopback capture kept
/// running and sent nothing until the tray app was restarted.
/// So besides the old check (sound plays on the device, none of it
/// reaches us) the link restarts a moment after the session moves or one of
/// its devices comes back, and when the capture stays stuck it keeps trying
/// every 30 s instead of giving up after three goes.
/// </summary>
public sealed class LinkWatch
{
    /// <summary>How long devices get to settle after a session move or a device coming back.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(2);

    /// <summary>How often a capture that stays stuck is tried again once the quick restarts are used up.</summary>
    public static readonly TimeSpan StuckRetry = TimeSpan.FromSeconds(30);

    private const int StuckTicks = 6;    // 3 s of sound on the device and none captured
    private const int QuickRestarts = 3; // in a row, without sound getting through in between
    private const float SourceThreshold = 0.01f, SentThreshold = 0.0005f;

    private int _stuck;
    private int _quick;
    private DateTime? _nextStuckRetry;
    private DateTime? _resumeAt;
    private string? _resumeReason;
    private SessionPlace? _place;

    /// <summary>Where the session is now. A change from what was seen before restarts the link once devices settle.</summary>
    public void SessionIs(SessionPlace place, DateTime now)
    {
        if (_place is { } before && before != place)
        {
            Resume(now, $"session moved from {before} to {place}");
        }
        _place = place;
    }

    /// <summary>A device the link uses became available again.</summary>
    public void DeviceReturned(string name, DateTime now) => Resume(now, $"{name} came back");

    private void Resume(DateTime now, string reason)
    {
        _resumeAt = now + Settle;
        _resumeReason = reason;
        _stuck = 0;
        _quick = 0;
        _nextStuckRetry = null;
    }

    /// <summary>One health check. sourceLevel: the peak the captured device shows; sendLevel: the peak we sent.</summary>
    public WatchResult Tick(DateTime now, bool capturing, float sourceLevel, float sendLevel)
    {
        if (_resumeAt is { } at && now >= at)
        {
            var reason = _resumeReason;
            _resumeAt = null;
            _resumeReason = null;
            _stuck = 0;
            return new WatchResult(reason, false);
        }

        if (!capturing || sourceLevel <= SourceThreshold || sendLevel >= SentThreshold)
        {
            _stuck = 0;
            if (sendLevel >= SentThreshold)
            {
                _quick = 0;
                _nextStuckRetry = null;
            }
            return new WatchResult(null, false);
        }

        if (++_stuck < StuckTicks)
        {
            return new WatchResult(null, false);
        }
        if (_quick < QuickRestarts)
        {
            _quick++;
            _stuck = 0;
            return new WatchResult("sound plays on the captured device but none of it arrives", false);
        }
        if (_nextStuckRetry is null)
        {
            _nextStuckRetry = now + StuckRetry;
        }
        else if (now >= _nextStuckRetry)
        {
            _nextStuckRetry = now + StuckRetry;
            _stuck = 0;
            return new WatchResult("capture still stuck, trying again", false);
        }
        return new WatchResult(null, true);
    }
}
