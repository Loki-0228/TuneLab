using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Threading;
using NAudio.Wave;
using TuneLab.Audio;
using TuneLab.Data;
using TuneLab.Data.Synthesis;
using TuneLab.Foundation;

namespace TuneLab.Scripting;

// 可编辑内容是版本本体；WAV/float 数组只是可重建的试听缓存。
internal sealed class ComparisonVersion(string label, string name, ComparisonAudio audio, ITrack track,
    IReadOnlyList<ITrack> editableTracks, IProject project, double startTick, double endTick, string cachePath)
{
    internal string Label { get; } = label;
    internal string Name { get; } = name;
    internal ComparisonAudio Audio { get; private set; } = audio;
    internal ITrack Track { get; } = track;
    internal IReadOnlyList<ITrack> EditableTracks { get; } = editableTracks;
    bool dirty, queued;
    int retries;
    readonly HashSet<IPart> subscribedParts = new();
    internal void BindEditableContent()
    {
        foreach (var edit in EditableTracks)
            edit.Modified.Subscribe(MarkDirty);
        MarkDirty();
    }
    void BindParts()
    {
        foreach (var edit in EditableTracks)
        {
            foreach (var part in edit.Parts)
            {
                if (!subscribedParts.Add(part)) continue;
                if (part is IMidiPart midi) midi.SynthesisStatusChanged.Subscribe(MarkDirty);
                else if (part is IAudioPart source) source.AudioChanged.Subscribe(MarkDirty);
            }
        }
    }
    void MarkDirty() { BindParts(); dirty = true; retries = 0; QueueRefresh(); }
    void QueueRefresh()
    {
        if (!dirty || queued || Application.Current == null) return;
        queued = true;
        Dispatcher.UIThread.Post(() =>
        {
            queued = false;
            try { RefreshIfReady(); }
            catch (IOException) { if (++retries <= 5) DispatcherTimer.RunOnce(QueueRefresh, TimeSpan.FromMilliseconds(100)); }
            catch (Exception ex) { dirty = false; Log.Warning("Comparison cache refresh failed: " + ex); }
        });
    }
    internal bool RefreshIfReady()
    {
        if (!dirty || !project.Tracks.Contains(Track) || EditableTracks.Any(t => !project.Tracks.Contains(t))) return false;
        var parts = EditableTracks.SelectMany(t => t.Parts).ToArray();
        if (parts.Length == 0) return false;
        double from = project.TempoManager.GetTime(startTick), to = project.TempoManager.GetTime(endTick);
        foreach (var part in parts)
        {
            if (part is IAudioPart source && source.Status.Value != AudioPartStatus.Linked) return false;
            if (part is IMidiPart midi && (midi.IsSynthesisBatching || midi.GetSynthesisStatus().Any(s => s.StartTime < to && s.EndTime > from &&
                s.State is SynthesisDisplayState.Pending or SynthesisDisplayState.Synthesizing or SynthesisDisplayState.Failed) ||
                !midi.SynthesizedSegments.Any(s => s.Audio.Samples != null))) return false;
        }
        int rate = AudioEngine.SampleRate.Value;
        if (!double.IsFinite(from) || !double.IsFinite(to) || to <= from || to - from > 300) return false;
        int frames = (int)Math.Ceiling((to - from) * rate);
        var samples = ScriptComparison.CaptureAudio(parts, from, frames, rate);
        string temporary = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var writer = new WaveFileWriter(temporary, WaveFormat.CreateIeeeFloatWaveFormat(rate, 2))) writer.WriteSamples(samples, 0, samples.Length);
            File.Move(temporary, cachePath, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        var previous = Audio; Audio = new ComparisonAudio(samples, rate, Track); dirty = false;
        foreach (var source in Track.Parts.OfType<IAudioPart>()) source.Reload();
        AudioEngine.ReplaceComparisonAudio(previous, Audio);
        return true;
    }
}
