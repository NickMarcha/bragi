using System;
using System.Threading;
using Xunit;

namespace Bragi.Client.Tests;

// A mutex is re-entrant on its owning thread, so the second copy runs on a
// thread of its own, the way a second process would.
public class SingleInstanceTests
{
    private static string UniqueName() => "Bragi.Client.Tests." + Guid.NewGuid().ToString("N");

    private static SingleInstance? AcquireElsewhere(string name, TimeSpan wait)
    {
        SingleInstance? result = null;
        var t = new Thread(() =>
        {
            result = SingleInstance.TryAcquire(name, wait);
            result?.Dispose();
        });
        t.Start();
        t.Join();
        return result;
    }

    [Fact]
    public void First_copy_gets_it()
    {
        using var first = SingleInstance.TryAcquire(UniqueName(), TimeSpan.Zero);
        Assert.NotNull(first);
    }

    [Fact]
    public void Second_copy_is_turned_away()
    {
        var name = UniqueName();
        using var first = SingleInstance.TryAcquire(name, TimeSpan.Zero);
        Assert.NotNull(first);
        Assert.Null(AcquireElsewhere(name, TimeSpan.FromMilliseconds(100)));
    }

    [Fact]
    public void Next_copy_gets_it_once_the_first_exits()
    {
        var name = UniqueName();
        SingleInstance.TryAcquire(name, TimeSpan.Zero)!.Dispose();
        Assert.NotNull(AcquireElsewhere(name, TimeSpan.Zero));
    }

    [Fact]
    public void Waits_for_a_copy_that_is_exiting()
    {
        var name = UniqueName();
        using var held = new ManualResetEventSlim();
        var old = new Thread(() =>
        {
            var mine = SingleInstance.TryAcquire(name, TimeSpan.Zero)!;
            held.Set();
            Thread.Sleep(300);
            mine.Dispose();
        });
        old.Start();
        held.Wait();
        Assert.NotNull(AcquireElsewhere(name, TimeSpan.FromSeconds(5)));
        old.Join();
    }

    [Fact]
    public void Takes_over_from_a_copy_that_died()
    {
        var name = UniqueName();
        // A thread that ends while owning the mutex abandons it, like a crash.
        var dead = new Thread(() => SingleInstance.TryAcquire(name, TimeSpan.Zero));
        dead.Start();
        dead.Join();
        Assert.NotNull(AcquireElsewhere(name, TimeSpan.FromSeconds(1)));
    }
}
