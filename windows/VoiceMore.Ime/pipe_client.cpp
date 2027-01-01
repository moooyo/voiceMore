#include "pipe_client.hpp"

#include <aclapi.h>

#include <array>
#include <cstddef>
#include <utility>
#include <vector>

namespace voicemore::ime {

namespace {

constexpr std::size_t kMaxOutboundQueueSize = 256;
constexpr std::size_t kMaxInboundLineBytes = 262144;
constexpr std::size_t kReadBufferBytes = 4096;

// Request client-only read/write + attributes (excludes FILE_APPEND_DATA / FILE_CREATE_PIPE_INSTANCE).
constexpr DWORD kPipeClientDesiredAccess =
    FILE_GENERIC_READ | FILE_WRITE_DATA | FILE_WRITE_ATTRIBUTES;

bool queryTokenIntegrityRid(HANDLE token, DWORD& outRid) {
    DWORD needed = 0;
    GetTokenInformation(token, TokenIntegrityLevel, nullptr, 0, &needed);
    if (needed == 0) {
        return false;
    }
    std::vector<std::byte> buf(needed);
    if (!GetTokenInformation(token, TokenIntegrityLevel, buf.data(), needed, &needed)) {
        return false;
    }
    const auto* til = reinterpret_cast<const TOKEN_MANDATORY_LABEL*>(buf.data());
    if (til->Label.Sid == nullptr || !IsValidSid(til->Label.Sid)) {
        return false;
    }
    const PUCHAR subAuthCount = GetSidSubAuthorityCount(til->Label.Sid);
    if (subAuthCount == nullptr || *subAuthCount == 0) {
        return false;
    }
    outRid = *GetSidSubAuthority(til->Label.Sid, static_cast<DWORD>(*subAuthCount - 1));
    return true;
}

bool queryTokenUserSid(HANDLE token, std::vector<std::byte>& outSidBuf, PSID& outSid) {
    DWORD needed = 0;
    GetTokenInformation(token, TokenUser, nullptr, 0, &needed);
    if (needed == 0) {
        return false;
    }
    outSidBuf.resize(needed);
    if (!GetTokenInformation(token, TokenUser, outSidBuf.data(), needed, &needed)) {
        return false;
    }
    const auto* tu = reinterpret_cast<const TOKEN_USER*>(outSidBuf.data());
    if (tu->User.Sid == nullptr || !IsValidSid(tu->User.Sid)) {
        return false;
    }
    outSid = tu->User.Sid;
    return true;
}

bool verifyPipeServerIdentity(HANDLE hPipe) {
    HANDLE rawClientToken = nullptr;
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &rawClientToken)) {
        return false;
    }
    struct HandleCloser {
        HANDLE h = nullptr;
        ~HandleCloser() {
            if (h != nullptr) {
                CloseHandle(h);
            }
        }
    };
    HandleCloser clientTokenGuard{rawClientToken};

    // AppContainer sandboxes cannot OpenProcess on desktop host processes;
    // they are already isolated by SECURITY_ANONYMOUS and the host pipe DACL.
    DWORD isAppContainer = 0;
    DWORD acLen = sizeof(isAppContainer);
    if (GetTokenInformation(rawClientToken, TokenIsAppContainer, &isAppContainer, acLen, &acLen) &&
        isAppContainer != 0) {
        return true;
    }

    DWORD clientIntegrity = SECURITY_MANDATORY_MEDIUM_RID;
    if (!queryTokenIntegrityRid(rawClientToken, clientIntegrity)) {
        return false;
    }
    std::vector<std::byte> clientUserBuf;
    PSID clientUserSid = nullptr;
    if (!queryTokenUserSid(rawClientToken, clientUserBuf, clientUserSid)) {
        return false;
    }

    ULONG serverPid = 0;
    if (!GetNamedPipeServerProcessId(hPipe, &serverPid) || serverPid == 0) {
        return false;
    }

    HANDLE rawServerProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, serverPid);
    HandleCloser serverProcGuard{rawServerProc};

    HANDLE rawServerToken = nullptr;
    if (rawServerProc != nullptr) {
        OpenProcessToken(rawServerProc, TOKEN_QUERY, &rawServerToken);
    }
    HandleCloser serverTokenGuard{rawServerToken};

    if (rawServerToken != nullptr) {
        DWORD serverIntegrity = 0;
        if (!queryTokenIntegrityRid(rawServerToken, serverIntegrity)) {
            return false;
        }
        // Prevent UIPI bypass: never accept a server at lower integrity than this client.
        if (serverIntegrity < clientIntegrity) {
            return false;
        }

        std::vector<std::byte> serverUserBuf;
        PSID serverUserSid = nullptr;
        if (!queryTokenUserSid(rawServerToken, serverUserBuf, serverUserSid)) {
            return false;
        }
        return EqualSid(serverUserSid, clientUserSid) != FALSE ||
               IsWellKnownSid(serverUserSid, WinLocalSystemSid) != FALSE;
    }

    // Could not inspect the server process token (e.g., medium-integrity client connecting to
    // an elevated VoiceMore.App server). Verify the pipe owner SID; fail closed for elevated clients.
    PSID ownerSid = nullptr;
    PSECURITY_DESCRIPTOR sd = nullptr;
    const DWORD secErr = GetSecurityInfo(
        hPipe,
        SE_KERNEL_OBJECT,
        OWNER_SECURITY_INFORMATION,
        &ownerSid,
        nullptr,
        nullptr,
        nullptr,
        &sd);
    if (secErr != ERROR_SUCCESS || ownerSid == nullptr || !IsValidSid(ownerSid)) {
        if (sd != nullptr) {
            LocalFree(sd);
        }
        return false;
    }

    const bool ownerIsSystem = IsWellKnownSid(ownerSid, WinLocalSystemSid) != FALSE;
    const bool ownerIsAdmin = IsWellKnownSid(ownerSid, WinBuiltinAdministratorsSid) != FALSE;
    const bool ownerIsSelf = EqualSid(ownerSid, clientUserSid) != FALSE;
    if (sd != nullptr) {
        LocalFree(sd);
    }

    if (clientIntegrity >= SECURITY_MANDATORY_HIGH_RID) {
        return ownerIsSystem;
    }
    return ownerIsSystem || ownerIsAdmin || ownerIsSelf;
}

} // namespace

std::wstring defaultTsfPipeName() {
    DWORD sessionId = 0;
    ProcessIdToSessionId(GetCurrentProcessId(), &sessionId);
    return L"\\\\.\\pipe\\VoiceMore.TSF." + std::to_wstring(sessionId);
}

PipeClient::PipeClient(
    std::wstring pipeNameOverride,
    std::uint32_t reconnectDelayMs)
    : pipeName_(pipeNameOverride.empty() ? defaultTsfPipeName() : std::move(pipeNameOverride)),
      reconnectDelayMs_(reconnectDelayMs == 0 ? 50 : reconnectDelayMs) {}

PipeClient::~PipeClient() {
    stop();
}

bool PipeClient::start(PipeClientCallbacks callbacks) {
    std::lock_guard<std::mutex> lifecycleLock(lifecycleMutex_);
    if (started_.load(std::memory_order_acquire)) {
        return true;
    }

    HANDLE stopEv = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    HANDLE wakeEv = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    if (stopEv == nullptr || wakeEv == nullptr) {
        if (stopEv != nullptr) {
            CloseHandle(stopEv);
        }
        if (wakeEv != nullptr) {
            CloseHandle(wakeEv);
        }
        return false;
    }

    callbacks_ = std::move(callbacks);
    stopEvent_ = stopEv;
    {
        std::lock_guard<std::mutex> outLock(outboundMutex_);
        writeWakeEvent_ = wakeEv;
    }

    started_.store(true, std::memory_order_release);
    try {
        workerThread_ = std::thread([this, stopEv, wakeEv]() { workerLoop(stopEv, wakeEv); });
    } catch (...) {
        started_.store(false, std::memory_order_release);
        {
            std::lock_guard<std::mutex> outLock(outboundMutex_);
            writeWakeEvent_ = nullptr;
        }
        CloseHandle(wakeEv);
        CloseHandle(stopEv);
        stopEvent_ = nullptr;
        return false;
    }
    return true;
}

void PipeClient::stop() {
    std::thread threadToJoin;
    HANDLE stopToClose = nullptr;
    HANDLE wakeToClose = nullptr;

    {
        std::lock_guard<std::mutex> lifecycleLock(lifecycleMutex_);
        if (!started_.exchange(false, std::memory_order_acq_rel)) {
            return;
        }

        if (stopEvent_ != nullptr) {
            SetEvent(stopEvent_);
        }
        threadToJoin = std::move(workerThread_);
        stopToClose = stopEvent_;
        stopEvent_ = nullptr;

        {
            std::lock_guard<std::mutex> outLock(outboundMutex_);
            wakeToClose = writeWakeEvent_;
            writeWakeEvent_ = nullptr;
            outboundQueue_.clear();
        }
    }

    if (threadToJoin.joinable()) {
        threadToJoin.join();
    }
    if (stopToClose != nullptr) {
        CloseHandle(stopToClose);
    }
    if (wakeToClose != nullptr) {
        CloseHandle(wakeToClose);
    }
    connected_.store(false, std::memory_order_release);
}

bool PipeClient::sendLine(std::string line) {
    if (line.empty()) {
        return false;
    }
    if (line.back() != '\n') {
        line.push_back('\n');
    }

    std::lock_guard<std::mutex> lock(outboundMutex_);
    if (!started_.load(std::memory_order_acquire) || writeWakeEvent_ == nullptr) {
        return false;
    }
    if (outboundQueue_.size() >= kMaxOutboundQueueSize) {
        outboundQueue_.pop_front();
    }
    outboundQueue_.push_back(std::move(line));
    SetEvent(writeWakeEvent_);
    return true;
}

void PipeClient::workerLoop(HANDLE localStopEvent, HANDLE localWakeEvent) {
    if (localStopEvent == nullptr || localWakeEvent == nullptr) {
        return;
    }

    while (WaitForSingleObject(localStopEvent, 0) != WAIT_OBJECT_0) {
        HANDLE hPipe = CreateFileW(
            pipeName_.c_str(),
            kPipeClientDesiredAccess,
            0,
            nullptr,
            OPEN_EXISTING,
            FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_ANONYMOUS,
            nullptr);

        if (hPipe == INVALID_HANDLE_VALUE) {
            const DWORD err = GetLastError();
            if (err == ERROR_PIPE_BUSY) {
                WaitNamedPipeW(pipeName_.c_str(), 50);
                if (WaitForSingleObject(localStopEvent, 10) == WAIT_OBJECT_0) {
                    break;
                }
            } else {
                if (WaitForSingleObject(localStopEvent, reconnectDelayMs_) == WAIT_OBJECT_0) {
                    break;
                }
            }
            continue;
        }

        if (!verifyPipeServerIdentity(hPipe)) {
            CloseHandle(hPipe);
            if (WaitForSingleObject(localStopEvent, reconnectDelayMs_) == WAIT_OBJECT_0) {
                break;
            }
            continue;
        }

        DWORD pipeMode = PIPE_READMODE_BYTE;
        SetNamedPipeHandleState(hPipe, &pipeMode, nullptr, nullptr);

        connected_.store(true, std::memory_order_release);
        if (callbacks_.onConnected) {
            callbacks_.onConnected();
        }

        runConnectedLoop(hPipe, localStopEvent, localWakeEvent);

        connected_.store(false, std::memory_order_release);
        CloseHandle(hPipe);

        {
            std::lock_guard<std::mutex> lock(outboundMutex_);
            outboundQueue_.clear();
        }
        if (callbacks_.onDisconnected) {
            callbacks_.onDisconnected();
        }

        if (WaitForSingleObject(localStopEvent, reconnectDelayMs_) == WAIT_OBJECT_0) {
            break;
        }
    }
}

void PipeClient::runConnectedLoop(HANDLE hPipe, HANDLE stopEvent, HANDLE writeWakeEvent) {
    HANDLE readCompleteEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    HANDLE writeCompleteEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (readCompleteEvent == nullptr || writeCompleteEvent == nullptr) {
        if (readCompleteEvent != nullptr) CloseHandle(readCompleteEvent);
        if (writeCompleteEvent != nullptr) CloseHandle(writeCompleteEvent);
        return;
    }

    std::array<char, kReadBufferBytes> readBuf{};
    std::string readAccum;
    readAccum.reserve(1024);

    OVERLAPPED readOv{};
    readOv.hEvent = readCompleteEvent;
    bool readPending = false;
    bool broken = false;

    auto processReadBytes = [&](DWORD bytesRead) {
        if (bytesRead == 0) {
            broken = true;
            return;
        }
        readAccum.append(readBuf.data(), bytesRead);
        if (readAccum.size() > kMaxInboundLineBytes) {
            const std::size_t lastNl = readAccum.rfind('\n');
            if (lastNl == std::string::npos) {
                readAccum.clear();
                return;
            }
            readAccum.erase(0, lastNl + 1);
        }

        std::size_t nlPos = 0;
        while ((nlPos = readAccum.find('\n')) != std::string::npos) {
            std::string line = readAccum.substr(0, nlPos);
            if (!line.empty() && line.back() == '\r') {
                line.pop_back();
            }
            readAccum.erase(0, nlPos + 1);
            if (!line.empty() && callbacks_.onLineReceived) {
                callbacks_.onLineReceived(std::move(line));
            }
        }
    };

    auto drainOutbound = [&]() {
        while (!broken && WaitForSingleObject(stopEvent, 0) != WAIT_OBJECT_0) {
            std::string nextLine;
            {
                std::lock_guard<std::mutex> lock(outboundMutex_);
                if (outboundQueue_.empty()) {
                    break;
                }
                nextLine = std::move(outboundQueue_.front());
                outboundQueue_.pop_front();
            }
            if (!writeSingleLineOverlapped(hPipe, nextLine, stopEvent, writeCompleteEvent)) {
                broken = true;
                break;
            }
        }
    };

    // Drain any line already queued before entering the read loop.
    drainOutbound();

    while (!broken && WaitForSingleObject(stopEvent, 0) != WAIT_OBJECT_0) {
        if (!readPending) {
            ResetEvent(readCompleteEvent);
            readOv = OVERLAPPED{};
            readOv.hEvent = readCompleteEvent;
            DWORD bytesRead = 0;
            const BOOL ok = ReadFile(
                hPipe,
                readBuf.data(),
                static_cast<DWORD>(readBuf.size()),
                &bytesRead,
                &readOv);
            if (ok) {
                processReadBytes(bytesRead);
                drainOutbound();
                continue;
            }
            const DWORD err = GetLastError();
            if (err == ERROR_IO_PENDING) {
                readPending = true;
            } else {
                broken = true;
                break;
            }
        }

        HANDLE waitHandles[3] = { stopEvent, readCompleteEvent, writeWakeEvent };
        const DWORD waitRes = WaitForMultipleObjects(3, waitHandles, FALSE, INFINITE);
        if (waitRes == WAIT_OBJECT_0) {
            break;
        }
        if (waitRes == WAIT_OBJECT_0 + 1) {
            readPending = false;
            DWORD bytesRead = 0;
            if (!GetOverlappedResult(hPipe, &readOv, &bytesRead, FALSE)) {
                broken = true;
                break;
            }
            processReadBytes(bytesRead);
            drainOutbound();
        } else if (waitRes == WAIT_OBJECT_0 + 2) {
            drainOutbound();
        } else {
            broken = true;
            break;
        }
    }

    if (readPending) {
        CancelIoEx(hPipe, &readOv);
        DWORD ignored = 0;
        GetOverlappedResult(hPipe, &readOv, &ignored, TRUE);
    }

    CloseHandle(readCompleteEvent);
    CloseHandle(writeCompleteEvent);
}

bool PipeClient::writeSingleLineOverlapped(
    HANDLE hPipe,
    const std::string& line,
    HANDLE stopEvent,
    HANDLE writeCompleteEvent) {
    std::size_t offset = 0;
    while (offset < line.size()) {
        ResetEvent(writeCompleteEvent);
        OVERLAPPED writeOv{};
        writeOv.hEvent = writeCompleteEvent;

        const DWORD chunk = static_cast<DWORD>(line.size() - offset);
        DWORD written = 0;
        const BOOL ok = WriteFile(
            hPipe,
            line.data() + offset,
            chunk,
            &written,
            &writeOv);

        if (ok) {
            offset += written;
            continue;
        }

        const DWORD err = GetLastError();
        if (err != ERROR_IO_PENDING) {
            return false;
        }

        HANDLE waitHandles[2] = { stopEvent, writeCompleteEvent };
        const DWORD waitRes = WaitForMultipleObjects(2, waitHandles, FALSE, 2000);
        if (waitRes == WAIT_OBJECT_0 + 1) {
            if (!GetOverlappedResult(hPipe, &writeOv, &written, FALSE)) {
                return false;
            }
            offset += written;
        } else {
            CancelIoEx(hPipe, &writeOv);
            DWORD ignored = 0;
            GetOverlappedResult(hPipe, &writeOv, &ignored, TRUE);
            return false;
        }
    }
    return true;
}

} // namespace voicemore::ime
