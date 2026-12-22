using System;
using System.IO;

namespace Bragi.Client.Audio;

/// <summary>
/// A short record of why the audio link stopped or started over, in
/// audio.log next to audio.json. Without it a silent link left nothing to
/// look at afterwards. Rolls over to audio.log.1 past 256 KB.
/// </summary>
public static class AudioLog
{
    private const long MaxBytes = 256 * 1024;
    private static readonly object Lock = new();

    public static string FilePath => Path.Combine(Config.RocLinkConfig.ConfigDir, "audio.log");

    public static void Write(string message) => Write(FilePath, message, DateTime.Now);

    /// <summary>For tests: any file, any clock.</summary>
    public static void Write(string path, string message, DateTime now)
    {
        lock (Lock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (File.Exists(path) && new FileInfo(path).Length > MaxBytes)
                {
                    File.Move(path, path + ".1", overwrite: true);
                }
                File.AppendAllText(path, $"{now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A log that can't be written mustn't stop the audio.
            }
        }
    }
}
