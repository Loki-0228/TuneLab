using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using TuneLab.Audio;

if (args.Length < 2)
{
    Console.Error.WriteLine("Usage: TuneLab.Tests <e2e_vst3_host.dll> <TuneLabBridge.vst3>");
    return 2;
}

string hostDllPath = args[0];
string vst3Path = args[1];

IntPtr hostMod = NativeLibrary.Load(hostDllPath);
IntPtr fnPtr = NativeLibrary.GetExport(hostMod, "RunE2eTest");
var runE2e = Marshal.GetDelegateForFunctionPointer<RunE2eDelegate>(fnPtr);

Console.WriteLine("=== Phase 1: Disconnected Mode ===");
if (runE2e(vst3Path, 0) != 0)
{
    Console.Error.WriteLine("Phase 1 (Disconnected) FAILED");
    return 1;
}

Console.WriteLine("=== Phase 2: Live + Cross-SR (48kHz) + Offline Bounce ===");
AudioEngine.SampleRate.Value = 44100;
AudioEngine.MasterGain = 0;
AudioEngine.AddTrack(new SineTrack());
DawBridgeServer.Start();
try
{
    if (runE2e(vst3Path, 1) != 0)
    {
        Console.Error.WriteLine("Phase 2 (Live) FAILED");
        return 1;
    }
}
finally
{
    DawBridgeServer.Stop();
}

Console.WriteLine("=== Phase 3: Post-Disconnect Cleanup ===");
if (runE2e(vst3Path, 0) != 0)
{
    Console.Error.WriteLine("Phase 3 (Post-Disconnect) FAILED");
    return 1;
}

Console.WriteLine();
Console.WriteLine("ALL E2E TESTS PASSED!");
return 0;

[UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
delegate int RunE2eDelegate(string dllPath, int expectConnected);

// 测试用立体声正弦波轨：左声道 440Hz (amp=0.5)，右声道 880Hz (amp=0.25)，时长 5 秒 @ 44100Hz
sealed class SineAudioData(float[] left, float[] right) : IAudioData
{
    public int Count => left.Length;
    public float GetLeft(int index) => left[index];
    public float GetRight(int index) => right[index];
}

sealed class SineAudioSource : IAudioSource
{
    readonly int mSampleRate = 44100;
    public double StartTime => 0.0;
    public int SampleRate => mSampleRate;
    public int SampleCount => mSampleRate * 5;

    public IAudioData GetAudioData(int offset, int count)
    {
        var l = new float[count];
        var r = new float[count];
        for (int i = 0; i < count; i++)
        {
            double t = (double)(offset + i) / mSampleRate;
            l[i] = (float)(Math.Sin(2.0 * Math.PI * 440.0 * t) * 0.5);
            r[i] = (float)(Math.Sin(2.0 * Math.PI * 880.0 * t) * 0.25);
        }
        return new SineAudioData(l, r);
    }

    public void OnSampleRateChanged() { }
}

sealed class SineTrack : IAudioTrack
{
    readonly IAudioSource[] mSources = [new SineAudioSource()];
    public bool IsMute => false;
    public bool IsSolo => false;
    public double Volume => 1.0;
    public double Pan => 0.0;
    public double EndTime => 5.0;
    public IEnumerable<IAudioSource> AudioSources => mSources;
}
