#pragma once

#include <atomic>
#include <cstdint>
#include <deque>
#include <functional>
#include <mutex>
#include <string>
#include <thread>

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

namespace voicemore::ime {

/// Returns the default per-session Named Pipe path:
/// `\\.\pipe\VoiceMore.TSF.<SessionId>`
[[nodiscard]] std::wstring defaultTsfPipeName();

struct PipeClientCallbacks {
    std::function<void()> onConnected;
    std::function<void()> onDisconnected;
    std::function<void(std::string)> onLineReceived;
};

/// Asynchronous, overlapped Named Pipe JSON-line client that runs all pipe
/// connection, read, and write operations on a dedicated background thread so
/// the target application's STA UI thread is never blocked.
class PipeClient {
public:
    explicit PipeClient(
        std::wstring pipeNameOverride = {},
        std::uint32_t reconnectDelayMs = 200);
    ~PipeClient();

    PipeClient(const PipeClient&) = delete;
    PipeClient& operator=(const PipeClient&) = delete;

    bool start(PipeClientCallbacks callbacks);
    void stop();

    /// Enqueues a single newline-terminated JSON line for asynchronous write.
    /// Non-blocking and safe to call from any thread (including the STA thread).
    bool sendLine(std::string line);

    [[nodiscard]] bool isConnected() const noexcept {
        return connected_.load(std::memory_order_acquire);
    }

    [[nodiscard]] const std::wstring& pipeName() const noexcept {
        return pipeName_;
    }

private:
    void workerLoop(HANDLE stopEvent, HANDLE writeWakeEvent);
    void runConnectedLoop(HANDLE hPipe, HANDLE stopEvent, HANDLE writeWakeEvent);
    bool writeSingleLineOverlapped(
        HANDLE hPipe,
        const std::string& line,
        HANDLE stopEvent,
        HANDLE writeCompleteEvent);

    std::wstring pipeName_;
    std::uint32_t reconnectDelayMs_;
    PipeClientCallbacks callbacks_;

    std::mutex lifecycleMutex_;
    HANDLE stopEvent_ = nullptr;
    HANDLE writeWakeEvent_ = nullptr;
    std::thread workerThread_;
    std::atomic<bool> started_{false};
    std::atomic<bool> connected_{false};

    std::mutex outboundMutex_;
    std::deque<std::string> outboundQueue_;
};

} // namespace voicemore::ime
