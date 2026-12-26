using System.Runtime.Versioning;
using Bragi.Client.Audio;
using Xunit;

namespace Bragi.Client.Tests;

/// <summary>
/// Restarting the audio holds the link's lock while it waits for Windows and
/// for NAudio's threads. If one of those threads waits for the lock in turn,
/// neither moves again: after a Remote Desktop session the tray sat like that
/// for two days with 32,000 threads. Each test holds the lock as a restart
/// does and checks that the caller gets away anyway.
/// </summary>
[SupportedOSPlatform("windows")]
public class VbanLinkLockTests
{
    private static async Task ReturnsWhileLocked(Action<VbanLink> call, bool alreadyChecking = false)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the VBAN link is Windows only");
        var link = new VbanLink("127.0.0.1", 6980, "FromHub", "ToHub");
        using var release = new ManualResetEventSlim();
        using var held = new ManualResetEventSlim();
        var restart = new Thread(() =>
        {
            lock (link._lock)
            {
                held.Set();
                release.Wait();
                link.Dispose(); // before anyone waiting gets in, so nothing is logged
            }
        });
        restart.Start();
        held.Wait(TestContext.Current.CancellationToken);
        try
        {
            if (alreadyChecking)
            {
                // The timer's own check is stuck on the lock by now.
                await Task.Delay(1200, TestContext.Current.CancellationToken);
            }
            var done = Task.Factory.StartNew(() => call(link), TaskCreationOptions.LongRunning);
            Assert.Same(done, await Task.WhenAny(done, Task.Delay(2000, TestContext.Current.CancellationToken)));
        }
        finally
        {
            release.Set();
            restart.Join();
        }
    }

    [Fact]
    public Task A_stopping_audio_thread_doesnt_wait_for_the_lock() =>
        ReturnsWhileLocked(link => link.SessionFailed(null!, "Playing the headset mic"));

    [Fact]
    public Task Windows_device_notification_doesnt_wait_for_the_lock() =>
        ReturnsWhileLocked(link => link.DeviceBecameActive("some device"));

    [Fact]
    public async Task Working_health_check_says_so_in_the_alive_file()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the VBAN link is Windows only");
        var dir = Directory.CreateTempSubdirectory("bragi-alive");
        var path = Path.Combine(dir.FullName, "audio.alive");
        using (new VbanLink("127.0.0.1", 6980, "FromHub", "ToHub", path))
        {
            for (var i = 0; i < 50 && !File.Exists(path); i++)
            {
                await Task.Delay(100, TestContext.Current.CancellationToken);
            }
        }
        Assert.True(File.Exists(path));
        await Task.Delay(200, TestContext.Current.CancellationToken); // a check still writing
        dir.Delete(recursive: true);
    }

    [Fact]
    public Task Health_checks_dont_pile_up_behind_a_stuck_one() =>
        ReturnsWhileLocked(link => link.HealthCheck(), alreadyChecking: true);
}
