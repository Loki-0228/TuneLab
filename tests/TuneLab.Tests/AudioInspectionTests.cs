using System.Reflection;
using System.Text.Json.Nodes;
using SkiaSharp;
using TuneLab.Agent;
using TuneLab.Agent.Models;
using TuneLab.Audio;
using TuneLab.Commands;
using TuneLab.Commands.Handlers;
using TuneLab.Data;
using TuneLab.SDK;
using Xunit;

namespace TuneLab.Tests;

[Collection("DataThreadProject")]
public class AudioInspectionTests
{
    static readonly byte[] TinyPng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    [Fact]
    public void SpectrumKeepsAbsoluteLevelAndKnownFrequency()
    {
        const int rate = 48000, bin = 32;
        var samples = Enumerable.Range(0, rate).Select(i => (float)(0.5 * Math.Sin(2 * Math.PI * bin * i / AudioInspection.FftSize))).ToArray();
        var power = AudioInspection.PowerSpectrum(samples, AudioInspection.FftSize, AudioInspection.Hop, default);
        int frame = power.Length / 2;
        Assert.Equal(bin, Array.IndexOf(power[frame], power[frame].Max()));
        Assert.InRange(10 * Math.Log10(power[frame][bin]), -6.03, -6.01);
        var quiet = AudioInspection.PowerSpectrum(samples.Select(v => v * 0.1f).ToArray(), AudioInspection.FftSize, AudioInspection.Hop, default);
        Assert.InRange(10 * Math.Log10(quiet[frame][bin] / power[frame][bin]), -20.01, -19.99);
        var mel = AudioInspection.MelSpectrum(power, rate, 16000);
        Assert.All(mel, row => { Assert.Equal(80, row.Length); Assert.All(row, value => Assert.True(double.IsFinite(value) && value >= 0)); });
    }

    [Fact]
    public void RenderProducesReadablePngAndReportsInvalidPcm()
    {
        var samples = Enumerable.Range(0, 16000).Select(i => (float)(0.3 * Math.Sin(2 * Math.PI * 440 * i / 16000))).ToArray();
        samples[100] = float.NaN;
        var snapshot = new AudioInspectionSnapshot(samples, 16000, 17.5, "Test / voice", [new InspectionNote(17.7, 18.2, "字", 69)]);
        var image = AudioInspection.Render(snapshot);
        Assert.Equal(1, image.NonFiniteSamples);
        Assert.InRange(image.Peak, 0.29, 0.31);
        Assert.InRange(image.Rms, 0.20, 0.22);
        using var bitmap = SKBitmap.Decode(image.Png);
        Assert.Equal(1600, bitmap.Width); Assert.Equal(1160, bitmap.Height);
        Assert.True(bitmap.Pixels.Distinct().Count() > 30);
        Assert.True(float.IsNaN(samples[100])); // Analysis sanitizes a copy, never its input.
        Assert.Throws<OperationCanceledException>(() => AudioInspection.Render(snapshot, new CancellationToken(true)));
    }

    [Fact]
    public void ScoreAloneIsNeverReportedAsRenderedAudio()
    {
        TestVoices.EnsureBuiltIn();
        var info = new ProjectInfo { Tempos = { new TempoInfo { Pos = 0, Bpm = 120 } } };
        var track = new NativeTrackInfo { Name = "Lead" };
        track.Parts.Add(new MidiPartInfo { Pos = 960, EndOffset = 1920, Notes = { new NoteInfo { Pos = 0, Dur = 480, Pitch = 60 } } });
        info.Tracks.Add(track);
        var document = new ProjectDocument(); document.SetProject(new Project(info));
        var context = new CommandContext { Project = document.Project };
        var command = new ProjectInspectAudioCommand();
        var result = command.ExecuteAsync(CommandArgs.Parse("{\"track\":1,\"part\":1}"), context, default).GetAwaiter().GetResult();
        Assert.True(result.IsError); Assert.Null(result.Images);
        Assert.Contains(result.Error!.Value.Code, new[] { "audio_pending", "no_rendered_audio" });
        result = command.ExecuteAsync(CommandArgs.Parse("{\"track\":1}"), context, default).GetAwaiter().GetResult();
        Assert.Equal("part_needs_track", result.Error!.Value.Code);
        result = command.ExecuteAsync(CommandArgs.Parse("{\"track\":1,\"part\":1,\"startSeconds\":20,\"endSeconds\":21}"), context, default).GetAwaiter().GetResult();
        Assert.Equal("empty_window", result.Error!.Value.Code);
    }

    sealed class ImageCommand : ICommand
    {
        public string Path => "test image";
        public string AgentToolName => "test_image";
        public CommandKind Kind => CommandKind.Read;
        public string Brief => "Test image";
        public string Documentation => Brief;
        public string ParametersJsonSchema => "{\"type\":\"object\"}";
        public Task<CommandResult> ExecuteAsync(CommandArgs args, CommandContext context, CancellationToken ct)
            => Task.FromResult(CommandResult.Ok(new JsonObject { ["text"] = "chart" }, [new CommandImage(TinyPng, "image/png")]));
        public string Render(JsonNode? data, CommandArgs args) => "chart";
    }

    sealed class RecordingModel(bool imageSupport = true) : IAgentModelSession
    {
        public AgentModality SupportedInput => imageSupport ? AgentModality.Text | AgentModality.Image : AgentModality.Text;
        public List<AgentMessage>? LastMessages;
        int calls;
        public void Dispose() { }
        public Task<AgentModelReply> SendAsync(AgentModelRequest request, CancellationToken ct)
        {
            LastMessages = request.Messages.ToList();
            return Task.FromResult(calls++ == 0
                ? new AgentModelReply { ToolCalls = [new AgentToolCall { Id = "a", Name = "test_image", ArgumentsJson = "{}" }, new AgentToolCall { Id = "b", Name = "test_image", ArgumentsJson = "{}" }] }
                : new AgentModelReply { Content = "Inspected" });
        }
    }

    [Fact]
    public async Task ImagesReachNextModelRequestAfterAllToolResultsAndSurviveHistory()
    {
        using var model = new RecordingModel();
        var runner = new AgentRunner(model, [new CommandTool(new ImageCommand(), () => new CommandContext())]);
        var turn = await runner.SendAsync("Inspect", null, default);
        var messages = model.LastMessages!;
        int evidenceIndex = messages.FindIndex(m => m.Parts?.Any(p => p.Kind == AgentContentKind.Image) == true);
        Assert.Equal(AgentRole.Tool, messages[evidenceIndex - 1].Role);
        Assert.Equal(AgentRole.Tool, messages[evidenceIndex - 2].Role);
        var images = messages[evidenceIndex].Parts!.Where(p => p.Kind == AgentContentKind.Image).ToArray();
        Assert.Equal(2, images.Length); Assert.Equal(TinyPng, images[0].Data);
        var evidence = Assert.Single(turn.Trajectory.Where(m => m.Role == AgentRole.User));
        var storeMethod = typeof(TuneLab.UI.AgentSideBarContentProvider).GetMethod("ToStored", BindingFlags.NonPublic | BindingFlags.Static)!;
        var stored = (ChatTurnMessage)storeMethod.Invoke(null, [evidence])!;
        Assert.True(stored.Interjected); Assert.Equal(2, stored.Attachments!.Count);
        var session = new ChatSession(); session.Messages.Add(stored);
        var rebuild = typeof(TuneLab.UI.AgentSideBarContentProvider).GetMethod("ReconstructHistory", BindingFlags.NonPublic | BindingFlags.Static)!;
        var history = (List<AgentMessage>)rebuild.Invoke(null, [session])!;
        Assert.Equal(2, history.Single().Parts!.Count(p => p.Kind == AgentContentKind.Image));
        Assert.Equal(TinyPng, history.Single().Parts!.First(p => p.Kind == AgentContentKind.Image).Data);
        using var adapter = new OpenAICompatibleSession("https://example.invalid/v1", "", "vision-test", 0, 0);
        var build = typeof(OpenAICompatibleSession).GetMethod("BuildRequestBody", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var body = (JsonObject)build.Invoke(adapter, [new AgentModelRequest { Messages = messages }])!;
        Assert.Contains("data:image/png;base64,", body.ToJsonString());
    }

    [Fact]
    public async Task TextOnlyModelReceivesHonestFallback()
    {
        using var model = new RecordingModel(false);
        var runner = new AgentRunner(model, [new CommandTool(new ImageCommand(), () => new CommandContext())]);
        await runner.SendAsync("Inspect", null, default);
        Assert.DoesNotContain(model.LastMessages!, m => m.Parts?.Any(p => p.Kind == AgentContentKind.Image) == true);
        Assert.Contains(model.LastMessages!, m => m.Content?.Contains("does not accept images") == true);
    }
}
