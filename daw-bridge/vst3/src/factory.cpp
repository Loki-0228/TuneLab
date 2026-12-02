#include "controller.h"
#include "plugin_ids.h"
#include "processor.h"

#include "public.sdk/source/main/pluginfactory.h"
#include "pluginterfaces/vst/ivstaudioprocessor.h"
#include "pluginterfaces/vst/ivsteditcontroller.h"

using namespace Steinberg::Vst;
using namespace tunelab::vst3;

BEGIN_FACTORY_DEF(kVendorName, kVendorUrl, kVendorEmail)

    DEF_CLASS2(
        INLINE_UID_FROM_FUID(kProcessorUID),
        PClassInfo::kManyInstances,
        kVstAudioEffectClass,
        kPluginName,
        Vst::kDistributable,
        PlugType::kInstrument,
        kPluginVersion,
        kVstVersionString,
        TuneLabBridgeProcessor::createInstance)

    DEF_CLASS2(
        INLINE_UID_FROM_FUID(kControllerUID),
        PClassInfo::kManyInstances,
        kVstComponentControllerClass,
        "TuneLab Bridge Controller",
        0,
        "",
        kPluginVersion,
        kVstVersionString,
        TuneLabBridgeController::createInstance)

END_FACTORY
