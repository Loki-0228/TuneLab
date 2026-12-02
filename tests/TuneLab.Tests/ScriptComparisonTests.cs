using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using TuneLab.Audio;
using TuneLab.Audio.NAudio;
using TuneLab.Data;
using TuneLab.Data.Synthesis;
using TuneLab.Foundation;
using TuneLab.Scripting;
using TuneLab.SDK;
using Xunit;

namespace TuneLab.Tests;

[Collection("DataThreadProject")]
public class ScriptComparisonTests
{
    static ScriptComparisonTests() { TestVoices.EnsureBuiltIn(); AudioUtils.Init(new NAudioCodec()); }
    static ScriptRunResult Run(IProject project, string code, bool preview = false) => ScriptRunner.Run(project, null, null, null, null, null,
        ScriptLimits.Interactive, code, CancellationToken.None, preview: preview);

    [Fact]
    public async Task MixedAudioAndMidiBecomeImmutableStereoTracksAndScriptErrorsRollBack()
    {
        string root = Path.Combine(Path.GetTempPath(), "TuneLab-Comparison-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        string? prior = Environment.GetEnvironmentVariable("TUNELAB_DATA_DIR"); Environment.SetEnvironmentVariable("TUNELAB_DATA_DIR", root);
        var document = new ProjectDocument(); var project = new Project(); document.SetProject(project);
        try
        {
            int rate = AudioEngine.SampleRate.Value; string path = Path.Combine(root, "source.wav");
            var stereo = Enumerable.Range(0, rate / 2).SelectMany(_ => new[] { .25f, -.15f }).ToArray();
            using (var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(rate, 2))) writer.WriteSamples(stereo, 0, stereo.Length);
            var audioTrack = project.CreateTrack(new TrackInfo { Name = "audio" }); project.InsertTrack(0, audioTrack);
            var audio = audioTrack.CreatePart(new AudioPartInfo { Name = "audio", Path = path, EndOffset = 480 }); audioTrack.InsertPart(audio); audio.IsSelected = true;
            for (int n = 0; n < 200 && audio.Status.Value == AudioPartStatus.Loading; n++) await Task.Delay(5);
            Assert.Equal(AudioPartStatus.Linked, audio.Status.Value);
            var midiTrack = project.CreateTrack(new TrackInfo { Name = "midi", Gain = 0 }); project.InsertTrack(1, midiTrack);
            var midi = new RenderedMidi(midiTrack); midiTrack.InsertPart(midi); midi.IsSelected = true; project.Commit();
            var captured = Run(project, "const v=tl.comparison().capture('混合'); print(v.label); print(tl.comparison().versions().length);");
            Assert.True(captured.Ok, captured.Error); Assert.Contains("A", captured.Output); Assert.Equal(5, project.Tracks.Count);
            var version = Assert.Single(ComparisonSession.For(project).At(project).Versions);
            Assert.Equal(.35f, version.Audio.Samples[100], 4); Assert.Equal(-.05f, version.Audio.Samples[101], 4);
            Assert.True(version.Track.IsMute.Value); Assert.IsAssignableFrom<IAudioPart>(version.Track.Parts.First!);
            Assert.Equal(2, version.EditableTracks.Count);
            Assert.Contains(version.EditableTracks.SelectMany(t => t.Parts), p => p is IMidiPart);
            Assert.True(File.Exists(((IAudioPart)version.Track.Parts.First!).Path.Value));
            string folder = AppContext.BaseDirectory;
            while (!File.Exists(Path.Combine(folder, "TuneLab.sln"))) folder = Directory.GetParent(folder)!.FullName;
            foreach (string script in Directory.GetFiles(Path.Combine(folder, "tools", "comparison-scripts"), "*.js"))
            {
                var inspected = ScriptTools.InspectSource(Path.GetFileNameWithoutExtension(script), File.ReadAllText(script), project, null, null, () => "zh-CN");
                Assert.Null(inspected.Error); Assert.NotNull(inspected.Info);
            }
            string selectCode = File.ReadAllText(Path.Combine(folder, "tools", "comparison-scripts", "比对-选择版本.js"));
            var form = ScriptRunner.GetInputConfig(project, null, null, null, null, null, selectCode, PropertyObject.Empty, CancellationToken.None);
            Assert.Null(form.Error); Assert.NotNull(form.Config);
            var chosen = ScriptRunner.Run(project, null, null, null, null, null, ScriptLimits.Interactive, selectCode, CancellationToken.None,
                inputs: new PropertyObject(new Map<string, PropertyValue> { { "version", "1 · A · 混合" } }));
            Assert.True(chosen.Ok, chosen.Error);
            midi.Level = .7f; Assert.Equal(.35f, version.Audio.Samples[100], 4);
            int files = Directory.GetFiles(Path.Combine(root, "Comparisons")).Length;
            var failed = Run(project, "tl.comparison().capture('应回滚'); tl.comparison().play(); throw Error('rollback');");
            Assert.False(failed.Ok); Assert.Equal(5, project.Tracks.Count); Assert.Single(ComparisonSession.For(project).At(project).Versions);
            Assert.Equal(files, Directory.GetFiles(Path.Combine(root, "Comparisons")).Length); Assert.False(AudioEngine.IsPlaying);
            var preview = Run(project, "tl.comparison().capture('预览');", true); Assert.True(preview.Ok, preview.Error); Assert.Equal(5, project.Tracks.Count);
            Assert.Equal(files, Directory.GetFiles(Path.Combine(root, "Comparisons")).Length);
            var discard = Run(project, "tl.comparison().discard();"); Assert.True(discard.Ok, discard.Error); Assert.Equal(2, project.Tracks.Count);
            document.Undo(); Assert.Equal(5, project.Tracks.Count);
            var restored = Run(project, "print(tl.comparison().versions().length);"); Assert.True(restored.Ok, restored.Error); Assert.Contains("1", restored.Output);
        }
        finally { AudioEngine.ExitComparison(); document.SetProject(new Project()); Environment.SetEnvironmentVariable("TUNELAB_DATA_DIR", prior); }
    }
    [Fact]
    public void EmptySelectionFailsWithoutChangingProjectOrStartingAudio()
    {
        var document = new ProjectDocument(); document.SetProject(new Project());
        var result = Run(document.Project!, "tl.comparison().capture();");
        Assert.False(result.Ok); Assert.Empty(document.Project!.Tracks); Assert.False(AudioEngine.IsPlaying);
    }
    [Fact]
    public void SelectedNotesOverrideStaleTrackRangeAndRetainIndependentEditableContent()
    {
        string root = Path.Combine(Path.GetTempPath(), "TuneLab-NotesComparison-" + Guid.NewGuid().ToString("N"));
        string? prior = Environment.GetEnvironmentVariable("TUNELAB_DATA_DIR"); Environment.SetEnvironmentVariable("TUNELAB_DATA_DIR", root);
        var document = new ProjectDocument(); var project = new Project(); document.SetProject(project);
        try
        {
            var sourceInfo = new MidiPartInfo { Name = "source", Pos = 4800, EndOffset = 2400, Gain = -3,
                Properties = new PropertyObject(new Map<string, PropertyValue> { { "tuning", .7 } }) };
            for (int i = 0; i < 5; i++) sourceInfo.Notes.Add(new NoteInfo { Pos = i * 480, Dur = 480, Pitch = 60 + i, Lyric = "n" + i,
                Pronunciation = "a", Properties = new PropertyObject(new Map<string, PropertyValue> { { "expression", i / 10d } }) });
            sourceInfo.Pitch.Segments.Add(new System.Collections.Generic.List<Point> { new(480, .2), new(1920, -.1) });
            sourceInfo.Notes[1].LeadingPhonemes.Add(new PhonemeInfo { Symbol = "t", Duration = .03, StretchWeight = 0 });
            sourceInfo.Notes[1].BodyPhonemes.Add(new PhonemeInfo { Symbol = "a", Duration = .4, StretchWeight = 1 });
            sourceInfo.Automations.Add("dynamics", new AutomationInfo { DefaultValue = .8, Points = new() { new(480, .6), new(1920, .9) } });
            sourceInfo.Effects.Add(new EffectInfo { Id = "saved-effect", Type = "test.saved.effect", IsEnabled = false,
                Properties = new PropertyObject(new Map<string, PropertyValue> { { "wet", .4 } }) });
            sourceInfo.Vibratos.Add(new VibratoInfo { Pos = 480, Dur = 480, Frequency = 5, Amplitude = .2 });
            var track = project.CreateTrack(new TrackInfo { Name = "voice", Gain = -6, Pan = .2 }); project.InsertTrack(0, track);
            var midi = new RenderedMidi(track, sourceInfo); track.InsertPart(midi); midi.IsSelected = true;
            midi.Notes.ElementAt(1).IsSelected = true; midi.Notes.ElementAt(3).IsSelected = true; project.Commit();
            ScriptRunResult Capture(string code = "const v=tl.comparison().captureSelectedNotes(); print(v.duration);")
                => ScriptRunner.Run(project, () => midi, null, null, () => new ScriptSelection(0, 20000, 1, 1), null,
                    ScriptLimits.Interactive, code, CancellationToken.None);
            var result = Capture(); Assert.True(result.Ok, result.Error);
            var version = Assert.Single(ComparisonSession.For(project).At(project).Versions);
            Assert.Equal(1.5, version.Audio.Duration, 4);
            Assert.True(version.Audio.Samples[100] > 0);
            Assert.Equal(0, version.Audio.Samples[(int)(.75 * AudioEngine.SampleRate.Value) * 2]);
            Assert.True(version.Audio.Samples[(int)(1.25 * AudioEngine.SampleRate.Value) * 2] > 0);
            var editTrack = Assert.Single(version.EditableTracks);
            var edit = Assert.IsAssignableFrom<IMidiPart>(Assert.Single(editTrack.Parts));
            var saved = (MidiPartInfo)((IPart)edit).GetInfo(); Assert.Equal(new[] { 61, 63 }, saved.Notes.Select(n => n.Pitch));
            Assert.Equal(new[] { "n1", "n3" }, saved.Notes.Select(n => n.Lyric));
            Assert.Equal(480, saved.StartOffset); Assert.Equal(1920, saved.EndOffset); Assert.Equal(4800, saved.Pos);
            Assert.Equal(.7, saved.Properties.GetDouble("tuning")); Assert.Equal(-3, saved.Gain);
            Assert.Equal(.1, saved.Notes[0].Properties.GetDouble("expression"));
            Assert.Equal("t", Assert.Single(saved.Notes[0].LeadingPhonemes).Symbol);
            Assert.Equal(.03, saved.Notes[0].LeadingPhonemes[0].Duration);
            Assert.Equal("a", Assert.Single(saved.Notes[0].BodyPhonemes).Symbol);
            Assert.Equal(sourceInfo.Pitch.Segments[0], saved.Pitch.Segments[0]);
            Assert.Equal(.8, saved.Automations["dynamics"].DefaultValue); Assert.Single(saved.Vibratos);
            Assert.Equal("saved-effect", Assert.Single(saved.Effects).Id); Assert.Equal(.4, saved.Effects[0].Properties.GetDouble("wet"));
            Assert.Equal(sourceInfo.SoundSource.Type, saved.SoundSource.Type); Assert.Equal(sourceInfo.SoundSource.Id, saved.SoundSource.Id);
            Assert.Equal(-6, editTrack.Gain.Value); Assert.Equal(.2, editTrack.Pan.Value);
            var changed = ScriptRunner.Run(project, () => edit, null, null, null, null, ScriptLimits.Interactive,
                "tl.currentPart().notes()[0].pitch=80;", CancellationToken.None);
            Assert.True(changed.Ok, changed.Error); Assert.Equal(61, midi.Notes.ElementAt(1).Pitch.Value);
            var second = Capture(); Assert.True(second.Ok, second.Error);
            var versions = ComparisonSession.For(project).At(project).Versions;
            Assert.Equal(80, ((IMidiPart)versions[0].EditableTracks[0].Parts.First!).Notes.First!.Pitch.Value);
            Assert.Equal(61, ((IMidiPart)versions[1].EditableTracks[0].Parts.First!).Notes.First!.Pitch.Value);
            foreach (var note in midi.Notes) note.IsSelected = false;
            int count = project.Tracks.Count;
            var empty = Capture(); Assert.False(empty.Ok); Assert.Equal(count, project.Tracks.Count);
        }
        finally { AudioEngine.ExitComparison(); document.SetProject(new Project()); Environment.SetEnvironmentVariable("TUNELAB_DATA_DIR", prior); }
    }
    [Fact]
    public void AiWorkflowEditsOnlyCandidateUsingFreshVersionTracks()
    {
        string root = Path.Combine(Path.GetTempPath(), "TuneLab-AiComparison-" + Guid.NewGuid().ToString("N"));
        string? prior = Environment.GetEnvironmentVariable("TUNELAB_DATA_DIR"); Environment.SetEnvironmentVariable("TUNELAB_DATA_DIR", root);
        var document = new ProjectDocument(); var project = new Project(); document.SetProject(project);
        try
        {
            var track = project.CreateTrack(new TrackInfo { Name = "source" }); project.InsertTrack(0, track);
            var info = new MidiPartInfo { Name = "phrase", EndOffset = 960 };
            info.Notes.Add(new NoteInfo { Pos = 0, Dur = 480, Pitch = 60, Lyric = "before" });
            info.Notes.Add(new NoteInfo { Pos = 480, Dur = 480, Pitch = 62, Lyric = "outside" });
            var midi = new RenderedMidi(track, info); track.InsertPart(midi); midi.Notes.First!.IsSelected = true; project.Commit();
            ScriptRunResult RunSelected(string code) => ScriptRunner.Run(project, () => midi, null, null, null, null,
                ScriptLimits.Interactive, code, CancellationToken.None);

            // 本轮尚未提交的副本不可被当成空轨编辑；错误同时回退新轨与缓存。
            var staged = RunSelected("const c=tl.comparison(); const b=c.captureSelectedNotes('staged'); c.editableTracks(b.index);");
            Assert.False(staged.Ok); Assert.Contains("subsequent script run", staged.Error);
            Assert.Single(project.Tracks); Assert.Empty(ComparisonSession.For(project).At(project).Versions);
            Assert.Empty(Directory.GetFiles(Path.Combine(root, "Comparisons")));

            var captured = RunSelected("""
                const c=tl.comparison();
                const before=c.captureSelectedNotes('baseline');
                const candidate=c.captureSelectedNotes('candidate');
                print(JSON.stringify({baseline:before.label,candidate:candidate.label}));
                """);
            Assert.True(captured.Ok, captured.Error); Assert.Contains("\"candidate\":\"B\"", captured.Output);
            var versions = ComparisonSession.For(project).At(project).Versions;
            Assert.Equal(2, versions.Count);
            var baseline = Assert.IsAssignableFrom<IMidiPart>(Assert.Single(versions[0].EditableTracks[0].Parts));
            var candidatePart = Assert.IsAssignableFrom<IMidiPart>(Assert.Single(versions[1].EditableTracks[0].Parts));

            // 即使轨道改名，按真实版本取得的句柄仍指向候选，当前钢琴窗则仍是原片段。
            versions[1].EditableTracks[0].Name.Set("renamed"); project.Commit();
            var edited = RunSelected("""
                const c=tl.comparison(); let candidate=null;
                for(const v of c.versions()) if(v.label==='B' && v.name==='candidate') candidate=v;
                if(!candidate) throw Error('Missing candidate');
                for(const t of c.editableTracks(candidate.index))
                    for(const p of t.parts()) p.notes()[0].pitch=65;
                print(c.editableTracks()[0].parts()[0].notes()[0].pitch);
                """);
            Assert.True(edited.Ok, edited.Error); Assert.Contains("65", edited.Output);
            Assert.Equal(60, midi.Notes.First!.Pitch.Value); Assert.Equal(2, midi.Notes.Count);
            Assert.Equal(60, Assert.Single(baseline.Notes).Pitch.Value);
            Assert.Equal(65, Assert.Single(candidatePart.Notes).Pitch.Value);

            // 丢弃旧版后，重新按标识解析序号；试听轨不作为编辑目标返回。
            var shifted = RunSelected("""
                const c=tl.comparison(); c.discard(1);
                for(const v of c.versions()) if(v.label==='B') {
                    print(v.index); print(c.editableTracks(v.index).length);
                    c.editableTracks(v.index)[0].parts()[0].notes()[0].lyric='after';
                }
                """);
            Assert.True(shifted.Ok, shifted.Error); Assert.Equal("after", candidatePart.Notes.First!.Lyric.Value);
            Assert.Equal("before", midi.Notes.First!.Lyric.Value);
        }
        finally { AudioEngine.ExitComparison(); document.SetProject(new Project()); Environment.SetEnvironmentVariable("TUNELAB_DATA_DIR", prior); }
    }
    [Fact]
    public void OverlappingUnselectedNotesAreNotUsedAsTheAuditionCache()
    {
        string root = Path.Combine(Path.GetTempPath(), "TuneLab-OverlapComparison-" + Guid.NewGuid().ToString("N"));
        string? prior = Environment.GetEnvironmentVariable("TUNELAB_DATA_DIR"); Environment.SetEnvironmentVariable("TUNELAB_DATA_DIR", root);
        var document = new ProjectDocument(); var project = new Project(); document.SetProject(project);
        try
        {
            var track = project.CreateTrack(new TrackInfo()); project.InsertTrack(0, track);
            var info = new MidiPartInfo { EndOffset = 960 };
            info.Notes.Add(new NoteInfo { Pos = 0, Dur = 480, Pitch = 60 });
            info.Notes.Add(new NoteInfo { Pos = 0, Dur = 480, Pitch = 64 });
            var midi = new RenderedMidi(track, info); track.InsertPart(midi); midi.Notes.First!.IsSelected = true; project.Commit();
            var result = ScriptRunner.Run(project, () => midi, null, null, null, null, ScriptLimits.Interactive,
                "tl.comparison().captureSelectedNotes();", CancellationToken.None);
            Assert.True(result.Ok, result.Error);
            var version = Assert.Single(ComparisonSession.For(project).At(project).Versions);
            Assert.All(version.Audio.Samples, value => Assert.Equal(0, value));
            Assert.Equal(60, Assert.Single(((IMidiPart)version.EditableTracks[0].Parts.First!).Notes).Pitch.Value);
        }
        finally { AudioEngine.ExitComparison(); document.SetProject(new Project()); Environment.SetEnvironmentVariable("TUNELAB_DATA_DIR", prior); }
    }
    [Fact]
    public async Task EditableAudioOwnsItsSourceAndRebuildsAuditionCacheAfterEditing()
    {
        string root = Path.Combine(Path.GetTempPath(), "TuneLab-EditableComparison-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        string? prior = Environment.GetEnvironmentVariable("TUNELAB_DATA_DIR"); Environment.SetEnvironmentVariable("TUNELAB_DATA_DIR", root);
        var document = new ProjectDocument(); var project = new Project(); document.SetProject(project);
        try
        {
            int rate = AudioEngine.SampleRate.Value; string original = Path.Combine(root, "source.wav");
            using (var writer = new WaveFileWriter(original, WaveFormat.CreateIeeeFloatWaveFormat(rate, 2))) writer.WriteSamples(Enumerable.Repeat(.4f, rate).ToArray(), 0, rate);
            var track = project.CreateTrack(new TrackInfo()); project.InsertTrack(0, track);
            var part = track.CreatePart(new AudioPartInfo { Path = original, EndOffset = 480 }); track.InsertPart(part); part.IsSelected = true;
            for (int n = 0; n < 200 && part.Status.Value != AudioPartStatus.Linked; n++) await Task.Delay(5);
            Assert.Equal(AudioPartStatus.Linked, part.Status.Value); project.Commit();
            var captured = Run(project, "tl.comparison().captureRange();"); Assert.True(captured.Ok, captured.Error);
            var version = Assert.Single(ComparisonSession.For(project).At(project).Versions);
            var editTrack = Assert.Single(version.EditableTracks); var editable = Assert.IsAssignableFrom<IAudioPart>(Assert.Single(editTrack.Parts));
            Assert.NotEqual(original, editable.Path.Value);
            for (int n = 0; n < 200 && editable.Status.Value != AudioPartStatus.Linked; n++) await Task.Delay(5);
            Assert.Equal(AudioPartStatus.Linked, editable.Status.Value);
            var edited = Run(project, "tl.currentProject().tracks()[2].gain=-6.020599913;"); Assert.True(edited.Ok, edited.Error);
            Assert.True(version.RefreshIfReady()); Assert.Equal(.2f, version.Audio.Samples[100], 4);
            Assert.Equal(0, track.Gain.Value);
        }
        finally { AudioEngine.ExitComparison(); document.SetProject(new Project()); Environment.SetEnvironmentVariable("TUNELAB_DATA_DIR", prior); }
    }
    sealed class RenderedMidi(ITrack track, MidiPartInfo? info = null) : MidiPart(track, info ?? new MidiPartInfo { Name = "MIDI engine", EndOffset = 480 }), IMidiPart
    {
        internal float Level = .1f;
        System.Collections.Generic.IReadOnlyList<SynthesizedSegment> IMidiPart.SynthesizedSegments => new[]
        { new SynthesizedSegment(new MonoAudio(0, AudioEngine.SampleRate.Value, new float[] { .1f }), new Waveform(new float[] { .1f })) };
        System.Collections.Generic.IReadOnlyList<SynthesisDisplaySegment> IMidiPart.GetSynthesisStatus() => Array.Empty<SynthesisDisplaySegment>();
        public override IAudioData GetAudioData(int offset, int count) => new MonoAudioData(Enumerable.Repeat(Level, count).ToArray());
    }
}
