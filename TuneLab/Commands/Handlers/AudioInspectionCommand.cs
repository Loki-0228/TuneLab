using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using TuneLab.Audio;
using TuneLab.Data;
using TuneLab.Data.Synthesis;
using TuneLab.Utils;

namespace TuneLab.Commands.Handlers;

internal sealed class ProjectInspectAudioCommand : ICommand
{
    public string Path => "project inspect-audio";
    public CommandKind Kind => CommandKind.Read;
    public string AgentToolName => "inspect_audio";
    public string Brief => "Generate waveform, Mel and STFT charts of selected audio";
    public string Documentation =>
        "Inspect actual rendered audio of ONE part as an image: score notes/lyrics, waveform, 80-band HTK Mel power and log-frequency STFT, with absolute project seconds and fixed -90..0 dB scale. " +
        "The built-in agent receives the PNG as image input automatically; inspect the image before diagnosing instead of asking the user to describe sounds first. " +
        "No project edits, audio export, Python, or listening capability is involved. Uses current cached part output after effects, part volume and part gain; excludes track/master gain and other tracks. " +
        "By default uses the current piano part (or the single selected part), then piano time selection, selected notes, or the note nearest the playhead, with 0.15s context. " +
        "Optional track and part are 1-based; startSeconds/endSeconds are absolute PROJECT seconds, passed together, maximum 15 seconds. " +
        "Does not trigger re-synthesis; if the selected audio is pending or failed, wait for rendering then retry. " +
        "Charts are snapshots identified by PCM hash; regenerate after any edit/re-render. Distinguish visual observations from hypotheses and audible claims. " +
        "Score MIDI labels are targets, not extracted F0; natural sibilants, breaths and harmonics are not automatically noise. Return a location and evidence before suggesting one small repair.";
    public string ParametersJsonSchema => """
        {"type":"object","properties":{
          "track":{"type":"integer","description":"1-based track number; requires part."},
          "part":{"type":"integer","description":"1-based part number within track; requires track."},
          "startSeconds":{"type":"number","description":"Absolute project start seconds; requires endSeconds."},
          "endSeconds":{"type":"number","description":"Absolute project end seconds; at most 15s after startSeconds."}
        },"additionalProperties":false}
        """;

    public async Task<CommandResult> ExecuteAsync(CommandArgs args, CommandContext ctx, CancellationToken cancellationToken)
    {
        if (ctx.Project is not { } project) return CommandResult.Fail("no_project", "No project is open.");
        var (snapshot, error) = await ctx.OnMainThread(() => Capture(project, ctx, args));
        if (error is { } e) return CommandResult.Fail(e.Code, e.Message);
        var image = await Task.Run(() => AudioInspection.Render(snapshot!, cancellationToken), cancellationToken);
        var data = new JsonObject
        {
            ["title"] = snapshot!.Title, ["startSeconds"] = snapshot.StartTime, ["endSeconds"] = snapshot.EndTime,
            ["sampleRate"] = snapshot.SampleRate, ["sourceSha256"] = snapshot.Hash,
            ["peak"] = image.Peak, ["rms"] = image.Rms, ["nonFiniteSamples"] = image.NonFiniteSamples,
            ["width"] = 1600, ["height"] = 1160, ["fftSize"] = AudioInspection.FftSize,
            ["hopSamples"] = AudioInspection.Hop, ["melBands"] = AudioInspection.MelBands,
            ["melScale"] = "HTK, triangular filters normalized by sum of weights",
            ["powerReference"] = "1.0; squared single-sided amplitude with Hann coherent-gain correction; no per-image peak normalization",
            ["floorDb"] = AudioInspection.FloorDb, ["ceilingDb"] = AudioInspection.CeilingDb,
            ["warning"] = snapshot.Warning,
            ["imageBytes"] = image.Png.Length,
        };
        return CommandResult.Ok(data, [new CommandImage(image.Png, "image/png")]);
    }

    internal static (AudioInspectionSnapshot? Snapshot, CommandError? Error) Capture(IProject project, CommandContext ctx, CommandArgs args)
    {
        (AudioInspectionSnapshot?, CommandError?) Fail(string code, string message) => (null, new CommandError(code, message));
        int? trackNumber = args.Json.GetIntOrNull("track"), partNumber = args.Json.GetIntOrNull("part");
        IPart? part;
        if (trackNumber.HasValue != partNumber.HasValue) return Fail("part_needs_track", "Pass both track and part, or omit both for the editor selection.");
        if (trackNumber is { } t && partNumber is { } p)
        {
            if (t < 1 || t > project.Tracks.Count) return Fail("bad_track", "Track number is out of range.");
            var track = project.Tracks[t - 1];
            if (p < 1 || p > track.Parts.Count) return Fail("bad_part", "Part number is out of range.");
            part = track.Parts.ElementAt(p - 1);
        }
        else
        {
            part = ctx.EditorState?.CurrentPart;
            if (part == null)
            {
                var selected = project.Tracks.SelectMany(track => track.Parts).Where(p => p.IsSelected).Take(2).ToArray();
                if (selected.Length != 1) return Fail("no_target", "Open a piano part or select exactly one part, then retry inspect_audio. In headless mode pass track and part.");
                part = selected[0];
            }
        }
        double? givenStart = args.Json.GetDoubleOrNull("startSeconds"), givenEnd = args.Json.GetDoubleOrNull("endSeconds");
        if (givenStart.HasValue != givenEnd.HasValue) return Fail("half_a_window", "Pass startSeconds and endSeconds together.");
        double start = part.StartTime(), end = part.EndTime();
        var notes = part is IMidiPart midi ? midi.Notes.ToArray() : [];
        if (givenStart is { } a && givenEnd is { } b)
        {
            if (!double.IsFinite(a) || !double.IsFinite(b) || b <= a) return Fail("bad_range", "The time range must be finite and nonempty.");
            start = a; end = b;
        }
        else if (ReferenceEquals(part, ctx.EditorState?.CurrentPart) && ctx.EditorState?.PianoSelection is { } range)
        {
            start = part.TempoManager.GetTime(range.StartTick); end = part.TempoManager.GetTime(range.EndTick);
        }
        else if (notes.Length > 0)
        {
            var targets = notes.Where(n => n.IsSelected && n.GlobalStartPos() < part.EndPos() && n.GlobalEndPos() > part.StartPos()).ToArray();
            if (targets.Length == 0)
            {
                double time = ctx.EditorStatus?.PlayheadTime ?? start;
                var nearest = notes.Where(n => n.GlobalStartPos() < part.EndPos() && n.GlobalEndPos() > part.StartPos())
                    .OrderBy(n => Math.Max(Math.Max(n.StartTime - time, time - n.EndTime), 0)).FirstOrDefault();
                targets = nearest == null ? [] : [nearest];
            }
            if (targets.Length > 0) { start = targets.Min(n => n.StartTime) - 0.15; end = targets.Max(n => n.EndTime) + 0.15; }
        }
        start = Math.Max(start, part.StartTime()); end = Math.Min(end, part.EndTime());
        if (end <= start) return Fail("empty_window", "The requested range does not intersect the part.");
        if (end - start > 15) return Fail("range_too_long", "Select a phrase no longer than 15 seconds, or pass a smaller startSeconds/endSeconds range.");
        string warning = "";
        if (part is MidiPart rendered)
        {
            var scope = new SynthesisScope(part.Track, part, start, end);
            if (!SynthesisCompletion.Survey(project, scope).Done) return Fail("audio_pending", "The selected range is still rendering or pending. Wait for it to finish, then retry inspect_audio.");
            var facts = SynthesisCompletion.Inspect(project, scope);
            if (facts.Silent.Count > 0) return Fail("audio_failed", "Synthesis failed in the selected range; inspect the synthesis status before analyzing audio.");
            if (!rendered.SynthesizedSegments.Any(s => s.Audio.StartTime < end && s.Audio.StartTime + (double)s.Audio.Samples.Length / s.Audio.SampleRate > start))
                return Fail("no_rendered_audio", "No rendered audio is available in this range. Render the selected phrase first; score data alone is not audio evidence.");
            if (facts.Degraded.Count > 0) warning = "Effect failure: this snapshot contains passthrough audio rather than the intended full effect chain.";
        }
        else if (part is IAudioPart audioPart && audioPart.Status.Value != AudioPartStatus.Linked)
            return Fail("audio_unlinked", "The selected audio part is not loaded.");
        int rate = part.SampleRate;
        int offset = (int)Math.Round((start - part.StartTime()) * rate);
        int count = (int)Math.Round((end - start) * rate);
        if (count < 32) return Fail("range_too_short", "Select at least 32 audio samples.");
        var audio = part.GetAudioData(offset, count);
        var samples = new float[count];
        for (int i = 0; i < count; i++) samples[i] = (audio.GetLeft(i) + audio.GetRight(i)) * 0.5f;
        var annotations = notes.Where(n => n.StartTime < end && n.EndTime > start)
            .Select(n => new InspectionNote(n.StartTime, n.EndTime, n.Lyric.Value, n.Pitch.Value)).ToArray();
        string title = part.Track.Name.Value + " / " + part.Name.Value + " | 片段输出（不含轨道及主增益）";
        return (new AudioInspectionSnapshot(samples, rate, part.StartTime() + (double)offset / rate, title, annotations, warning), null);
    }

    public string Render(JsonNode? data, CommandArgs args)
        => data is not JsonObject d ? "No audio inspection was generated." :
            $"Generated a waveform + Mel + log-STFT image of {d["title"]}, project {d["startSeconds"]}–{d["endSeconds"]} s at {d["sampleRate"]} Hz. " +
            $"PCM SHA256 {d["sourceSha256"]}; peak {d["peak"]}, RMS {d["rms"]}, non-finite samples {d["nonFiniteSamples"]}. " +
            "Image input is attached by the built-in agent. Fixed -90..0 dB, 2048-sample Hann window, 256-sample hop, 80 HTK Mel bands; no peak normalization. " +
            "The note strip shows score targets, not extracted F0. Locate observed features by project seconds; do not equate a bright harmonic, breath, or consonant with noise. " +
            "Use a narrower window to inspect detail. Regenerate after re-rendering or editing; this is visual evidence, not a listening verdict. " + d["warning"];
}
