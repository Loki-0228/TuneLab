#pragma once

#include "../../protocol/daw_bridge_protocol.h"
#include <cstdint>

namespace tunelab::vst3 {

struct BridgeStatusSnapshot {
    bool connected = false;
    int32_t serverSampleRate = 0;
    int32_t dawSampleRate = 0;
    double projectTimeSec = 0.0;
    double projectEndSec = 0.0;
    bool dawPlaying = false;
    bool offline = false;
};

class IpcClient {
public:
    IpcClient();
    ~IpcClient();

    IpcClient(const IpcClient&) = delete;
    IpcClient& operator=(const IpcClient&) = delete;

    // Attempt to open shared memory and synchronization handles (rate-limited on failure).
    bool ensureConnected();
    void disconnect();

    // Check if TuneLab server is alive right now (non-blocking).
    bool isServerAlive() const;

    // Read-only status snapshot for GUI/telemetry (non-blocking).
    BridgeStatusSnapshot readStatusSnapshot() const;

    // Request a block of stereo float samples from TuneLab.
    // Returns true if valid audio was written into outLeft/outRight (numFrames samples).
    bool requestAudio(
        double timeSec,
        int32_t sampleRate,
        uint32_t numFrames,
        uint32_t reqFlags,
        double tempoBpm,
        float* outLeft,
        float* outRight);

private:
    void* shmHandle_ = nullptr;
    void* mutexHandle_ = nullptr;
    void* reqEventHandle_ = nullptr;
    void* ackEventHandle_ = nullptr;
    bridge::SharedBridgeBlock* block_ = nullptr;
    int64_t lastConnectAttemptMs_ = 0;
    int64_t backoffUntilMs_ = 0;
    uint32_t localSeq_ = 0;
};

} // namespace tunelab::vst3
