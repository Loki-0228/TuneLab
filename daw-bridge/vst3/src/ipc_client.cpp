#include "ipc_client.h"

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <cstring>

namespace tunelab::vst3 {

static int64_t nowMs() {
    return static_cast<int64_t>(GetTickCount64());
}

IpcClient::IpcClient() = default;

IpcClient::~IpcClient() {
    disconnect();
}

void IpcClient::disconnect() {
    if (block_) {
        UnmapViewOfFile(block_);
        block_ = nullptr;
    }
    if (shmHandle_) {
        CloseHandle(static_cast<HANDLE>(shmHandle_));
        shmHandle_ = nullptr;
    }
    if (mutexHandle_) {
        CloseHandle(static_cast<HANDLE>(mutexHandle_));
        mutexHandle_ = nullptr;
    }
    if (reqEventHandle_) {
        CloseHandle(static_cast<HANDLE>(reqEventHandle_));
        reqEventHandle_ = nullptr;
    }
    if (ackEventHandle_) {
        CloseHandle(static_cast<HANDLE>(ackEventHandle_));
        ackEventHandle_ = nullptr;
    }
    lastConnectAttemptMs_ = 0;
}

bool IpcClient::ensureConnected() {
    if (block_ && mutexHandle_ && reqEventHandle_ && ackEventHandle_) {
        return true;
    }

    const int64_t now = nowMs();
    if (lastConnectAttemptMs_ != 0 && (now - lastConnectAttemptMs_) < 250) {
        return false;
    }

    disconnect();
    lastConnectAttemptMs_ = now;

    HANDLE shm = OpenFileMappingW(FILE_MAP_ALL_ACCESS, FALSE, bridge::kShmName);
    if (!shm) {
        return false;
    }

    auto* view = static_cast<bridge::SharedBridgeBlock*>(
        MapViewOfFile(shm, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(bridge::SharedBridgeBlock)));
    if (!view) {
        CloseHandle(shm);
        return false;
    }

    HANDLE mtx = OpenMutexW(SYNCHRONIZE, FALSE, bridge::kMutexName);
    HANDLE reqEv = OpenEventW(EVENT_MODIFY_STATE | SYNCHRONIZE, FALSE, bridge::kReqEventName);
    HANDLE ackEv = OpenEventW(EVENT_MODIFY_STATE | SYNCHRONIZE, FALSE, bridge::kAckEventName);
    if (!mtx || !reqEv || !ackEv) {
        if (mtx) CloseHandle(mtx);
        if (reqEv) CloseHandle(reqEv);
        if (ackEv) CloseHandle(ackEv);
        UnmapViewOfFile(view);
        CloseHandle(shm);
        return false;
    }

    shmHandle_ = shm;
    block_ = view;
    mutexHandle_ = mtx;
    reqEventHandle_ = reqEv;
    ackEventHandle_ = ackEv;
    lastConnectAttemptMs_ = 0;
    return true;
}

bool IpcClient::isServerAlive() const {
    if (!block_) return false;
    MemoryBarrier();
    if (block_->magic != bridge::kProtocolMagic ||
        block_->version != bridge::kProtocolVersion ||
        block_->serverActive == 0) {
        return false;
    }
    const int64_t age = nowMs() - block_->serverHeartbeatMs;
    return age >= -1000 && age <= bridge::kHeartbeatStaleMs;
}

BridgeStatusSnapshot IpcClient::readStatusSnapshot() const {
    BridgeStatusSnapshot snap;
    if (!isServerAlive()) {
        return snap;
    }
    snap.connected = true;
    snap.serverSampleRate = block_->serverSampleRate;
    snap.dawSampleRate = block_->reqSampleRate;
    snap.projectTimeSec = block_->respProjectTimeSec;
    snap.projectEndSec = block_->respProjectEndSec;
    snap.dawPlaying = (block_->reqFlags & bridge::kReqPlaying) != 0;
    snap.offline = (block_->reqFlags & bridge::kReqOffline) != 0;
    return snap;
}

bool IpcClient::requestAudio(
    double timeSec,
    int32_t sampleRate,
    uint32_t numFrames,
    uint32_t reqFlags,
    double tempoBpm,
    float* outLeft,
    float* outRight)
{
    if (numFrames == 0 || numFrames > bridge::kMaxFrames || !outLeft || !outRight) {
        return false;
    }

    const int64_t now = nowMs();
    const bool isOffline = (reqFlags & bridge::kReqOffline) != 0;
    if (!isOffline && now < backoffUntilMs_) {
        return false;
    }

    if (!ensureConnected()) {
        return false;
    }

    if (!isServerAlive()) {
        // Server restarted or exited; release handles so we re-open cleanly when it comes back.
        disconnect();
        return false;
    }

    const DWORD lockTimeoutMs = isOffline ? 2000 : 15;
    const DWORD waitMtx = WaitForSingleObject(static_cast<HANDLE>(mutexHandle_), lockTimeoutMs);
    if (waitMtx != WAIT_OBJECT_0 && waitMtx != WAIT_ABANDONED) {
        if (!isOffline) backoffUntilMs_ = nowMs() + 100;
        return false;
    }

    bool ok = false;
    if (isServerAlive()) {
        // Clear any stale ack before sending our request
        ResetEvent(static_cast<HANDLE>(ackEventHandle_));

        uint32_t nextSeq = block_->reqSeq + 1;
        if (nextSeq == 0) nextSeq = 1;
        localSeq_ = nextSeq;

        block_->reqFlags = reqFlags;
        block_->reqSampleRate = sampleRate;
        block_->reqNumFrames = numFrames;
        block_->reqTimeSec = timeSec;
        block_->reqTempoBpm = tempoBpm;
        MemoryBarrier();
        block_->reqSeq = nextSeq;
        MemoryBarrier();

        SetEvent(static_cast<HANDLE>(reqEventHandle_));

        const DWORD ackTimeoutMs = isOffline ? 2000 : 25;
        const DWORD waitAck = WaitForSingleObject(static_cast<HANDLE>(ackEventHandle_), ackTimeoutMs);
        if (waitAck == WAIT_OBJECT_0) {
            MemoryBarrier();
            if (block_->ackSeq == nextSeq &&
                (block_->respFlags & bridge::kRespOk) != 0 &&
                block_->respFrames == numFrames) {
                std::memcpy(outLeft, block_->left, sizeof(float) * numFrames);
                std::memcpy(outRight, block_->right, sizeof(float) * numFrames);
                ok = true;
            }
        } else if (!isOffline) {
            // Brief backoff so a stalled server cannot starve the DAW audio thread.
            backoffUntilMs_ = nowMs() + 150;
        }
    }

    ReleaseMutex(static_cast<HANDLE>(mutexHandle_));
    return ok;
}

} // namespace tunelab::vst3
