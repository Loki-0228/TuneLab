using System;

namespace TuneLab.Audio;

// 冻结的双声道声音，可跨音源、引擎和采样率切换。只供宿主脚本使用，不进入冻结 SDK。
internal sealed record ComparisonAudio(float[] Samples, int SampleRate, IAudioTrack? Owner = null)
{
    public double Duration => (double)Samples.Length / 2 / SampleRate;
    public float Sample(double time, int channel)
    {
        double sample = time * SampleRate;
        if (sample < 0 || sample >= Samples.Length / 2) return 0;
        int i = (int)sample, next = Math.Min(i + 1, Samples.Length / 2 - 1);
        float value = Samples[i * 2 + channel];
        return value + (Samples[next * 2 + channel] - value) * (float)(sample - i);
    }
}

// 所有控制与音频回调共享采样时钟。循环在回调中按采样边界拆块，不依赖 UI 定时器。
internal sealed class ComparisonPlayback
{
    readonly object gate = new();
    ComparisonAudio? current, previous;
    int position, anchor, fade, loopStart, loopEnd;
    int rate = 44100;
    double origin;
    bool playing, loop = true, rewind = true, stopped;
    public bool IsComparing { get { lock (gate) return current != null; } }
    public bool IsPlaying { get { lock (gate) return playing; } }
    public double Time { get { lock (gate) return (double)position / rate; } }
    public int SampleRate
    {
        get { lock (gate) return rate; }
        set
        {
            lock (gate)
            {
                double scale = (double)value / rate;
                position = (int)Math.Round(position * scale); anchor = (int)Math.Round(anchor * scale);
                loopStart = (int)Math.Round(loopStart * scale); loopEnd = (int)Math.Round(loopEnd * scale); rate = value;
            }
        }
    }
    public void Configure(ComparisonAudio audio, double startTime, double from, double to, bool repeat, bool returnOnPause)
    {
        if (!double.IsFinite(startTime) || !double.IsFinite(from) || !double.IsFinite(to) || from < startTime || to <= from || to * rate >= int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(to));
        lock (gate)
        {
            if (!ReferenceEquals(current, audio)) { previous = playing ? current : null; fade = previous == null ? 0 : Math.Max(1, rate / 200); }
            current = audio; origin = startTime; loopStart = (int)Math.Round(from * rate);
            loopEnd = Math.Max(loopStart + 1, (int)Math.Round(to * rate)); loop = repeat; rewind = returnOnPause;
            if (position < loopStart || position >= loopEnd) position = loopStart;
            anchor = Math.Clamp(anchor, loopStart, loopEnd - 1);
        }
    }
    public void Exit()
    {
        lock (gate) { current = previous = null; fade = 0; }
    }
    internal void ReplaceAudio(ComparisonAudio oldAudio, ComparisonAudio newAudio)
    {
        lock (gate)
        {
            if (!ReferenceEquals(current, oldAudio)) return;
            previous = playing ? current : null; fade = previous == null ? 0 : Math.Max(1, rate / 200);
            current = newAudio;
        }
    }
    public void Play() { lock (gate) { if (current != null && (position < loopStart || position >= loopEnd)) position = loopStart; anchor = position; playing = true; stopped = false; } }
    public void Pause() { lock (gate) { playing = false; if (current != null && rewind) position = anchor; previous = null; fade = 0; } }
    public void Seek(double time)
    {
        if (!double.IsFinite(time) || Math.Abs(time * rate) >= int.MaxValue) throw new ArgumentOutOfRangeException(nameof(time));
        lock (gate) { position = (int)Math.Round(time * rate); if (current != null) position = Math.Clamp(position, loopStart, loopEnd - 1); anchor = position; }
    }
    public bool ConsumeStopped() { lock (gate) { bool value = stopped; stopped = false; return value; } }
    public void Read(AudioGraph graph, float[] buffer, int offset, int frames)
    {
        lock (gate)
        {
            if (current?.Owner is { } owner && !graph.ContainsTrack(owner))
            { playing = false; current = previous = null; fade = 0; stopped = true; }
            if (!playing) return;
            if (current == null)
            {
                try { graph.MixData(position, position + frames, true, buffer, offset); }
                finally { position += frames; }
                return;
            }
            int fadeLength = Math.Max(1, rate / 200);
            for (int i = 0; i < frames; i++)
            {
                if (position >= loopEnd)
                {
                    if (loop) position = loopStart;
                    else { playing = false; stopped = true; if (rewind) position = anchor; break; }
                }
                double t = (double)position / rate - origin;
                float blend = fade > 0 ? 1 - (float)fade / fadeLength : 1;
                for (int channel = 0; channel < 2; channel++)
                {
                    float value = current.Sample(t, channel);
                    if (fade > 0 && previous != null) value = previous.Sample(t, channel) * (1 - blend) + value * blend;
                    buffer[offset + 2 * i + channel] += float.IsFinite(value) ? value : 0;
                }
                if (fade > 0 && --fade == 0) previous = null;
                position++;
            }
        }
    }
}
