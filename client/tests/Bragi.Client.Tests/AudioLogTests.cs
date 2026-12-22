using Bragi.Client.Audio;
using Xunit;

namespace Bragi.Client.Tests;

public class AudioLogTests
{
    [Fact]
    public void Lines_get_a_timestamp_and_a_full_log_rolls_over()
    {
        var dir = Directory.CreateTempSubdirectory("bragi-audiolog");
        var path = Path.Combine(dir.FullName, "audio.log");
        var now = new DateTime(2026, 12, 22, 2, 30, 0);

        AudioLog.Write(path, "Restarting the audio: session moved from Remote to Console", now);
        Assert.Equal("2026-12-22 02:30:00 Restarting the audio: session moved from Remote to Console",
            File.ReadAllLines(path).Single());

        File.AppendAllText(path, new string('x', 300 * 1024));
        AudioLog.Write(path, "after", now);

        Assert.True(File.Exists(path + ".1"));
        Assert.Equal("2026-12-22 02:30:00 after", File.ReadAllLines(path).Single());
        dir.Delete(recursive: true);
    }
}
