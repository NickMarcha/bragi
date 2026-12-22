using Bragi.Client.Audio;
using Xunit;

namespace Bragi.Client.Tests;

/// <summary>When the Windows VBAN link starts its audio over (LinkWatch).</summary>
public class LinkWatchTests
{
    private static readonly DateTime T0 = new(2026, 12, 22, 1, 20, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(500);

    /// <summary>Ticks with sound on the device and nothing captured; the first restart reason, if any.</summary>
    private static (string? Reason, DateTime At) RunStuck(LinkWatch watch, DateTime from, int ticks)
    {
        var now = from;
        for (var i = 0; i < ticks; i++)
        {
            now += Tick;
            var result = watch.Tick(now, capturing: true, sourceLevel: 0.2f, sendLevel: 0f);
            if (result.RestartReason is { } reason)
            {
                return (reason, now);
            }
        }
        return (null, now);
    }

    [Fact]
    public void Sound_on_the_device_but_none_captured_for_3_s_restarts()
    {
        var watch = new LinkWatch();

        var (reason, at) = RunStuck(watch, T0, 10);

        Assert.NotNull(reason);
        Assert.Equal(T0 + 6 * Tick, at);
    }

    [Fact]
    public void Silence_on_the_device_is_not_a_stuck_capture()
    {
        var watch = new LinkWatch();
        var now = T0;
        for (var i = 0; i < 20; i++)
        {
            now += Tick;
            Assert.Null(watch.Tick(now, capturing: true, sourceLevel: 0f, sendLevel: 0f).RestartReason);
        }
    }

    [Fact]
    public void After_three_quick_restarts_it_keeps_retrying_every_30_s_instead_of_giving_up()
    {
        var watch = new LinkWatch();
        var now = T0;
        for (var i = 0; i < 3; i++)
        {
            var (reason, at) = RunStuck(watch, now, 10);
            Assert.NotNull(reason);
            now = at;
        }

        // Out of quick restarts: it reports the problem and waits.
        var waiting = RunStuck(watch, now, 40);
        Assert.Null(waiting.Reason);
        Assert.True(watch.Tick(waiting.At + Tick, true, 0.2f, 0f).Stuck);

        // ...but tries again, about every 30 s.
        var (retry, retryAt) = RunStuck(watch, waiting.At + Tick, 60);
        Assert.NotNull(retry);
        Assert.InRange(retryAt - now, TimeSpan.FromSeconds(29), TimeSpan.FromSeconds(35));
    }

    [Fact]
    public void Sound_getting_through_gives_back_the_quick_restarts()
    {
        var watch = new LinkWatch();
        var now = T0;
        for (var i = 0; i < 3; i++)
        {
            now = RunStuck(watch, now, 10).At;
        }

        now += Tick;
        watch.Tick(now, capturing: true, sourceLevel: 0.2f, sendLevel: 0.2f);

        var (reason, at) = RunStuck(watch, now, 10);
        Assert.NotNull(reason);
        Assert.Equal(now + 6 * Tick, at);
    }

    [Fact]
    public void Coming_back_from_remote_desktop_restarts_once_the_devices_settle()
    {
        var watch = new LinkWatch();
        watch.SessionIs(SessionPlace.Console, T0);
        watch.SessionIs(SessionPlace.Remote, T0 + TimeSpan.FromMinutes(1));
        var back = T0 + TimeSpan.FromMinutes(5);
        watch.SessionIs(SessionPlace.Console, back);

        Assert.Null(watch.Tick(back + Tick, capturing: true, sourceLevel: 0f, sendLevel: 0f).RestartReason);
        var result = watch.Tick(back + LinkWatch.Settle, capturing: true, sourceLevel: 0f, sendLevel: 0f);

        Assert.Contains("Console", result.RestartReason);
        Assert.Null(watch.Tick(back + LinkWatch.Settle + Tick, capturing: true, sourceLevel: 0f, sendLevel: 0f).RestartReason);
    }

    [Fact]
    public void The_first_look_at_the_session_is_not_a_move()
    {
        var watch = new LinkWatch();
        watch.SessionIs(SessionPlace.Console, T0);
        watch.SessionIs(SessionPlace.Console, T0 + Tick);

        Assert.Null(watch.Tick(T0 + TimeSpan.FromSeconds(10), capturing: true, sourceLevel: 0f, sendLevel: 0f).RestartReason);
    }

    [Fact]
    public void A_session_move_resets_the_quick_restarts()
    {
        var watch = new LinkWatch();
        watch.SessionIs(SessionPlace.Console, T0);
        var now = T0;
        for (var i = 0; i < 3; i++)
        {
            now = RunStuck(watch, now, 10).At;
        }

        watch.SessionIs(SessionPlace.Remote, now);
        watch.SessionIs(SessionPlace.Console, now + Tick);
        now = now + Tick + LinkWatch.Settle;
        Assert.NotNull(watch.Tick(now, capturing: true, sourceLevel: 0f, sendLevel: 0f).RestartReason);

        var (reason, at) = RunStuck(watch, now, 10);
        Assert.NotNull(reason);
        Assert.Equal(now + 6 * Tick, at);
    }

    [Fact]
    public void A_device_coming_back_restarts_once_it_settles()
    {
        var watch = new LinkWatch();
        watch.DeviceReturned("Speakers", T0);

        Assert.Null(watch.Tick(T0 + Tick, capturing: false, sourceLevel: 0f, sendLevel: 0f).RestartReason);
        Assert.Contains("Speakers", watch.Tick(T0 + LinkWatch.Settle, capturing: false, sourceLevel: 0f, sendLevel: 0f).RestartReason);
    }
}
