#pragma once

#include "public.sdk/source/vst/vstaudioeffect.h"
#include "ipc_client.h"
#include <vector>

namespace tunelab::vst3 {

class TuneLabBridgeProcessor : public Steinberg::Vst::AudioEffect {
public:
    TuneLabBridgeProcessor();
    ~TuneLabBridgeProcessor() override = default;

    static Steinberg::FUnknown* createInstance(void*) {
        return static_cast<Steinberg::Vst::IAudioProcessor*>(new TuneLabBridgeProcessor());
    }

    Steinberg::tresult PLUGIN_API initialize(Steinberg::FUnknown* context) override;
    Steinberg::tresult PLUGIN_API terminate() override;
    Steinberg::tresult PLUGIN_API setActive(Steinberg::TBool state) override;
    Steinberg::tresult PLUGIN_API setProcessing(Steinberg::TBool state) override;
    Steinberg::tresult PLUGIN_API setupProcessing(Steinberg::Vst::ProcessSetup& newSetup) override;
    Steinberg::tresult PLUGIN_API canProcessSampleSize(Steinberg::int32 symbolicSampleSize) override;
    Steinberg::tresult PLUGIN_API setBusArrangements(
        Steinberg::Vst::SpeakerArrangement* inputs, Steinberg::int32 numIns,
        Steinberg::Vst::SpeakerArrangement* outputs, Steinberg::int32 numOuts) override;
    Steinberg::tresult PLUGIN_API process(Steinberg::Vst::ProcessData& data) override;
    Steinberg::tresult PLUGIN_API setState(Steinberg::IBStream* state) override;
    Steinberg::tresult PLUGIN_API getState(Steinberg::IBStream* state) override;
    Steinberg::uint32 PLUGIN_API getLatencySamples() override { return 0; }

private:
    void applyParameterChanges(Steinberg::Vst::IParameterChanges* changes);
    void clearOutputs(Steinberg::Vst::ProcessData& data);

    IpcClient ipc_;
    double sampleRate_ = 44100.0;
    Steinberg::int32 processMode_ = Steinberg::Vst::kRealtime;

    // Normalized parameter values
    double gainNorm_ = 0.6666666666666666;
    double offsetNorm_ = 0.5;
    bool freeRun_ = false;
    bool muteLocal_ = true;
    bool bypass_ = false;

    bool lastDawPlaying_ = false;
    std::vector<float> tempLeft_;
    std::vector<float> tempRight_;
};

} // namespace tunelab::vst3
