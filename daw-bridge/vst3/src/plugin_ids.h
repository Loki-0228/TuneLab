#pragma once

#include "pluginterfaces/base/funknown.h"
#include "pluginterfaces/vst/vsttypes.h"

namespace tunelab::vst3 {

// Unique FUIDs for TuneLab Bridge Processor and Controller
static const Steinberg::FUID kProcessorUID(0x6D4A92C1, 0x3F8B4E12, 0x9A71C045, 0xE2D81B30);
static const Steinberg::FUID kControllerUID(0x6D4A92C1, 0x3F8B4E12, 0x9A71C045, 0xE2D81B31);

inline constexpr const char* kVendorName    = "TuneLab";
inline constexpr const char* kVendorUrl     = "https://github.com/LiuYunPlayer/TuneLab";
inline constexpr const char* kVendorEmail   = "mailto:support@tunelab.local";
inline constexpr const char* kPluginName    = "TuneLab Bridge";
inline constexpr const char* kPluginVersion = "1.0.0";

enum ParamIds : Steinberg::Vst::ParamID {
    kParamGain = 100,        // -24 dB .. +12 dB, default 0 dB (norm = 24/36 = 0.6666667)
    kParamOffsetMs = 101,    // -1000 ms .. +1000 ms, default 0 ms (norm = 0.5)
    kParamSyncMode = 102,    // 0 = Follow DAW, 1 = Free Run
    kParamMuteLocal = 103,   // 0 = Off, 1 = On (default 1)
    kParamBypass = 104,      // Standard VST3 bypass
};

inline constexpr double kGainMinDb = -24.0;
inline constexpr double kGainMaxDb = 12.0;
inline constexpr double kGainDefaultNorm = (0.0 - kGainMinDb) / (kGainMaxDb - kGainMinDb);

inline constexpr double kOffsetMinMs = -1000.0;
inline constexpr double kOffsetMaxMs = 1000.0;
inline constexpr double kOffsetDefaultNorm = 0.5;

inline double normToGainDb(double norm) {
    if (norm < 0.0) norm = 0.0;
    if (norm > 1.0) norm = 1.0;
    return kGainMinDb + norm * (kGainMaxDb - kGainMinDb);
}

inline double normToOffsetMs(double norm) {
    if (norm < 0.0) norm = 0.0;
    if (norm > 1.0) norm = 1.0;
    return kOffsetMinMs + norm * (kOffsetMaxMs - kOffsetMinMs);
}

} // namespace tunelab::vst3
