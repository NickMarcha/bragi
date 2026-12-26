using System;
using System.IO;

namespace Bragi.Client.Audio;

/// <summary>
/// audio.alive next to audio.log: the audio link's health check writes the
/// time to it every 30 s. When the app runs but the file is minutes old, the
/// link hangs, which a watchdog can't tell from the process list.
/// </summary>
public static class AudioAlive
{
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(30);

    public static string FilePath => Path.Combine(Config.RocLinkConfig.ConfigDir, "audio.alive");

    public static void Write(string path, DateTime now)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, $"{now:yyyy-MM-dd HH:mm:ss}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Tried again 30 s later.
        }
    }
}
