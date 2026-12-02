using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using SkiaSharp;

namespace TuneLab.Audio;

internal sealed record InspectionNote(double StartTime, double EndTime, string Lyric, int Pitch);
internal sealed record AudioInspectionSnapshot(float[] Samples, int SampleRate, double StartTime,
    string Title, IReadOnlyList<InspectionNote> Notes, string Warning = "")
{
    public double EndTime => StartTime + (double)Samples.Length / SampleRate;
    public string Hash => Convert.ToHexString(SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(Samples.AsSpan())));
}

internal sealed record AudioInspectionImage(byte[] Png, double Peak, double Rms, int NonFiniteSamples);

// 纯离线分析：输入为已复制的工程率 PCM，不调用音源，不改变工程，不依赖 Python。
internal static class AudioInspection
{
    internal const int FftSize = 2048;
    internal const int Hop = 256;
    internal const int MelBands = 80;
    internal const double FloorDb = -90;
    internal const double CeilingDb = 0;
    static readonly SKColor[] HeatColors = [new(12, 12, 20), new(50, 45, 100), new(99, 92, 200), new(224, 119, 115), new(255, 228, 160)];

    public static AudioInspectionImage Render(AudioInspectionSnapshot snapshot, CancellationToken token = default)
    {
        if (snapshot.SampleRate < 8000 || snapshot.Samples.Length < 32)
            throw new ArgumentException("Audio inspection requires at least 32 samples and a sample rate of 8000 Hz or higher.");
        double peak = 0, sum = 0;
        int nonFinite = 0;
        var samples = (float[])snapshot.Samples.Clone();
        for (int i = 0; i < samples.Length; i++)
        {
            if (!float.IsFinite(samples[i])) { nonFinite++; samples[i] = 0; }
            peak = Math.Max(peak, Math.Abs(samples[i])); sum += (double)samples[i] * samples[i];
        }
        var powers = PowerSpectrum(samples, FftSize, Hop, token);
        double maxHz = Math.Min(16000, snapshot.SampleRate / 2d);
        var mel = MelSpectrum(powers, snapshot.SampleRate, maxHz);
        using var bitmap = new SKBitmap(1600, 1160);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColor.Parse("#1B1B24"));
        using var face = SKTypeface.FromFamilyName("Microsoft YaHei") ?? SKTypeface.Default;
        using var text = new SKPaint { Typeface = face, TextSize = 20, Color = SKColor.Parse("#E8E8EF"), IsAntialias = true };
        void Label(string value, float x, float y, float size = 20)
        {
            text.TextSize = size; canvas.DrawText(value, x, y, text);
        }
        Label("TuneLab | 选区音频诊断", 95, 38, 26);
        Label(Trim(snapshot.Title, 90), 95, 70, 19);
        Label($"工程时间 {snapshot.StartTime:0.000}–{snapshot.EndTime:0.000} s | 采样率 {snapshot.SampleRate} Hz | 源音频 SHA256 {snapshot.Hash[..12]}", 95, 98, 17);
        var noteRect = new SKRect(95, 122, 1470, 178);
        var waveRect = new SKRect(95, 228, 1470, 378);
        var melRect = new SKRect(95, 460, 1470, 700);
        var fftRect = new SKRect(95, 782, 1470, 1022);
        using var line = new SKPaint { Color = SKColor.Parse("#626FFC"), StrokeWidth = 1, IsAntialias = false };
        using var panel = new SKPaint { Color = SKColor.Parse("#12121A") };
        foreach (var rect in new[] { noteRect, waveRect, melRect, fftRect }) canvas.DrawRect(rect, panel);
        float X(double seconds) => noteRect.Left + (float)((seconds - snapshot.StartTime) / (snapshot.EndTime - snapshot.StartTime)) * noteRect.Width;
        foreach (var note in snapshot.Notes)
        {
            token.ThrowIfCancellationRequested();
            float a = Math.Clamp(X(note.StartTime), noteRect.Left, noteRect.Right);
            float b = Math.Clamp(X(note.EndTime), noteRect.Left, noteRect.Right);
            if (b <= a) continue;
            canvas.DrawRect(a, noteRect.Top, Math.Max(1, b - a - 1), noteRect.Height, line);
            canvas.Save(); canvas.ClipRect(new SKRect(a + 3, noteRect.Top, b - 2, noteRect.Bottom));
            Label(Trim(note.Lyric, 12), a + 4, noteRect.Top + 23, 17);
            Label("MIDI " + note.Pitch, a + 4, noteRect.Bottom - 7, 14);
            canvas.Restore();
        }
        Label("谱面音符 / 歌词（不是实测 F0）", 95, 117, 13);
        Label("波形 | 线性幅度", 95, 216, 19);
        double amplitude = Math.Max(1, peak);
        line.Color = SKColor.Parse("#B5B5BF");
        for (int x = 0; x < (int)waveRect.Width; x++)
        {
            int a = x * samples.Length / (int)waveRect.Width;
            int b = Math.Max(a + 1, (x + 1) * samples.Length / (int)waveRect.Width);
            double lo = 0, hi = 0;
            for (int i = a; i < Math.Min(b, samples.Length); i++) { lo = Math.Min(lo, samples[i]); hi = Math.Max(hi, samples[i]); }
            float mid = (waveRect.Top + waveRect.Bottom) / 2;
            canvas.DrawLine(waveRect.Left + x, mid - (float)(hi / amplitude) * waveRect.Height / 2,
                waveRect.Left + x, mid - (float)(lo / amplitude) * waveRect.Height / 2, line);
        }
        Label(amplitude.ToString("0.##", CultureInfo.InvariantCulture), 43, waveRect.Top + 12, 15);
        Label("0", 67, (waveRect.Top + waveRect.Bottom) / 2 + 5, 15);
        Label((-amplitude).ToString("0.##", CultureInfo.InvariantCulture), 36, waveRect.Bottom, 15);
        Label($"梅尔功率谱 | HTK，{MelBands} 频带，固定功率参考，{FloorDb:0}…{CeilingDb:0} dB", 95, 445, 19);
        DrawSpectrum(canvas, melRect, mel, true, snapshot.SampleRate, maxHz, token);
        Label("STFT 功率谱 | 对数频率（Hz），相同功率参考", 95, 767, 19);
        DrawSpectrum(canvas, fftRect, powers, false, snapshot.SampleRate, maxHz, token);
        foreach (var hz in new[] { 100, 500, 1000, 2000, 4000, 8000, 16000 }.Where(hz => hz <= maxHz))
        {
            float my = melRect.Bottom - (float)(HzToMel(hz) / HzToMel(maxHz)) * melRect.Height;
            float fy = fftRect.Bottom - (float)(Math.Log(hz / 40d) / Math.Log(maxHz / 40d)) * fftRect.Height;
            Label(hz.ToString(CultureInfo.InvariantCulture), 31, my + 5, 14);
            Label(hz.ToString(CultureInfo.InvariantCulture), 31, fy + 5, 14);
        }
        foreach (var rect in new[] { waveRect, melRect, fftRect })
        {
            for (int i = 0; i <= 5; i++)
            {
                double seconds = snapshot.StartTime + (snapshot.EndTime - snapshot.StartTime) * i / 5;
                float x = rect.Left + rect.Width * i / 5;
                Label(seconds.ToString("0.000", CultureInfo.InvariantCulture), x - 26, rect.Bottom + 23, 15);
            }
        }
        DrawLegend(canvas, new SKRect(1490, 460, 1512, 1022));
        Label("0", 1518, 473, 14); Label("-45", 1518, 748, 14); Label("-90 dB", 1518, 1022, 14);
        Label($"Hann 窗 {FftSize} 采样点（{1000d * FftSize / snapshot.SampleRate:0.0} ms）| 帧移 {Hop} 采样点 | 不按峰值归一化 | 边缘帧补零", 95, 1070, 16);
        Label($"峰值 {peak:0.0000} | RMS {Math.Sqrt(sum / samples.Length):0.0000} | 无效采样 {nonFinite} 个 | 音频快照，听感待复核", 95, 1097, 16);
        Label(Trim(snapshot.Warning.Length > 0 ? snapshot.Warning : "先区分清辅音、气声与歌声谐波，再判断是否需要衰减。音源修改并重渲染后，应重新生成诊断图。", 88), 95, 1126, 15);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return new AudioInspectionImage(encoded.ToArray(), peak, Math.Sqrt(sum / samples.Length), nonFinite);
    }

    // 功率参考：Hann coherent-gain 校正后的单边幅度平方；不按每段峰值归一化。
    internal static double[][] PowerSpectrum(float[] samples, int size, int hop, CancellationToken token)
    {
        int frames = (samples.Length + hop - 1) / hop;
        var result = new double[frames][];
        var window = Enumerable.Range(0, size).Select(i => 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (size - 1))).ToArray();
        double scale = 4 / Math.Pow(window.Sum(), 2);
        var re = new double[size]; var im = new double[size];
        for (int frame = 0; frame < frames; frame++)
        {
            token.ThrowIfCancellationRequested();
            Array.Clear(im);
            for (int i = 0; i < size; i++)
            {
                int index = frame * hop + i - size / 2;
                re[i] = index >= 0 && index < samples.Length ? samples[index] * window[i] : 0;
            }
            Fft(re, im);
            var power = new double[size / 2 + 1];
            for (int i = 0; i < power.Length; i++) power[i] = (re[i] * re[i] + im[i] * im[i]) * (i == 0 || i == size / 2 ? scale / 4 : scale);
            result[frame] = power;
        }
        return result;
    }

    internal static double HzToMel(double hz) => 2595 * Math.Log10(1 + hz / 700);
    internal static double MelToHz(double mel) => 700 * (Math.Pow(10, mel / 2595) - 1);

    internal static double[][] MelSpectrum(double[][] power, int rate, double maxHz)
    {
        var filters = new List<(int Bin, double Weight)>[MelBands];
        for (int band = 0; band < MelBands; band++)
        {
            double left = MelToHz(HzToMel(maxHz) * band / (MelBands + 1));
            double mid = MelToHz(HzToMel(maxHz) * (band + 1) / (MelBands + 1));
            double right = MelToHz(HzToMel(maxHz) * (band + 2) / (MelBands + 1));
            var filter = new List<(int, double)>();
            for (int k = Math.Max(0, (int)Math.Ceiling(left * FftSize / rate)); k <= Math.Min(FftSize / 2, (int)(right * FftSize / rate)); k++)
            {
                double hz = (double)k * rate / FftSize;
                double weight = hz < mid ? (hz - left) / (mid - left) : (right - hz) / (right - mid);
                if (weight > 0) filter.Add((k, weight));
            }
            double sum = filter.Sum(p => p.Item2);
            filters[band] = filter.Select(p => (p.Item1, p.Item2 / sum)).ToList();
        }
        return power.Select(frame => filters.Select(filter => filter.Sum(p => frame[p.Bin] * p.Weight)).ToArray()).ToArray();
    }

    static void DrawSpectrum(SKCanvas canvas, SKRect rect, double[][] power, bool mel, int rate, double maxHz, CancellationToken token)
    {
        int width = (int)rect.Width, height = (int)rect.Height;
        using var bitmap = new SKBitmap(width, height);
        var pixels = new SKColor[width * height];
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            double position = 1 - (y + 0.5) / height;
            int bin = mel ? (int)(position * MelBands) : (int)Math.Round(40 * Math.Pow(maxHz / 40, position) * FftSize / rate);
            bin = Math.Clamp(bin, 0, power[0].Length - 1);
            for (int x = 0; x < width; x++)
            {
                int a = x * power.Length / width;
                int b = Math.Max(a + 1, (x + 1) * power.Length / width);
                double value = 0;
                for (int f = a; f < Math.Min(b, power.Length); f++) value = Math.Max(value, power[f][bin]);
                pixels[y * width + x] = Heat(10 * Math.Log10(Math.Max(value, 1e-16)));
            }
        }
        bitmap.Pixels = pixels;
        canvas.DrawBitmap(bitmap, rect);
    }

    static void DrawLegend(SKCanvas canvas, SKRect rect)
    {
        using var paint = new SKPaint();
        for (int y = 0; y < rect.Height; y++)
        {
            paint.Color = Heat(CeilingDb + (FloorDb - CeilingDb) * y / rect.Height);
            canvas.DrawRect(rect.Left, rect.Top + y, rect.Width, 1, paint);
        }
    }

    static SKColor Heat(double db)
    {
        var colors = HeatColors;
        double v = Math.Clamp((db - FloorDb) / (CeilingDb - FloorDb), 0, 1) * (colors.Length - 1);
        int a = Math.Min(colors.Length - 2, (int)v); double t = v - a;
        return new SKColor((byte)(colors[a].Red * (1 - t) + colors[a + 1].Red * t),
            (byte)(colors[a].Green * (1 - t) + colors[a + 1].Green * t), (byte)(colors[a].Blue * (1 - t) + colors[a + 1].Blue * t));
    }

    static string Trim(string value, int max) => value.Length > max ? value[..max] + "…" : value.Replace('\n', ' ').Replace('\r', ' ');

    static void Fft(double[] re, double[] im)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); }
        }
        for (int length = 2; length <= n; length <<= 1)
        {
            double angle = -2 * Math.PI / length;
            for (int start = 0; start < n; start += length)
            {
                double wr = 1, wi = 0, cr = Math.Cos(angle), ci = Math.Sin(angle);
                for (int k = 0; k < length / 2; k++)
                {
                    int a = start + k, b = a + length / 2;
                    double tr = re[b] * wr - im[b] * wi, ti = re[b] * wi + im[b] * wr;
                    re[b] = re[a] - tr; im[b] = im[a] - ti; re[a] += tr; im[a] += ti;
                    (wr, wi) = (wr * cr - wi * ci, wr * ci + wi * cr);
                }
            }
        }
    }
}
