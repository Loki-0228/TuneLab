#include "processor.h"
#include "plugin_ids.h"

#include "base/source/fstreamer.h"
#include "pluginterfaces/base/ibstream.h"
#include "pluginterfaces/vst/ivstparameterchanges.h"
#include "pluginterfaces/vst/ivstprocesscontext.h"

#include <algorithm>
#include <cmath>
#include <cstring>

using namespace Steinberg;
using namespace Steinberg::Vst;

namespace tunelab::vst3 {

static constexpr int32 kStateVersion = 1;

TuneLabBridgeProcessor::TuneLabBridgeProcessor()
    : gainNorm_(kGainDefaultNorm), offsetNorm_(kOffsetDefaultNorm)
{
    setControllerClass(kControllerUID);
}

tresult PLUGIN_API TuneLabBridgeProcessor::initialize(FUnknown* context) {
    tresult res = AudioEffect::initialize(context);
    if (res != kResultOk) {
        return res;
    }

    addAudioOutput(STR16("Stereo Out"), SpeakerArr::kStereo);
    return kResultOk;
}

tresult PLUGIN_API TuneLabBridgeProcessor::terminate() {
    ipc_.disconnect();
    return AudioEffect::terminate();
}

tresult PLUGIN_API TuneLabBridgeProcessor::setActive(TBool state) {
    if (!state) {
        if (lastDawPlaying_) {
            // Notify server that DAW stopped so TuneLab can unmute local audio.
            float dummyL = 0.0f, dummyR = 0.0f;
            ipc_.requestAudio(0.0, static_cast<int32_t>(std::lround(sampleRate_)), 1,
                0u, 0.0, &dummyL, &dummyR);
            lastDawPlaying_ = false;
        }
        ipc_.disconnect();
    } else {
        ipc_.ensureConnected();
    }
    return AudioEffect::setActive(state);
}

tresult PLUGIN_API TuneLabBridgeProcessor::setProcessing(TBool state) {
    if (!state && lastDawPlaying_) {
        float dummyL = 0.0f, dummyR = 0.0f;
        ipc_.requestAudio(0.0, static_cast<int32_t>(std::lround(sampleRate_)), 1,
            0u, 0.0, &dummyL, &dummyR);
        lastDawPlaying_ = false;
    }
    return kResultOk;
}

tresult PLUGIN_API TuneLabBridgeProcessor::setupProcessing(ProcessSetup& newSetup) {
    sampleRate_ = newSetup.sampleRate > 0.0 ? newSetup.sampleRate : 44100.0;
    processMode_ = newSetup.processMode;

    const size_t cap = std::max<size_t>(static_cast<size_t>(newSetup.maxSamplesPerBlock), 1024);
    tempLeft_.resize(cap);
    tempRight_.resize(cap);
    return AudioEffect::setupProcessing(newSetup);
}

tresult PLUGIN_API TuneLabBridgeProcessor::canProcessSampleSize(int32 symbolicSampleSize) {
    if (symbolicSampleSize == kSample32 || symbolicSampleSize == kSample64) {
        return kResultTrue;
    }
    return kResultFalse;
}

tresult PLUGIN_API TuneLabBridgeProcessor::setBusArrangements(
    SpeakerArrangement* inputs, int32 numIns,
    SpeakerArrangement* outputs, int32 numOuts)
{
    if (numIns == 0 && numOuts == 1 && outputs && outputs[0] == SpeakerArr::kStereo) {
        return AudioEffect::setBusArrangements(inputs, numIns, outputs, numOuts);
    }
    return kResultFalse;
}

void TuneLabBridgeProcessor::applyParameterChanges(IParameterChanges* changes) {
    if (!changes) return;

    const int32 numParamsChanged = changes->getParameterCount();
    for (int32 i = 0; i < numParamsChanged; ++i) {
        IParamValueQueue* queue = changes->getParameterData(i);
        if (!queue) continue;
        const int32 numPoints = queue->getPointCount();
        if (numPoints <= 0) continue;

        int32 sampleOffset = 0;
        ParamValue value = 0.0;
        if (queue->getPoint(numPoints - 1, sampleOffset, value) != kResultTrue) {
            continue;
        }

        switch (queue->getParameterId()) {
            case kParamGain:
                gainNorm_ = std::clamp(value, 0.0, 1.0);
                break;
            case kParamOffsetMs:
                offsetNorm_ = std::clamp(value, 0.0, 1.0);
                break;
            case kParamSyncMode:
                freeRun_ = (value >= 0.5);
                break;
            case kParamMuteLocal:
                muteLocal_ = (value >= 0.5);
                break;
            case kParamBypass:
                bypass_ = (value >= 0.5);
                break;
            default:
                break;
        }
    }
}

void TuneLabBridgeProcessor::clearOutputs(ProcessData& data) {
    if (data.numOutputs <= 0 || !data.outputs) return;
    AudioBusBuffers& out = data.outputs[0];
    const int32 numSamples = data.numSamples;
    if (numSamples <= 0) return;

    for (int32 ch = 0; ch < out.numChannels; ++ch) {
        if (data.symbolicSampleSize == kSample32 && out.channelBuffers32 && out.channelBuffers32[ch]) {
            std::memset(out.channelBuffers32[ch], 0, sizeof(float) * static_cast<size_t>(numSamples));
        } else if (data.symbolicSampleSize == kSample64 && out.channelBuffers64 && out.channelBuffers64[ch]) {
            std::memset(out.channelBuffers64[ch], 0, sizeof(double) * static_cast<size_t>(numSamples));
        }
    }
    out.silenceFlags = (out.numChannels >= 2) ? 0x3ULL : 0x1ULL;
}

tresult PLUGIN_API TuneLabBridgeProcessor::process(ProcessData& data) {
    applyParameterChanges(data.inputParameterChanges);

    if (data.numOutputs <= 0 || !data.outputs || data.numSamples <= 0) {
        return kResultOk;
    }

    AudioBusBuffers& out = data.outputs[0];
    if (out.numChannels < 1) {
        return kResultOk;
    }

    if (bypass_) {
        clearOutputs(data);
        return kResultOk;
    }

    const ProcessContext* ctx = data.processContext;
    const bool isOffline = (processMode_ == kOffline);
    const bool dawPlaying = isOffline || (ctx && (ctx->state & ProcessContext::kPlaying) != 0);
    const double sr = (ctx && ctx->sampleRate > 0.0) ? ctx->sampleRate : sampleRate_;
    const int32_t srInt = std::max<int32_t>(8000, static_cast<int32_t>(std::lround(sr)));

    double projectTimeSec = 0.0;
    bool hasTime = false;
    if (ctx && sr > 0.0) {
        projectTimeSec = static_cast<double>(ctx->projectTimeSamples) / sr;
        hasTime = true;
    }

    double tempoBpm = 0.0;
    if (ctx && (ctx->state & ProcessContext::kTempoValid) != 0) {
        tempoBpm = ctx->tempo;
    }

    const double offsetSec = normToOffsetMs(offsetNorm_) * 0.001;
    const double targetTimeSec = projectTimeSec + offsetSec;

    uint32_t flags = 0;
    if (dawPlaying) flags |= bridge::kReqPlaying;
    if (isOffline)  flags |= bridge::kReqOffline;
    if (freeRun_)   flags |= bridge::kReqFreeRun;
    if (muteLocal_) flags |= bridge::kReqMuteLocal;
    if (hasTime)    flags |= bridge::kReqHasTime;

    const bool shouldFetchAudio = freeRun_ || dawPlaying;

    if (!shouldFetchAudio) {
        // If DAW just transitioned from playing -> stopped, send a 1-frame stop ping so TuneLab unmutes local audio.
        if (lastDawPlaying_) {
            float dummyL = 0.0f, dummyR = 0.0f;
            ipc_.requestAudio(targetTimeSec, srInt, 1, flags, tempoBpm, &dummyL, &dummyR);
            lastDawPlaying_ = false;
        }
        clearOutputs(data);
        return kResultOk;
    }

    lastDawPlaying_ = dawPlaying;

    const int32 totalSamples = data.numSamples;
    if (tempLeft_.size() < static_cast<size_t>(totalSamples)) {
        tempLeft_.resize(static_cast<size_t>(totalSamples));
        tempRight_.resize(static_cast<size_t>(totalSamples));
    }

    bool anyValid = false;
    int32 processed = 0;
    while (processed < totalSamples) {
        const uint32_t chunk = static_cast<uint32_t>(
            std::min<int32>(totalSamples - processed, static_cast<int32>(bridge::kMaxFrames)));
        const double chunkTimeSec = targetTimeSec + static_cast<double>(processed) / sr;

        const bool ok = ipc_.requestAudio(
            chunkTimeSec,
            srInt,
            chunk,
            flags,
            tempoBpm,
            tempLeft_.data() + processed,
            tempRight_.data() + processed);

        if (!ok) {
            std::memset(tempLeft_.data() + processed, 0, sizeof(float) * chunk);
            std::memset(tempRight_.data() + processed, 0, sizeof(float) * chunk);
        } else {
            anyValid = true;
        }
        processed += static_cast<int32>(chunk);
    }

    if (!anyValid) {
        clearOutputs(data);
        return kResultOk;
    }

    const double gainDb = normToGainDb(gainNorm_);
    const float gainLin = (std::abs(gainDb) < 1e-4) ? 1.0f : static_cast<float>(std::pow(10.0, gainDb / 20.0));

    if (data.symbolicSampleSize == kSample32 && out.channelBuffers32) {
        float* outL = out.channelBuffers32[0];
        float* outR = (out.numChannels >= 2) ? out.channelBuffers32[1] : nullptr;
        if (outL) {
            for (int32 i = 0; i < totalSamples; ++i) {
                outL[i] = tempLeft_[static_cast<size_t>(i)] * gainLin;
            }
        }
        if (outR) {
            for (int32 i = 0; i < totalSamples; ++i) {
                outR[i] = tempRight_[static_cast<size_t>(i)] * gainLin;
            }
        }
    } else if (data.symbolicSampleSize == kSample64 && out.channelBuffers64) {
        double* outL = out.channelBuffers64[0];
        double* outR = (out.numChannels >= 2) ? out.channelBuffers64[1] : nullptr;
        if (outL) {
            for (int32 i = 0; i < totalSamples; ++i) {
                outL[i] = static_cast<double>(tempLeft_[static_cast<size_t>(i)]) * gainLin;
            }
        }
        if (outR) {
            for (int32 i = 0; i < totalSamples; ++i) {
                outR[i] = static_cast<double>(tempRight_[static_cast<size_t>(i)]) * gainLin;
            }
        }
    }

    out.silenceFlags = 0;
    return kResultOk;
}

tresult PLUGIN_API TuneLabBridgeProcessor::setState(IBStream* state) {
    if (!state) return kResultFalse;
    IBStreamer streamer(state, kLittleEndian);

    int32 version = 0;
    if (!streamer.readInt32(version) || version < 1) {
        return kResultFalse;
    }

    double gain = kGainDefaultNorm;
    double offset = kOffsetDefaultNorm;
    int32 freeRun = 0;
    int32 muteLocal = 1;
    int32 bypass = 0;

    if (!streamer.readDouble(gain)) return kResultFalse;
    if (!streamer.readDouble(offset)) return kResultFalse;
    if (!streamer.readInt32(freeRun)) return kResultFalse;
    if (!streamer.readInt32(muteLocal)) return kResultFalse;
    if (!streamer.readInt32(bypass)) return kResultFalse;

    gainNorm_ = std::clamp(gain, 0.0, 1.0);
    offsetNorm_ = std::clamp(offset, 0.0, 1.0);
    freeRun_ = (freeRun != 0);
    muteLocal_ = (muteLocal != 0);
    bypass_ = (bypass != 0);
    return kResultOk;
}

tresult PLUGIN_API TuneLabBridgeProcessor::getState(IBStream* state) {
    if (!state) return kResultFalse;
    IBStreamer streamer(state, kLittleEndian);

    streamer.writeInt32(kStateVersion);
    streamer.writeDouble(gainNorm_);
    streamer.writeDouble(offsetNorm_);
    streamer.writeInt32(freeRun_ ? 1 : 0);
    streamer.writeInt32(muteLocal_ ? 1 : 0);
    streamer.writeInt32(bypass_ ? 1 : 0);
    return kResultOk;
}

} // namespace tunelab::vst3
