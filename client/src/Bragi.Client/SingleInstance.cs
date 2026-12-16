using System;
using System.Threading;

namespace Bragi.Client;

/// <summary>
/// Keeps one tray app per user session. A second copy exits before it opens
/// the hub connection or the VBAN socket.
///
/// sage ended up with three trays after a reboot (deck-assistant #174): the
/// Run key started one, and a watchdog task started two more while the
/// Velopack stub was still bringing the first one up. All three connected to
/// the hub and only one could hold the VBAN port.
///
/// The mutex is per session (no Global\ prefix), on Linux as well, so two
/// users logged in at once each get their own tray.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    public const string Name = "Bragi.Client.Tray";

    private readonly Mutex _mutex;

    private SingleInstance(Mutex mutex) => _mutex = mutex;

    /// <summary>The instance that now owns <paramref name="name"/>, or null when
    /// another process still holds it after <paramref name="wait"/>. Waiting
    /// covers an update restart, where the old version may still be exiting.
    /// Release it with Dispose on the thread that acquired it.</summary>
    public static SingleInstance? TryAcquire(string name, TimeSpan wait)
    {
        var mutex = new Mutex(false, name);
        try
        {
            if (!mutex.WaitOne(wait))
            {
                mutex.Dispose();
                return null;
            }
        }
        catch (AbandonedMutexException)
        {
            // The last owner died without releasing it. This thread owns it now.
        }
        return new SingleInstance(mutex);
    }

    public void Dispose()
    {
        _mutex.ReleaseMutex();
        _mutex.Dispose();
    }
}
