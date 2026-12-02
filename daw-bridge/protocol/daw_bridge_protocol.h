#pragma once

#include <cstddef>
#include <cstdint>

namespace tunelab::bridge {

inline constexpr const wchar_t* kShmName      = L"Local\\TuneLabDawBridge_Shm_v1";
inline constexpr const wchar_t* kMutexName    = L"Local\\TuneLabDawBridge_Mutex_v1";
inline constexpr const wchar_t* kReqEventName = L"Local\\TuneLabDawBridge_ReqEvent_v1";
inline constexpr const wchar_t* kAckEventName = L"Local\\TuneLabDawBridge_AckEvent_v1";

inline constexpr uint32_t kProtocolMagic   = 0x544C4244u; // 'TLBD'
inline constexpr uint32_t kProtocolVersion = 1u;
inline constexpr uint32_t kMaxFrames       = 8192u;
inline constexpr int64_t  kHeartbeatStaleMs = 2500;

enum RequestFlags : uint32_t {
    kReqPlaying   = 1u << 0,
    kReqOffline   = 1u << 1,
    kReqFreeRun   = 1u << 2,
    kReqMuteLocal = 1u << 3,
    kReqHasTime   = 1u << 4,
};

enum ResponseFlags : uint32_t {
    kRespOk        = 1u << 0,
    kRespTlPlaying = 1u << 1,
};

struct alignas(8) SharedBridgeBlock {
    // Server status (0..31)
    uint32_t magic;
    uint32_t version;
    uint32_t serverPid;
    uint32_t serverActive;
    int64_t  serverHeartbeatMs;
    int32_t  serverSampleRate;
    int32_t  reserved0;

    // Request (32..63)
    uint32_t reqSeq;
    uint32_t reqFlags;
    int32_t  reqSampleRate;
    uint32_t reqNumFrames;
    double   reqTimeSec;
    double   reqTempoBpm;

    // Response (64..95)
    uint32_t ackSeq;
    uint32_t respFlags;
    uint32_t respFrames;
    uint32_t reserved1;
    double   respProjectTimeSec;
    double   respProjectEndSec;

    // Interleaved? No, planar L/R for direct copy into VST3 channelBuffers32
    float left[kMaxFrames];
    float right[kMaxFrames];
};

static_assert(offsetof(SharedBridgeBlock, serverHeartbeatMs) == 16, "Alignment mismatch");
static_assert(offsetof(SharedBridgeBlock, reqSeq) == 32, "Alignment mismatch");
static_assert(offsetof(SharedBridgeBlock, reqTimeSec) == 48, "Alignment mismatch");
static_assert(offsetof(SharedBridgeBlock, ackSeq) == 64, "Alignment mismatch");
static_assert(offsetof(SharedBridgeBlock, respProjectTimeSec) == 80, "Alignment mismatch");
static_assert(offsetof(SharedBridgeBlock, left) == 96, "Alignment mismatch");
static_assert(sizeof(SharedBridgeBlock) == 96 + sizeof(float) * kMaxFrames * 2, "Size mismatch");

} // namespace tunelab::bridge
