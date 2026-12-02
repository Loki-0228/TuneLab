using System;
using System.Collections.Generic;
using System.Linq;
using TuneLab.Audio;
using Xunit;

namespace TuneLab.Tests;

public class ComparisonPlaybackTests
{
    static ComparisonAudio Audio(float value, int frames = 2000, int rate = 48000) => new(Enumerable.Repeat(value, frames * 2).ToArray(), rate);
    [Fact]
    public void WrapsInsideAudioCallbackAndPreservesExactStereoSamples()
    {
        var t = new ComparisonPlayback { SampleRate = 48000 }; var graph = new AudioGraph { SampleRate = 48000 };
        var data = Enumerable.Range(0, 20).SelectMany(i => new[] { i / 100f, -i / 100f }).ToArray();
        t.Configure(new(data, 48000), 10, 10 + 3d / 48000, 10 + 6d / 48000, true, true); t.Play();
        var output = new float[16]; t.Read(graph, output, 0, 8);
        for (int i = 0; i < 8; i++) { Assert.Equal((3 + i % 3) / 100f, output[2 * i], 4); Assert.Equal(-output[2 * i], output[2 * i + 1], 4); }
    }
    [Fact]
    public void SwitchKeepsPositionAcrossRatesAndCrossfades()
    {
        var t = new ComparisonPlayback { SampleRate = 48000 }; var graph = new AudioGraph { SampleRate = 48000 };
        t.Configure(Audio(.2f), 0, 0, .04, true, true); t.Seek(.005); t.Play(); t.Read(graph, new float[200], 0, 100);
        double before = t.Time; t.Configure(Audio(.8f, 1000, 24000), 0, 0, .04, true, true); Assert.Equal(before, t.Time);
        var output = new float[600]; t.Read(graph, output, 0, 300); Assert.Equal(.2f, output[0], 4); Assert.Equal(.8f, output[^1], 4);
    }
    [Fact]
    public void PauseReturnsToThisPlaybackAnchorAndShortVersionsPadSilence()
    {
        var t = new ComparisonPlayback { SampleRate = 48000 }; var graph = new AudioGraph { SampleRate = 48000 };
        t.Configure(Audio(.4f, 4), 0, 0, .01, true, true); t.Seek(2d / 48000); t.Play();
        var output = new float[16]; t.Read(graph, output, 0, 8); Assert.Equal(.4f, output[0]); Assert.All(output.Skip(4), v => Assert.Equal(0, v));
        t.Pause(); Assert.Equal(2d / 48000, t.Time, 8);
        t.Configure(Audio(.4f), 0, 0, .01, true, false); t.Play(); t.Read(graph, new float[20], 0, 10); var time = t.Time; t.Pause(); Assert.Equal(time, t.Time);
    }
    [Fact]
    public void OneShotStopsAndRemovedComparisonTrackCannotKeepPlaying()
    {
        var t = new ComparisonPlayback { SampleRate = 48000 }; var graph = new AudioGraph { SampleRate = 48000 };
        t.Configure(Audio(.4f), 0, 0, 3d / 48000, false, true); t.Play(); t.Read(graph, new float[20], 0, 10);
        Assert.False(t.IsPlaying); Assert.True(t.ConsumeStopped()); Assert.Equal(0, t.Time);
        t.Configure(Audio(.4f) with { Owner = new EmptyTrack() }, 0, 0, .01, true, true); t.Play(); t.Read(graph, new float[20], 0, 10);
        Assert.False(t.IsComparing); Assert.False(t.IsPlaying);
    }
    [Fact]
    public void ReplacingEditedVersionCacheKeepsPlaybackPosition()
    {
        var t = new ComparisonPlayback { SampleRate = 48000 }; var graph = new AudioGraph { SampleRate = 48000 };
        var first = Audio(.2f); t.Configure(first, 0, 0, .04, true, true); t.Seek(.01); t.Play();
        var before = t.Time; t.ReplaceAudio(first, Audio(.8f)); Assert.Equal(before, t.Time);
        var buffer = new float[600]; t.Read(graph, buffer, 0, 300);
        Assert.Equal(.2f, buffer[0], 4); Assert.Equal(.8f, buffer[^1], 4); Assert.True(t.IsPlaying);
    }
    sealed class EmptyTrack : IAudioTrack
    {
        public bool IsMute => false; public bool IsSolo => false; public double Volume => 1; public double Pan => 0; public double EndTime => 0;
        public IEnumerable<IAudioSource> AudioSources => Array.Empty<IAudioSource>();
    }
}
