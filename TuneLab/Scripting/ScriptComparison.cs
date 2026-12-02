using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using NAudio.Wave;
using TuneLab.Audio;
using TuneLab.Data;
using TuneLab.Data.Synthesis;
using TuneLab.Foundation;
using TuneLab.SDK;

namespace TuneLab.Scripting;

// 主时间轴比对会话；声音快照存成普通音频轨，管理与播放状态属于当前工程的编辑器会话。
internal sealed class ComparisonSession
{
    static readonly ConditionalWeakTable<IProject, ComparisonSession> Sessions = new();
    internal static ComparisonSession For(IProject project) => Sessions.GetValue(project, _ => new());
    internal ComparisonState State = new();
    readonly Dictionary<Head, ComparisonState> states = new();
    internal ComparisonState At(IProject project)
    {
        if (states.TryGetValue(project.Head, out var previous)) return previous;
        states[project.Head] = State; return State;
    }
    internal void Commit(IProject project, ComparisonState value) { State = value; states[project.Head] = value; }
}
internal sealed class ComparisonState
{
    internal List<ComparisonVersion> Versions = new();
    internal int Selected, NextLabel;
    internal double AnchorTick, From, To;
    internal bool Enabled, Loop = true, ReturnOnPause = true;
    internal double Duration => Versions.Count == 0 ? 0 : Versions.Max(v => v.Audio.Duration);
    internal ComparisonState Clone(IProject project)
    {
        var copy = (ComparisonState)MemberwiseClone();
        var selected = Selected >= 0 && Selected < Versions.Count ? Versions[Selected] : null;
        copy.Versions = Versions.Where(v => project.Tracks.Contains(v.Track)).ToList();
        copy.Selected = selected == null ? 0 : Math.Max(0, copy.Versions.IndexOf(selected));
        if (copy.Versions.Count == 0) copy.Enabled = false;
        return copy;
    }
}
internal sealed class ScriptComparisonVersion(int index, string label, string name, double duration, bool active)
{
    public int Index { get; } = index;
    public string Label { get; } = label;
    public string Name { get; } = name;
    public double Duration { get; } = duration;
    public bool Active { get; } = active;
}

internal sealed class ScriptComparison
{
    readonly ScriptContext ctx;
    readonly ComparisonSession session;
    readonly ComparisonState state;
    readonly List<string> createdFiles = new();
    readonly List<(ITrack Track, PartInfo Part)> pendingTracks = new();
    readonly List<ComparisonVersion> createdVersions = new();
    bool dirty;
    string? playback;
    public ScriptComparison(ScriptContext context)
    {
        ctx = context; session = ComparisonSession.For(context.Project); state = session.At(context.Project).Clone(context.Project);
    }
    public ScriptComparisonVersion[] Versions() => state.Versions.Select((v, i) => Describe(v, i)).ToArray();
    public ScriptTrack[] EditableTracks(int index = 0)
    {
        RequireVersions(); if (index == 0) index = state.Selected + 1;
        if (index < 1 || index > state.Versions.Count) throw new ScriptApiException("Comparison version index is out of range.");
        var tracks = state.Versions[index - 1].EditableTracks;
        if (tracks.Any(t => !ctx.Project.Tracks.Contains(t)))
            throw new ScriptApiException("Editable tracks for this comparison version were removed. Inspect the current project before editing.");
        if (pendingTracks.Any(p => tracks.Contains(p.Track)))
            throw new ScriptApiException("The comparison copy is staged until this script succeeds. Read and edit its content in a subsequent script run.");
        return tracks.Select(ctx.WrapTrack).ToArray();
    }
    ScriptComparisonVersion Describe(ComparisonVersion v, int i) => new(i + 1, v.Label, v.Name, v.Audio.Duration, state.Enabled && i == state.Selected);
    public bool Loop { get => state.Loop; set { Write(); state.Loop = value; } }
    public bool ReturnOnPause { get => state.ReturnOnPause; set { Write(); state.ReturnOnPause = value; } }
    void Write() { ctx.EnsureWritable(); dirty = true; ctx.Bump(); }

    public ScriptComparisonVersion CaptureSelectedNotes(string name = "") => CaptureCore(name, true, true);
    public ScriptComparisonVersion CaptureRange(string name = "") => CaptureCore(name, false, false);
    public ScriptComparisonVersion Capture(string name = "") => CaptureCore(name, false, true);
    ScriptComparisonVersion CaptureCore(string name, bool notesOnly, bool preferNotes)
    {
        ctx.EnsureWritable();
        var project = ctx.Project;
        IPart[] parts;
        double startTick, endTick;
        var selectedMidi = ctx.CurrentMidiPart;
        var selectedNotes = selectedMidi?.Notes.Where(n => n.IsSelected).ToArray() ?? Array.Empty<INote>();
        // 钢琴窗选中的音符必须优先于残留的编排区框选和整段选中态。
        if (preferNotes && selectedMidi != null && selectedNotes.Length > 0)
        {
            notesOnly = true; parts = new IPart[] { selectedMidi };
            startTick = Math.Max(selectedMidi.StartPos(), selectedNotes.Min(n => n.GlobalStartPos()));
            endTick = Math.Min(selectedMidi.EndPos(), selectedNotes.Max(n => n.GlobalEndPos()));
        }
        else if (notesOnly) throw new ScriptApiException("Select the MIDI notes to capture in the piano roll first. No whole-part fallback is performed.");
        else if (ctx.TrackSelection is { } range)
        {
            startTick = range.StartTick; endTick = range.EndTick;
            parts = project.Tracks.Skip(range.StartTrackNumber - 1).Take(range.EndTrackNumber - range.StartTrackNumber + 1)
                .SelectMany(t => t.Parts).Where(p => p.StartPos() < endTick && p.EndPos() > startTick).ToArray();
        }
        else if (ctx.PianoSelection is { } piano && ctx.CurrentMidiPart is { } midi)
        { startTick = piano.StartTick; endTick = piano.EndTick; parts = new IPart[] { midi }; }
        else
        {
            parts = project.Tracks.SelectMany(t => t.Parts).Where(p => p.IsSelected).ToArray();
            if (parts.Length == 0) throw new ScriptApiException("Select audio/MIDI parts or a timeline range before capturing a comparison version.");
            startTick = parts.Min(p => p.StartPos()); endTick = parts.Max(p => p.EndPos());
        }
        if (parts.Length == 0) throw new ScriptApiException("The selected range contains no audio or MIDI parts.");
        double from = project.TempoManager.GetTime(startTick), to = project.TempoManager.GetTime(endTick);
        int rate = AudioEngine.SampleRate.Value;
        if (!double.IsFinite(from) || !double.IsFinite(to) || from < 0 || to <= from || to - from > 300 || to * rate >= int.MaxValue)
            throw new ScriptApiException("The comparison range must be between zero and five minutes and start at a nonnegative time.");
        if (state.Versions.Count >= 64) throw new ScriptApiException("At most 64 comparison versions are supported. Discard an unused version first.");
        long frames = (long)Math.Ceiling((to - from) * rate);
        if (state.Versions.Sum(v => v.Audio.Samples.LongLength * 4) + frames * 8 > 512L * 1024 * 1024)
            throw new ScriptApiException("Comparison snapshots exceed 512 MB. Discard unused versions first.");
        bool cacheReady = true;
        foreach (var part in parts)
        {
            if (part is IAudioPart audio && audio.Status.Value != AudioPartStatus.Linked)
                throw new ScriptApiException("The selected audio is still loading or its file is missing.");
            if (part is IMidiPart source && (source.GetSynthesisStatus().Any(s => s.StartTime < to && s.EndTime > from &&
                s.State is SynthesisDisplayState.Pending or SynthesisDisplayState.Synthesizing or SynthesisDisplayState.Failed) ||
                source.Notes.Count > 0 && !source.SynthesizedSegments.Any(s => s.Audio.Samples != null)))
            {
                if (!notesOnly) throw new ScriptApiException("Wait for synthesis of all selected MIDI parts to finish before capturing.");
                cacheReady = false;
            }
        }
        // 缓存不能从已经混合的声音中拆出重叠的未选音符，交给仅含选中音符的副本重新合成。
        if (notesOnly && selectedMidi!.Notes.Any(n => !n.IsSelected && selectedNotes.Any(s => n.GlobalStartPos() < s.GlobalEndPos() && n.GlobalEndPos() > s.GlobalStartPos())))
            cacheReady = false;
        var samples = cacheReady ? CaptureAudio(parts, from, (int)frames, rate) : new float[checked((int)frames * 2)];
        if (notesOnly && cacheReady) MaskUnselectedGaps(samples, rate, from, selectedNotes);
        string label = state.NextLabel < 26 ? ((char)('A' + state.NextLabel)).ToString() : (state.NextLabel + 1).ToString();
        string title = string.IsNullOrWhiteSpace(name) ? string.Join(" + ", parts.Select(p => p.Name.Value).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct()) : name.Trim();
        if (title.Length > 128) title = title[..128];
        if (title.Length == 0) title = "声音快照";
        string directory = Path.Combine(PathManager.TuneLabFolder, "Comparisons"); Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".wav"); createdFiles.Add(path);
        using (var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(rate, 2))) writer.WriteSamples(samples, 0, samples.Length);
        bool whole = state.To >= state.Duration - 1d / rate;
        if (state.Versions.Count == 0) { state.AnchorTick = startTick; state.From = 0; }
        double anchor = project.TempoManager.GetTime(state.AnchorTick);
        var info = new TrackInfo { Name = $"比对 {label} · {title}", Mute = true, Color = state.NextLabel % 2 == 0 ? "#BEB3FF" : "#8BD7C2" };
        var audioPart = new AudioPartInfo { Name = $"比对 {label} · {title}", Path = path, Pos = state.AnchorTick, StartOffset = 0,
            EndOffset = project.TempoManager.GetTick(anchor + (double)frames / rate) - state.AnchorTick };
        var track = project.CreateTrack(info); project.InsertTrack(project.Tracks.Count, track);
        pendingTracks.Add((track, audioPart));
        var frozen = new ComparisonAudio(samples, rate, track);
        var editable = new List<ITrack>();
        foreach (var group in parts.GroupBy(p => p.Track))
        {
            var originalTrack = group.Key;
            var editInfo = new TrackInfo { Name = $"比对 {label} · 编辑 · {originalTrack.Name.Value}", Mute = true, Solo = false,
                Gain = originalTrack.Gain.Value, Pan = originalTrack.Pan.Value, AsRefer = false, Color = info.Color };
            var editTrack = project.CreateTrack(editInfo); project.InsertTrack(project.Tracks.Count, editTrack); editable.Add(editTrack);
            foreach (var sourcePart in group)
            {
                var partInfo = sourcePart.GetInfo();
                partInfo.StartOffset = Math.Max(partInfo.StartOffset, startTick - partInfo.Pos);
                partInfo.EndOffset = Math.Min(partInfo.EndOffset, endTick - partInfo.Pos);
                if (notesOnly && sourcePart is IMidiPart midiSource && partInfo is MidiPartInfo midiInfo)
                {
                    var selected = midiSource.Notes.Select((note, index) => (note, index)).Where(pair => pair.note.IsSelected).Select(pair => pair.index).ToHashSet();
                    midiInfo.Notes = midiInfo.Notes.Where((_, index) => selected.Contains(index)).ToList();
                }
                else if (partInfo is AudioPartInfo audioInfo)
                {
                    // 音频版本也拥有独立素材，后续原文件或剪辑变化不会污染已保存版本。
                    double sourceFrom = project.TempoManager.GetTime(partInfo.Pos + partInfo.StartOffset);
                    double sourceTo = project.TempoManager.GetTime(partInfo.Pos + partInfo.EndOffset);
                    int length = (int)Math.Ceiling((sourceTo - sourceFrom) * rate);
                    var data = sourcePart.GetAudioData((int)Math.Round((sourceFrom - sourcePart.StartTime()) * rate), length);
                    var raw = new float[checked(length * 2)];
                    for (int i = 0; i < length; i++)
                    {
                        float left = data.GetLeft(i), right = data.GetRight(i);
                        raw[2 * i] = float.IsFinite(left) ? left : 0; raw[2 * i + 1] = float.IsFinite(right) ? right : 0;
                    }
                    string ownedPath = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".wav"); createdFiles.Add(ownedPath);
                    using (var writer = new WaveFileWriter(ownedPath, WaveFormat.CreateIeeeFloatWaveFormat(rate, 2))) writer.WriteSamples(raw, 0, raw.Length);
                    audioInfo.Path = ownedPath; audioInfo.Pos += audioInfo.StartOffset;
                    audioInfo.EndOffset -= audioInfo.StartOffset; audioInfo.StartOffset = 0;
                }
                pendingTracks.Add((editTrack, partInfo));
            }
        }
        var version = new ComparisonVersion(label, title, frozen, track, editable, project, startTick, endTick, path);
        createdVersions.Add(version); state.Versions.Add(version); state.NextLabel++;
        state.Selected = state.Versions.Count - 1; state.Enabled = true;
        if (whole) state.To = state.Duration;
        Write(); return Describe(version, state.Selected);
    }
    static void MaskUnselectedGaps(float[] samples, int rate, double origin, IReadOnlyList<INote> selected)
    {
        var ranges = selected.Select(n => (From: n.StartTime, To: n.EndTime)).OrderBy(r => r.From).ToArray();
        int range = 0;
        for (int frame = 0; frame < samples.Length / 2; frame++)
        {
            double t = origin + (double)frame / rate;
            while (range < ranges.Length && t >= ranges[range].To) range++;
            if (range == ranges.Length || t < ranges[range].From) samples[frame * 2] = samples[frame * 2 + 1] = 0;
        }
    }
    internal static float[] CaptureAudio(IReadOnlyList<IPart> parts, double from, int frames, int rate)
    {
        var result = new float[checked(frames * 2)];
        var graph = new AudioGraph { SampleRate = rate };
        foreach (var group in parts.GroupBy(p => p.Track))
        {
            var track = new CaptureTrack(group.Key, group.ToArray());
            int first = (int)Math.Round(from * rate);
            for (int offset = 0; offset < frames; offset += 4096)
                graph.AddData(track, first + offset, first + Math.Min(offset + 4096, frames), true, result, offset * 2);
        }
        for (int i = 0; i < result.Length; i++) if (!float.IsFinite(result[i])) result[i] = 0;
        return result;
    }
    sealed class CaptureTrack(ITrack track, IPart[] parts) : IAudioTrack
    {
        public bool IsMute => false;
        public bool IsSolo => false;
        public double Volume => ((IAudioTrack)track).Volume;
        public double Pan => track.Pan.Value;
        public double EndTime => parts.Max(p => p.EndTime());
        public IEnumerable<IAudioSource> AudioSources => parts.OrderBy(p => p.StartTime());
    }
    public ScriptComparisonVersion Select(int index)
    {
        RequireVersions();
        if (index < 1 || index > state.Versions.Count) throw new ScriptApiException("Comparison version index is 1-based and must refer to an existing version.");
        Write(); state.Selected = index - 1; state.Enabled = true;
        return Describe(state.Versions[state.Selected], state.Selected);
    }
    public ScriptComparisonVersion Next() { RequireVersions(); return Select((state.Selected + 1) % state.Versions.Count + 1); }
    public void Discard(int index = 0)
    {
        RequireVersions(); if (index == 0) index = state.Selected + 1;
        if (index < 1 || index > state.Versions.Count) throw new ScriptApiException("Comparison version index is out of range.");
        Write(); var removed = state.Versions[index - 1]; ctx.Project.RemoveTrack(removed.Track); state.Versions.RemoveAt(index - 1);
        foreach (var editable in removed.EditableTracks) if (ctx.Project.Tracks.Contains(editable)) ctx.Project.RemoveTrack(editable);
        if (index - 1 < state.Selected) state.Selected--;
        state.Selected = Math.Clamp(state.Selected, 0, Math.Max(0, state.Versions.Count - 1));
        if (state.Versions.Count == 0) { state.Enabled = false; playback = "exit"; }
        else { state.To = Math.Min(state.To, state.Duration); if (state.From >= state.To) state.From = 0; }
        // WAV 不删除：工程撤销、重做和以后重新打开都需要它。
    }
    public void SetLoop(double startTick, double endTick)
    {
        RequireVersions(); var tempo = ctx.Project.TempoManager; double origin = tempo.GetTime(state.AnchorTick);
        double from = tempo.GetTime(startTick) - origin, to = tempo.GetTime(endTick) - origin;
        if (!double.IsFinite(from) || !double.IsFinite(to) || from < -1e-6 || to <= from || to > state.Duration + 1e-6)
            throw new ScriptApiException("The loop must lie inside the comparison tracks and have a positive duration.");
        Write(); state.From = Math.Max(0, from); state.To = Math.Min(state.Duration, to); state.Loop = true; state.Enabled = true;
    }
    public void UseSelection()
    {
        if (ctx.TrackSelection is { } range) SetLoop(range.StartTick, range.EndTick);
        else if (ctx.PianoSelection is { } piano) SetLoop(piano.StartTick, piano.EndTick);
        else throw new ScriptApiException("Draw a time range over the comparison tracks before setting the loop.");
    }
    public void Play() { RequireVersions(); Write(); state.Enabled = true; playback = "play"; }
    public void Pause() { RequireVersions(); Write(); playback = "pause"; }
    public void Stop() { RequireVersions(); Write(); playback = "stop"; }
    public void Exit() { Write(); state.Enabled = false; playback = "exit"; }
    void RequireVersions()
    {
        if (state.Versions.Count == 0) throw new ScriptApiException("Capture a comparison version first.");
        state.To = Math.Min(state.To, state.Duration); if (state.From >= state.To) state.From = 0;
    }
    internal string? Validate()
    {
        if (!dirty || !state.Enabled || state.Versions.Count == 0) return null;
        double origin = ctx.Project.TempoManager.GetTime(state.AnchorTick);
        if (!double.IsFinite(origin) || origin < 0 || !double.IsFinite(state.From) || !double.IsFinite(state.To) ||
            state.From < 0 || state.To <= state.From || (origin + state.To) * AudioEngine.SampleRate.Value >= int.MaxValue)
            return "The comparison range is invalid after the script changes. Capture a new comparison range.";
        return null;
    }
    internal void Finish(bool rollback)
    {
        if (rollback)
        {
            foreach (string path in createdFiles) try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            return;
        }
        if (!dirty) return;
        session.Commit(ctx.Project, state);
        foreach (var version in createdVersions) version.BindEditableContent();
        if (!state.Enabled || state.Versions.Count == 0) { AudioEngine.ExitComparison(); return; }
        double origin = ctx.Project.TempoManager.GetTime(state.AnchorTick);
        AudioEngine.ConfigureComparison(state.Versions[state.Selected].Audio, origin, origin + state.From, origin + state.To, state.Loop, state.ReturnOnPause);
        switch (playback)
        {
            case "play": AudioEngine.Play(); break;
            case "pause": AudioEngine.Pause(); break;
            case "stop": AudioEngine.Pause(); AudioEngine.Seek(origin + state.From); break;
        }
    }
    internal void PrepareCommit()
    {
        // 通过校验后才启动音频片段的异步解码，避免错误/preview 回滚时新 WAV 仍被解码线程占用。
        foreach (var pending in pendingTracks)
            if (ctx.Project.Tracks.Contains(pending.Track)) pending.Track.InsertPart(pending.Track.CreatePart(pending.Part));
        pendingTracks.Clear();
    }
}
