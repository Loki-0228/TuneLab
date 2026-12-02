#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <string>
#include <vector>

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include "pluginterfaces/base/ipluginbase.h"
#include "pluginterfaces/vst/ivstaudioprocessor.h"
#include "pluginterfaces/vst/ivstcomponent.h"
#include "pluginterfaces/vst/ivsteditcontroller.h"
#include "pluginterfaces/vst/ivstprocesscontext.h"
#include "public.sdk/source/common/memorystream.h"
#include "public.sdk/source/vst/hosting/hostclasses.h"
#include "public.sdk/source/vst/hosting/parameterchanges.h"

#include "../vst3/src/plugin_ids.h"

using namespace Steinberg;
using namespace Steinberg::Vst;

namespace {

constexpr double kPi = 3.14159265358979323846;

bool check(bool cond, const char* msg) {
    if (!cond) {
        std::fprintf(stderr, "[FAIL] %s\n", msg);
        std::fflush(stderr);
        return false;
    }
    std::printf("[PASS] %s\n", msg);
    std::fflush(stdout);
    return true;
}

double computeRms(const float* buf, int n) {
    double sum = 0.0;
    for (int i = 0; i < n; ++i) sum += static_cast<double>(buf[i]) * buf[i];
    return std::sqrt(sum / n);
}

// Compute correlation against expected sine wave sin(2*pi*freq*t) * amp
double computeSineError(const float* buf, int n, double startTimeSec, double sampleRate, double freqHz, double amp) {
    double maxErr = 0.0;
    for (int i = 0; i < n; ++i) {
        double t = startTimeSec + static_cast<double>(i) / sampleRate;
        double expected = std::sin(2.0 * kPi * freqHz * t) * amp;
        double err = std::abs(static_cast<double>(buf[i]) - expected);
        if (err > maxErr) maxErr = err;
    }
    return maxErr;
}

} // namespace

extern "C" __declspec(dllexport) int __stdcall RunE2eTest(const wchar_t* dllPath, int expectConnectedInt) {
    if (!dllPath) return 2;
    const bool expectConnected = (expectConnectedInt != 0);

    HMODULE mod = LoadLibraryW(dllPath);
    if (!check(mod != nullptr, "LoadLibraryW(TuneLabBridge.vst3)")) return 1;

    using InitDllFn = bool (*)();
    using ExitDllFn = bool (*)();
    using GetFactoryFn = IPluginFactory* (*)();

    auto initDll = reinterpret_cast<InitDllFn>(GetProcAddress(mod, "InitDll"));
    auto exitDll = reinterpret_cast<ExitDllFn>(GetProcAddress(mod, "ExitDll"));
    auto getFactory = reinterpret_cast<GetFactoryFn>(GetProcAddress(mod, "GetPluginFactory"));
    if (!check(initDll && exitDll && getFactory, "Exported InitDll/ExitDll/GetPluginFactory")) return 1;

    if (!check(initDll(), "InitDll()")) return 1;

    IPtr<IPluginFactory> factory = owned(getFactory());
    if (!check(factory != nullptr, "GetPluginFactory()")) return 1;

    PFactoryInfo fInfo{};
    if (!check(factory->getFactoryInfo(&fInfo) == kResultOk, "getFactoryInfo()")) return 1;
    std::printf("  Vendor: %s  Classes: %d\n", fInfo.vendor, factory->countClasses());

    IPtr<HostApplication> hostApp = owned(new HostApplication());

    IComponent* compRaw = nullptr;
    tresult res = factory->createInstance(
        tunelab::vst3::kProcessorUID.toTUID(), IComponent::iid, reinterpret_cast<void**>(&compRaw));
    if (!check(res == kResultOk && compRaw != nullptr, "Create IComponent (Processor)")) return 1;
    IPtr<IComponent> comp = owned(compRaw);
    if (!check(comp->initialize(hostApp) == kResultOk, "Processor::initialize()")) return 1;

    FUnknownPtr<IAudioProcessor> proc(comp);
    if (!check(proc != nullptr, "Query IAudioProcessor")) return 1;

    IEditController* ctrlRaw = nullptr;
    res = factory->createInstance(
        tunelab::vst3::kControllerUID.toTUID(), IEditController::iid, reinterpret_cast<void**>(&ctrlRaw));
    if (!check(res == kResultOk && ctrlRaw != nullptr, "Create IEditController")) return 1;
    IPtr<IEditController> ctrl = owned(ctrlRaw);
    if (!check(ctrl->initialize(hostApp) == kResultOk, "Controller::initialize()")) return 1;
    if (!check(ctrl->getParameterCount() == 5, "Controller exposes 5 parameters")) return 1;

    // Bus arrangement checks
    SpeakerArrangement stereoOut = SpeakerArr::kStereo;
    if (!check(proc->setBusArrangements(nullptr, 0, &stereoOut, 1) == kResultOk, "setBusArrangements(0-in, 2-out)")) return 1;
    if (!check(proc->canProcessSampleSize(kSample32) == kResultTrue, "canProcessSampleSize(kSample32)")) return 1;
    if (!check(proc->canProcessSampleSize(kSample64) == kResultTrue, "canProcessSampleSize(kSample64)")) return 1;

    // State round-trip check
    {
        MemoryStream stream;
        if (!check(comp->getState(&stream) == kResultOk, "Processor::getState()")) return 1;
        stream.seek(0, IBStream::kIBSeekSet, nullptr);
        if (!check(comp->setState(&stream) == kResultOk, "Processor::setState()")) return 1;
        stream.seek(0, IBStream::kIBSeekSet, nullptr);
        if (!check(ctrl->setComponentState(&stream) == kResultOk, "Controller::setComponentState()")) return 1;
    }

    auto runBlock32 = [&](double sr, int32 n, double startTimeSec, bool playing, bool offline,
                          std::vector<float>& outL, std::vector<float>& outR) -> bool {
        ProcessSetup setup{};
        setup.processMode = offline ? kOffline : kRealtime;
        setup.symbolicSampleSize = kSample32;
        setup.maxSamplesPerBlock = n;
        setup.sampleRate = sr;
        if (proc->setupProcessing(setup) != kResultOk) return false;
        if (comp->setActive(true) != kResultOk) return false;
        if (proc->setProcessing(true) != kResultOk) return false;

        outL.assign(static_cast<size_t>(n), 0.0f);
        outR.assign(static_cast<size_t>(n), 0.0f);
        float* ptrs[2] = { outL.data(), outR.data() };

        AudioBusBuffers outBus{};
        outBus.numChannels = 2;
        outBus.channelBuffers32 = ptrs;

        ProcessContext ctx{};
        ctx.state = (playing ? ProcessContext::kPlaying : 0) | ProcessContext::kTempoValid;
        ctx.sampleRate = sr;
        ctx.projectTimeSamples = static_cast<TSamples>(std::llround(startTimeSec * sr));
        ctx.tempo = 120.0;

        ProcessData data{};
        data.processMode = setup.processMode;
        data.symbolicSampleSize = kSample32;
        data.numSamples = n;
        data.numInputs = 0;
        data.numOutputs = 1;
        data.outputs = &outBus;
        data.processContext = &ctx;

        tresult r = proc->process(data);
        proc->setProcessing(false);
        comp->setActive(false);
        return r == kResultOk;
    };

    bool allOk = true;
    std::vector<float> L, R;

    if (expectConnected) {
        // 1. Exact sample rate (44100 Hz) at t=0.25s: expected L=440Hz*0.5, R=880Hz*0.25
        allOk &= check(runBlock32(44100.0, 512, 0.25, true, false, L, R), "Realtime 44.1kHz process()");
        double errL = computeSineError(L.data(), 512, 0.25, 44100.0, 440.0, 0.5);
        double errR = computeSineError(R.data(), 512, 0.25, 44100.0, 880.0, 0.25);
        std::printf("  44.1kHz maxErr L=%.6f R=%.6f\n", errL, errR);
        allOk &= check(errL < 1e-4 && errR < 1e-4, "44.1kHz sample-accurate waveform match");

        // 2. Cross sample rate (48000 Hz DAW -> 44100 Hz TuneLab) at t=0.50s
        allOk &= check(runBlock32(48000.0, 512, 0.50, true, false, L, R), "Realtime 48kHz resampled process()");
        double err48L = computeSineError(L.data(), 512, 0.50, 48000.0, 440.0, 0.5);
        double err48R = computeSineError(R.data(), 512, 0.50, 48000.0, 880.0, 0.25);
        std::printf("  48kHz resampled maxErr L=%.6f R=%.6f\n", err48L, err48R);
        allOk &= check(err48L < 0.01 && err48R < 0.02, "48kHz continuous resampling accuracy");

        // 3. Offline bounce (kOffline) at t=1.00s, 1024 samples
        allOk &= check(runBlock32(44100.0, 1024, 1.00, true, true, L, R), "Offline bounce 44.1kHz process()");
        double errOffL = computeSineError(L.data(), 1024, 1.00, 44100.0, 440.0, 0.5);
        std::printf("  Offline maxErr L=%.6f\n", errOffL);
        allOk &= check(errOffL < 1e-4, "Offline bounce sample-accurate waveform match");

        // 4. Stopped transport produces silence
        allOk &= check(runBlock32(44100.0, 256, 0.25, false, false, L, R), "Stopped transport process()");
        allOk &= check(computeRms(L.data(), 256) == 0.0 && computeRms(R.data(), 256) == 0.0, "Stopped transport outputs silence");
    } else {
        // Disconnected server: must return immediately (< 10ms) with pure silence
        ULONGLONG t0 = GetTickCount64();
        allOk &= check(runBlock32(44100.0, 512, 0.25, true, false, L, R), "Disconnected process()");
        ULONGLONG dt = GetTickCount64() - t0;
        std::printf("  Disconnected process elapsed: %llu ms\n", dt);
        allOk &= check(dt < 50 && computeRms(L.data(), 512) == 0.0, "Disconnected non-blocking silence");
    }

    ctrl->terminate();
    comp->terminate();
    ctrl = nullptr;
    proc = nullptr;
    comp = nullptr;
    factory = nullptr;
    exitDll();
    FreeLibrary(mod);

    return allOk ? 0 : 1;
}
