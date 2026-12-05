using System.Diagnostics;
using Guide.Streaming;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Guide.Streaming.Tests;

public sealed class PlaylistAndMusicTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("guide-tests-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void ADirectoryGivesItsAudioFilesInTheOrderOfTheirNames()
    {
        foreach (var name in new[] { "b.mp3", "A.wav", "notes.txt", "c.flac" })
            File.WriteAllText(Path.Combine(_directory, name), "");

        var files = PlaylistFile.Read(_directory).Select(Path.GetFileName);

        Assert.Equal(["A.wav", "b.mp3", "c.flac"], files);
    }

    [Fact]
    public void AnM3uPlaylistHasPathsRelativeToItsDirectory()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "songs"));
        File.WriteAllText(Path.Combine(_directory, "songs", "one.mp3"), "");
        var playlist = Path.Combine(_directory, "list.m3u");
        File.WriteAllLines(playlist, ["#EXTM3U", "#EXTINF:10,One", "songs/one.mp3", "missing.mp3", ""]);

        var files = PlaylistFile.Read(playlist);

        Assert.Equal([Path.Combine(_directory, "songs", "one.mp3")], files);
    }

    [Fact]
    public void AnEmptyQueueGivesSilence()
    {
        using var music = new MusicQueue(NullLogger.Instance);
        var samples = Enumerable.Repeat((short)1, 100).ToArray();

        music.Read(samples);

        Assert.All(samples, sample => Assert.Equal(0, sample));
    }

    [Fact]
    public void TheQueueDecodesAFileWithFfmpeg()
    {
        if (!StreamEncoder.IsAvailable())
            return;

        var tone = Path.Combine(_directory, "tone.wav");
        using (var ffmpeg = Process.Start("ffmpeg",
                   ["-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "sine=frequency=440:duration=1", tone]))
            ffmpeg.WaitForExit();

        using var music = new MusicQueue(NullLogger.Instance);
        music.Add(tone);
        var samples = new short[MusicQueue.SampleRate / 10 * 2];
        var heard = false;
        for (var attempt = 0; attempt < 50 && !heard; attempt++)
        {
            Thread.Sleep(20);
            music.Read(samples);
            heard = samples.Any(sample => sample != 0);
        }

        Assert.True(heard);
    }

    [Fact]
    public void StopEndsTheLoop()
    {
        using var music = new MusicQueue(NullLogger.Instance) { Loop = true };
        music.Add(Path.Combine(_directory, "missing.mp3"));
        music.Add(Path.Combine(_directory, "other.mp3"));

        music.Stop();

        Assert.Contains("\"queue\": []", music.ToJson());
    }
}
