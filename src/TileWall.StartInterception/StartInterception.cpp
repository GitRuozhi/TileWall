#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <windowsx.h>
#include <appmodel.h>
#include <commctrl.h>
#include <strsafe.h>
#include <tlhelp32.h>
#include <detours.h>
#include <cwchar>
#include <cstring>
#include <initializer_list>
#include <new>
#include <vector>

extern "C" BOOLEAN WINAPI SystemFunction036(PVOID buffer, ULONG length);

namespace {

constexpr DWORD TimeoutMs = 4000;
constexpr DWORD DetourRetryMs = 1600;
constexpr BYTE Windows11Prologue[] = {
    0x48, 0x89, 0x5c, 0x24, 0x20, 0x55, 0x56, 0x57,
    0x41, 0x56, 0x41, 0x57, 0x48, 0x8d, 0xac, 0x24, 0x70, 0xff, 0xff, 0xff
};
constexpr BYTE Windows10Prologue[] = {
    0x48, 0x89, 0x5c, 0x24, 0x20, 0x55, 0x56, 0x57,
    0x48, 0x81, 0xec, 0x70, 0x01, 0x00, 0x00, 0x48, 0x8b, 0x05, 0x7a, 0x10
};

struct TargetProfile {
    DWORD showStartRva;
    DWORD imageSize;
    DWORD timestamp;
    GUID pdb;
    const BYTE* prologue;
    size_t prologueLength;
};

constexpr TargetProfile ObservedTargets[] = {
    { 0x141af0, 0x9d3000, 0x59290a19,
        { 0x0c0264b1, 0xdc91, 0x4a0a, { 0xcf, 0x98, 0xda, 0x9b, 0xd6, 0xf2, 0x02, 0x29 } },
        Windows11Prologue, sizeof(Windows11Prologue) },
    { 0xe9b0, 0x6b5000, 0x4604d69a,
        { 0xf394a3c1, 0x6bdd, 0x9ede, { 0x12, 0x7a, 0xc2, 0x1d, 0x6c, 0x77, 0x91, 0x16 } },
        Windows10Prologue, sizeof(Windows10Prologue) }
};

constexpr wchar_t SystemLauncherPath[] = L"System32\\twinui.pcshell.dll";
constexpr wchar_t MessageName[] = L"TileWall.StartInterception.Bootstrap.6";
constexpr DWORD Protocol = 0x36535754;
constexpr DWORD RequestCapacity = 1024;
// Both supported Shell images use invocation method 11 for the taskbar Start button.
constexpr int StartButtonMethod = 11;

enum Handoff : LONG { Waiting, Claimed, Canceled };
enum Phase : LONG { Initializing, Prepared, Releasing, ReleaseFailed, Released };

struct StartRequest {
    POINT point;
    BOOL hasPoint;
    HWND clickTray;
    ULONGLONG pressedAt;
};

struct TaskbarClick {
    HWND tray;
    ULONGLONG pressedAt;
    RECT buttonBounds;
    POINT point;
    bool released;
};

TaskbarClick g_taskbarClick{};
SRWLOCK g_taskbarClickLock = SRWLOCK_INIT;

struct SharedSession {
    DWORD protocol;
    DWORD explorerId;
    DWORD ownerId;
    DWORD sessionId;
    ULONG_PTR nonce;
    HANDLE mapping;
    HANDLE notify;
    HANDLE progress;
    HANDLE stop;
    HANDLE owner;
    volatile LONG handoff;
    volatile LONG phase;
    volatile LONG status;
    volatile LONG enabled;
    volatile LONG stopRequested;
    PVOID volatile startButton;
    BOOL startButtonInstalled;
    HANDLE bootstrapReady;
    alignas(8) volatile LONG64 requestRead;
    alignas(8) volatile LONG64 requestWritten;
    StartRequest requests[RequestCapacity];
};

struct Controller {
    HWND tray;
    HANDLE explorer;
    HANDLE mapping;
    HANDLE notify;
    HANDLE progress;
    HANDLE stop;
    HHOOK bootstrap;
    SharedSession* shared;
};

struct CodeViewRecord {
    DWORD format;
    GUID identifier;
    DWORD age;
};

using ShowStartView = HRESULT(WINAPI*)(void*, int, int);

HMODULE g_module;
Controller g_controller;
SRWLOCK g_controllerLock = SRWLOCK_INIT;
SRWLOCK g_requestWriters = SRWLOCK_INIT;
SharedSession* volatile g_receiver;
volatile LONG g_remoteBusy;
volatile LONG g_callbacks;
ShowStartView g_original;

class ControllerLock {
public:
    ControllerLock() { AcquireSRWLockExclusive(&g_controllerLock); }
    ~ControllerLock() { ReleaseSRWLockExclusive(&g_controllerLock); }
    ControllerLock(const ControllerLock&) = delete;
    ControllerLock& operator=(const ControllerLock&) = delete;
};

class CallbackScope {
public:
    CallbackScope() { InterlockedIncrement(&g_callbacks); }
    ~CallbackScope() { InterlockedDecrement(&g_callbacks); }
    CallbackScope(const CallbackScope&) = delete;
    CallbackScope& operator=(const CallbackScope&) = delete;
};

LONG Read(volatile LONG& value)
{
    return InterlockedCompareExchange(&value, 0, 0);
}

HWND StartButton(SharedSession& session)
{
    return static_cast<HWND>(InterlockedCompareExchangePointer(&session.startButton, nullptr, nullptr));
}

DWORD LastErrorOrFailure()
{
    const DWORD error = GetLastError();
    return error ? error : ERROR_GEN_FAILURE;
}

bool ImagePath(HANDLE process, wchar_t (&path)[MAX_PATH])
{
    DWORD length = ARRAYSIZE(path);
    return QueryFullProcessImageNameW(process, 0, path, &length) != FALSE;
}

bool SystemPath(const wchar_t* leaf, wchar_t (&path)[MAX_PATH])
{
    wchar_t root[MAX_PATH];
    const UINT length = GetSystemWindowsDirectoryW(root, ARRAYSIZE(root));
    return length && length < ARRAYSIZE(root) &&
        SUCCEEDED(StringCchPrintfW(path, ARRAYSIZE(path), L"%s\\%s", root, leaf));
}

bool ReadToken(HANDLE process, BYTE (&user)[256], TOKEN_STATISTICS& statistics)
{
    HANDLE token = nullptr;
    if (!OpenProcessToken(process, TOKEN_QUERY, &token))
        return false;
    DWORD length = 0;
    alignas(void*) BYTE integrity[256]{};
    const bool retrieved = GetTokenInformation(token, TokenUser, user, sizeof(user), &length) &&
        GetTokenInformation(token, TokenStatistics, &statistics, sizeof(statistics), &length) &&
        GetTokenInformation(token, TokenIntegrityLevel, integrity, sizeof(integrity), &length);
    CloseHandle(token);
    if (!retrieved)
        return false;
    const auto sid = reinterpret_cast<TOKEN_MANDATORY_LABEL*>(integrity)->Label.Sid;
    const DWORD integrityRid = *GetSidSubAuthority(sid, *GetSidSubAuthorityCount(sid) - 1);
    return integrityRid == SECURITY_MANDATORY_MEDIUM_RID;
}

bool VerifyPeer(HANDLE peer, DWORD expectedId, DWORD expectedSession)
{
    DWORD peerSession = 0;
    DWORD selfSession = 0;
    if (GetProcessId(peer) != expectedId ||
        !ProcessIdToSessionId(expectedId, &peerSession) || peerSession != expectedSession ||
        !ProcessIdToSessionId(GetCurrentProcessId(), &selfSession) || selfSession != peerSession || !peerSession)
        return false;

    alignas(void*) BYTE selfUser[256]{};
    alignas(void*) BYTE peerUser[256]{};
    TOKEN_STATISTICS self{}, other{};
    return ReadToken(GetCurrentProcess(), selfUser, self) && ReadToken(peer, peerUser, other) &&
        EqualSid(reinterpret_cast<TOKEN_USER*>(selfUser)->User.Sid,
            reinterpret_cast<TOKEN_USER*>(peerUser)->User.Sid) &&
        self.AuthenticationId.LowPart == other.AuthenticationId.LowPart &&
        self.AuthenticationId.HighPart == other.AuthenticationId.HighPart;
}

bool IsExpectedExplorer(HANDLE process)
{
    wchar_t expected[MAX_PATH];
    wchar_t actual[MAX_PATH];
    return SystemPath(L"explorer.exe", expected) && ImagePath(process, actual) &&
        CompareStringOrdinal(actual, -1, expected, -1, TRUE) == CSTR_EQUAL;
}

bool IsExpectedOwner(HANDLE process)
{
    wchar_t modulePath[MAX_PATH];
    wchar_t expected[MAX_PATH];
    const DWORD size = GetModuleFileNameW(g_module, modulePath, ARRAYSIZE(modulePath));
    if (!size || size >= ARRAYSIZE(modulePath) || !ImagePath(process, expected))
        return false;
    wchar_t* name = wcsrchr(modulePath, L'\\');
    return name && SUCCEEDED(StringCchCopyW(name + 1,
        ARRAYSIZE(modulePath) - static_cast<size_t>(name + 1 - modulePath), L"TileWall.exe")) &&
        CompareStringOrdinal(modulePath, -1, expected, -1, TRUE) == CSTR_EQUAL;
}

bool InTargetImage(const TargetProfile& target, DWORD offset, size_t length)
{
    return offset < target.imageSize && length <= target.imageSize - offset;
}

ShowStartView FindVerifiedTarget(const BYTE* base)
{
    MEMORY_BASIC_INFORMATION mapping{};
    if (!VirtualQuery(base, &mapping, sizeof(mapping)) || mapping.RegionSize < sizeof(IMAGE_NT_HEADERS64))
        return nullptr;
    const auto dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew < 0 ||
        static_cast<size_t>(dos->e_lfanew) > mapping.RegionSize - sizeof(IMAGE_NT_HEADERS64))
        return nullptr;
    const auto header = reinterpret_cast<const IMAGE_NT_HEADERS64*>(base + dos->e_lfanew);
    if (header->Signature != IMAGE_NT_SIGNATURE || header->FileHeader.Machine != IMAGE_FILE_MACHINE_AMD64 ||
        header->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC ||
        header->OptionalHeader.NumberOfRvaAndSizes <= IMAGE_DIRECTORY_ENTRY_DEBUG)
        return nullptr;

    for (const auto& target : ObservedTargets) {
        if (header->FileHeader.TimeDateStamp != target.timestamp || header->OptionalHeader.SizeOfImage != target.imageSize ||
            !InTargetImage(target, target.showStartRva, target.prologueLength) ||
            memcmp(base + target.showStartRva, target.prologue, target.prologueLength) != 0)
            continue;
        const auto& table = header->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_DEBUG];
        if (!InTargetImage(target, table.VirtualAddress, table.Size))
            continue;
        const auto debug = reinterpret_cast<const IMAGE_DEBUG_DIRECTORY*>(base + table.VirtualAddress);
        const auto count = table.Size / sizeof(IMAGE_DEBUG_DIRECTORY);
        for (size_t index = 0; index < count; ++index) {
            const auto& entry = debug[index];
            if (entry.Type != IMAGE_DEBUG_TYPE_CODEVIEW || entry.SizeOfData < sizeof(CodeViewRecord) ||
                !InTargetImage(target, entry.AddressOfRawData, entry.SizeOfData))
                continue;
            const auto details = reinterpret_cast<const CodeViewRecord*>(base + entry.AddressOfRawData);
            if (details->format == 0x53445352 && details->age == 1 &&
                memcmp(&details->identifier, &target.pdb, sizeof(target.pdb)) == 0)
                return reinterpret_cast<ShowStartView>(reinterpret_cast<ULONG_PTR>(base) + target.showStartRva);
        }
    }
    return nullptr;
}

ShowStartView FindExplorerTarget(HMODULE image)
{
    wchar_t expected[MAX_PATH];
    wchar_t path[MAX_PATH];
    const DWORD length = GetModuleFileNameW(image, path, ARRAYSIZE(path));
    if (!length || length >= ARRAYSIZE(path) || !SystemPath(SystemLauncherPath, expected) ||
        CompareStringOrdinal(path, -1, expected, -1, TRUE) != CSTR_EQUAL)
        return nullptr;
    return FindVerifiedTarget(reinterpret_cast<const BYTE*>(image));
}

DWORD ControllerSupportStatus()
{
    UINT32 packageLength = 0;
    if (GetCurrentPackageFullName(&packageLength, nullptr) != APPMODEL_ERROR_NO_PACKAGE ||
        !IsExpectedOwner(GetCurrentProcess()))
        return ERROR_NOT_SUPPORTED;

    wchar_t path[MAX_PATH];
    if (!SystemPath(SystemLauncherPath, path))
        return ERROR_PATH_NOT_FOUND;
    const HANDLE file = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE,
        nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE)
        return LastErrorOrFailure();
    const HANDLE image = CreateFileMappingW(file, nullptr, PAGE_READONLY | SEC_IMAGE_NO_EXECUTE, 0, 0, nullptr);
    if (!image) {
        const DWORD error = LastErrorOrFailure();
        CloseHandle(file);
        return error;
    }
    CloseHandle(file);
    const auto base = static_cast<const BYTE*>(MapViewOfFile(image, FILE_MAP_READ, 0, 0, 0));
    if (!base) {
        const DWORD error = LastErrorOrFailure();
        CloseHandle(image);
        return error;
    }
    CloseHandle(image);
    const DWORD result = FindVerifiedTarget(base) ? ERROR_SUCCESS : ERROR_REVISION_MISMATCH;
    UnmapViewOfFile(base);
    return result;
}

void PublishState(SharedSession& session, Phase phase, DWORD status)
{
    InterlockedExchange(&session.status, static_cast<LONG>(status));
    InterlockedExchange(&session.phase, phase);
    SetEvent(session.progress);
}

DWORD TaskbarThread(HWND tray)
{
    DWORD processId = 0;
    const DWORD threadId = GetWindowThreadProcessId(tray, &processId);
    wchar_t className[32]{};
    if (processId != GetCurrentProcessId() || !GetClassNameW(tray, className, ARRAYSIZE(className)))
        return 0;
    return std::wcscmp(className, L"Shell_TrayWnd") == 0 ||
        std::wcscmp(className, L"Shell_SecondaryTrayWnd") == 0 ? threadId : 0;
}

LRESULT CALLBACK StartButtonSubclass(HWND button, UINT message, WPARAM wParam, LPARAM lParam,
    UINT_PTR id, DWORD_PTR data)
{
    const CallbackScope callback;
    auto& session = *reinterpret_cast<SharedSession*>(data);
    if (message == WM_NCDESTROY || Read(session.stopRequested)) {
        if (RemoveWindowSubclass(button, StartButtonSubclass, id) || message == WM_NCDESTROY) {
            AcquireSRWLockExclusive(&g_taskbarClickLock);
            g_taskbarClick = {};
            ReleaseSRWLockExclusive(&g_taskbarClickLock);
            InterlockedExchangePointer(&session.startButton, nullptr);
            if (Read(session.stopRequested))
                SetEvent(session.stop);
        }
    } else if (Read(session.enabled)) {
        if (message == WM_LBUTTONDOWN || message == WM_LBUTTONDBLCLK) {
            const auto position = GetMessagePos();
            const POINT point{ GET_X_LPARAM(position), GET_Y_LPARAM(position) };
            const ULONGLONG now = GetTickCount64();
            const ULONGLONG pressedAt = now - (static_cast<DWORD>(now) - static_cast<DWORD>(GetMessageTime()));
            RECT bounds{};
            GetClientRect(button, &bounds);
            // Keep the button's position at the press if automatic hiding moves the tray.
            OffsetRect(&bounds, point.x - GET_X_LPARAM(lParam), point.y - GET_Y_LPARAM(lParam));
            const HWND tray = GetParent(button);
            AcquireSRWLockExclusive(&g_taskbarClickLock);
            g_taskbarClick = { tray, pressedAt, bounds, {}, false };
            ReleaseSRWLockExclusive(&g_taskbarClickLock);
        } else if (message == WM_LBUTTONUP) {
            const auto position = GetMessagePos();
            const POINT point{ GET_X_LPARAM(position), GET_Y_LPARAM(position) };
            AcquireSRWLockExclusive(&g_taskbarClickLock);
            if (g_taskbarClick.tray && PtInRect(&g_taskbarClick.buttonBounds, point)) {
                g_taskbarClick.point = point;
                g_taskbarClick.released = true;
            } else {
                g_taskbarClick = {};
            }
            ReleaseSRWLockExclusive(&g_taskbarClickLock);
        } else if (message == WM_CANCELMODE || message == WM_CAPTURECHANGED) {
            AcquireSRWLockExclusive(&g_taskbarClickLock);
            if (!g_taskbarClick.released)
                g_taskbarClick = {};
            ReleaseSRWLockExclusive(&g_taskbarClickLock);
        }
    }
    return DefSubclassProc(button, message, wParam, lParam);
}

DWORD RemoveStartButton(SharedSession& session)
{
    const HWND button = StartButton(session);
    if (!button)
        return ERROR_SUCCESS;
    // Removing a subclass must run on the thread that owns the button.
    SendMessageTimeoutW(button, WM_NULL, 0, 0, SMTO_ABORTIFHUNG | SMTO_ERRORONEXIT, DetourRetryMs, nullptr);
    return StartButton(session) ? ERROR_TIMEOUT : ERROR_SUCCESS;
}

TaskbarClick TakeTaskbarClick()
{
    // The Start request can run on a different Explorer thread after button-up.
    TaskbarClick click{};
    AcquireSRWLockExclusive(&g_taskbarClickLock);
    if (g_taskbarClick.released) {
        click = g_taskbarClick;
        g_taskbarClick = {};
    }
    ReleaseSRWLockExclusive(&g_taskbarClickLock);
    return click;
}
StartRequest ReadStartRequest(int method)
{
    if (method != StartButtonMethod)
        return {};

    const auto click = TakeTaskbarClick();
    if (click.tray)
        return { click.point, TRUE, click.tray, click.pressedAt };

    const auto messagePosition = GetMessagePos();
    const POINT messagePoint{ GET_X_LPARAM(messagePosition), GET_Y_LPARAM(messagePosition) };
    const HWND tray = GetAncestor(WindowFromPhysicalPoint(messagePoint), GA_ROOT);
    if (TaskbarThread(tray) == GetCurrentThreadId())
        return { messagePoint, TRUE, nullptr, 0 };

    POINT cursor{};
    return GetPhysicalCursorPos(&cursor) && TaskbarThread(GetAncestor(WindowFromPhysicalPoint(cursor), GA_ROOT))
        ? StartRequest{ cursor, TRUE, nullptr, 0 } : StartRequest{};
}

bool QueueStartRequest(SharedSession& session, const StartRequest& request)
{
    // Serialize Explorer producers locally. The controller never holds this lock.
    AcquireSRWLockExclusive(&g_requestWriters);
    const auto written = static_cast<ULONGLONG>(InterlockedCompareExchange64(&session.requestWritten, 0, 0));
    const auto read = static_cast<ULONGLONG>(InterlockedCompareExchange64(&session.requestRead, 0, 0));
    const bool queued = written - read < RequestCapacity;
    if (queued) {
        session.requests[written % RequestCapacity] = request;
        InterlockedExchange64(&session.requestWritten, static_cast<LONG64>(written + 1));
    }
    ReleaseSRWLockExclusive(&g_requestWriters);
    if (queued)
        SetEvent(session.notify);
    return queued;
}

bool TakeStartRequest(SharedSession& session, StartRequest& request)
{
    const auto read = static_cast<ULONGLONG>(InterlockedCompareExchange64(&session.requestRead, 0, 0));
    const auto written = static_cast<ULONGLONG>(InterlockedCompareExchange64(&session.requestWritten, 0, 0));
    if (read == written)
        return false;
    request = session.requests[read % RequestCapacity];
    InterlockedExchange64(&session.requestRead, static_cast<LONG64>(read + 1));
    return true;
}

HRESULT WINAPI RedirectShowStartView(void* launcher, int method, int flags)
{
    const CallbackScope callback;
    const auto receiver = static_cast<SharedSession*>(InterlockedCompareExchangePointer(
        reinterpret_cast<PVOID volatile*>(&g_receiver), nullptr, nullptr));
    HRESULT result = S_OK;
    if (receiver && Read(receiver->enabled)) {
        // Hand off Explorer's foreground permission before TileWall handles the request.
        AllowSetForegroundWindow(receiver->ownerId);
        if (!QueueStartRequest(*receiver, ReadStartRequest(method)))
            result = HRESULT_FROM_WIN32(ERROR_NO_SYSTEM_RESOURCES);
    } else {
        result = g_original(launcher, method, flags);
    }
    return result;
}

struct ExplorerThreads {
    std::vector<HANDLE> handles;

    ~ExplorerThreads()
    {
        for (HANDLE thread : handles)
            CloseHandle(thread);
    }

    DWORD Capture()
    {
        const DWORD processId = GetCurrentProcessId();
        const DWORD currentThread = GetCurrentThreadId();
        HANDLE snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
        if (snapshot == INVALID_HANDLE_VALUE)
            return LastErrorOrFailure();
        THREADENTRY32 entry{};
        entry.dwSize = sizeof(entry);
        DWORD status = ERROR_SUCCESS;
        if (!Thread32First(snapshot, &entry)) {
            status = LastErrorOrFailure();
        } else {
            do {
                if (entry.th32OwnerProcessID != processId || entry.th32ThreadID == currentThread)
                    continue;
                HANDLE thread = OpenThread(THREAD_SUSPEND_RESUME | THREAD_GET_CONTEXT | THREAD_SET_CONTEXT |
                    THREAD_QUERY_INFORMATION | SYNCHRONIZE, FALSE, entry.th32ThreadID);
                if (thread) {
                    try {
                        handles.push_back(thread);
                    } catch (const std::bad_alloc&) {
                        CloseHandle(thread);
                        status = ERROR_NOT_ENOUGH_MEMORY;
                        break;
                    }
                } else {
                    const auto error = GetLastError();
                    if (error != ERROR_INVALID_PARAMETER) {
                        status = error;
                        break;
                    }
                }
            } while (Thread32Next(snapshot, &entry));
        }
        CloseHandle(snapshot);
        return status;
    }
};

enum class DetourAction { Attach, Detach, ConfirmIdle };

DWORD ChangeDetour(DetourAction action)
{
    ExplorerThreads threads;
    auto status = threads.Capture();
    if (status)
        return status;
    auto operation = DetourTransactionBegin();
    if (operation)
        return static_cast<DWORD>(operation);

    // Register the exact operation before enrolling the other threads. Detours
    // updates any PCs that currently point into its target or trampoline.
    if (action == DetourAction::Attach)
        operation = DetourAttach(reinterpret_cast<PVOID*>(&g_original), reinterpret_cast<PVOID>(RedirectShowStartView));
    else if (action == DetourAction::Detach)
        operation = DetourDetach(reinterpret_cast<PVOID*>(&g_original), reinterpret_cast<PVOID>(RedirectShowStartView));
    if (!operation) {
        for (HANDLE thread : threads.handles) {
            operation = DetourUpdateThread(thread);
            if (operation) {
                if (WaitForSingleObject(thread, 0) == WAIT_OBJECT_0)
                    operation = ERROR_RETRY;
                break;
            }
        }
    }
    if (!operation && action != DetourAction::Attach) {
        // Another call may be executing the trampoline or returning from a
        // Win32 notification API. Let it finish before invalidating the target.
        if (Read(g_callbacks)) {
            operation = ERROR_RETRY;
        } else {
            const auto base = reinterpret_cast<ULONG_PTR>(g_module);
            const auto dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
            const auto pe = reinterpret_cast<const IMAGE_NT_HEADERS64*>(base + dos->e_lfanew);
            const auto end = base + pe->OptionalHeader.SizeOfImage;
            for (HANDLE thread : threads.handles) {
                CONTEXT context{};
                context.ContextFlags = CONTEXT_CONTROL;
                if (!GetThreadContext(thread, &context)) {
                    if (WaitForSingleObject(thread, 0) != WAIT_OBJECT_0)
                        operation = ERROR_RETRY;
                } else if (context.Rip >= base && context.Rip < end) {
                    operation = ERROR_RETRY;
                }
                if (operation)
                    break;
            }
        }
    }
    if (operation || action == DetourAction::ConfirmIdle) {
        DetourTransactionAbort();
        return static_cast<DWORD>(operation);
    }
    return static_cast<DWORD>(DetourTransactionCommit());
}

DWORD ChangeDetourWithRetry(DetourAction action)
{
    const ULONGLONG started = GetTickCount64();
    for (;;) {
        const DWORD status = ChangeDetour(action);
        if (status != ERROR_RETRY || GetTickCount64() - started >= DetourRetryMs)
            return status;
        Sleep(25);
    }
}

void ReleaseRemoteSession(SharedSession* session, DWORD status)
{
    HANDLE mapping = session->mapping;
    HANDLE progress = session->progress;
    HANDLE owner = session->owner;
    HANDLE notify = session->notify;
    HANDLE stop = session->stop;
    PublishState(*session, Released, status);
    UnmapViewOfFile(session);
    CloseHandle(mapping);
    CloseHandle(owner);
    CloseHandle(notify);
    CloseHandle(stop);
    CloseHandle(progress);
}

DWORD WINAPI RunInExplorer(void* parameter)
{
    auto* session = static_cast<SharedSession*>(parameter);
    WaitForSingleObject(session->bootstrapReady, INFINITE);
    CloseHandle(session->bootstrapReady);
    HMODULE shellImage = nullptr;
    DWORD error = ERROR_SUCCESS;
    if (!IsExpectedExplorer(GetCurrentProcess()) || !VerifyPeer(session->owner, session->ownerId, session->sessionId) ||
        !IsExpectedOwner(session->owner)) {
        error = ERROR_ACCESS_DENIED;
    } else if (!GetModuleHandleExW(0, L"twinui.pcshell.dll", &shellImage)) {
        error = ERROR_MOD_NOT_FOUND;
    } else if (!(g_original = FindExplorerTarget(shellImage))) {
        error = ERROR_REVISION_MISMATCH;
    } else if (Read(session->stopRequested) ||
        WaitForSingleObject(session->owner, 0) == WAIT_OBJECT_0) {
        error = ERROR_CANCELLED;
    } else {
        InterlockedExchangePointer(reinterpret_cast<PVOID volatile*>(&g_receiver), session);
        error = ChangeDetourWithRetry(DetourAction::Attach);
        if (error)
            InterlockedExchangePointer(reinterpret_cast<PVOID volatile*>(&g_receiver), nullptr);
    }

    const bool detoured = !error;
    const bool hadSubclass = session->startButtonInstalled != FALSE;
    if (detoured)
        PublishState(*session, Prepared, ERROR_SUCCESS);
    else if (hadSubclass)
        SetEvent(session->stop);

    if (detoured || hadSubclass) {
        const HANDLE lifetime[]{ session->stop, session->owner };
        bool ownerExited = false;
        for (;;) {
            const auto signal = WaitForMultipleObjects(ownerExited ? 1 : ARRAYSIZE(lifetime), lifetime, FALSE, INFINITE);
            ownerExited = ownerExited || signal == WAIT_OBJECT_0 + 1;
            InterlockedExchange(&session->enabled, FALSE);
            InterlockedExchange(&session->stopRequested, TRUE);
            PublishState(*session, Releasing, ERROR_SUCCESS);
            DWORD cleanup = RemoveStartButton(*session);
            if (!cleanup)
                cleanup = ChangeDetourWithRetry(detoured ? DetourAction::Detach : DetourAction::ConfirmIdle);
            if (!cleanup)
                break;
            // Keep the inactive hook's state reachable until a later Stop
            // can finish removal. A failed removal does no polling.
            PublishState(*session, ReleaseFailed, cleanup);
        }
        InterlockedExchangePointer(reinterpret_cast<PVOID volatile*>(&g_receiver), nullptr);
    }

    if (shellImage)
        FreeLibrary(shellImage);
    InterlockedExchange(&g_remoteBusy, FALSE);
    ReleaseRemoteSession(session, error);
    FreeLibraryAndExitThread(g_module, 0);
}

LRESULT CALLBACK BootstrapExplorer(int code, WPARAM removed, LPARAM parameter)
{
    if (code == HC_ACTION && removed == PM_REMOVE) {
        auto* message = reinterpret_cast<MSG*>(parameter);
        const UINT bootstrap = RegisterWindowMessageW(MessageName);
        if (bootstrap && message->message == bootstrap && message->wParam && message->lParam) {
            const HANDLE mapping = reinterpret_cast<HANDLE>(message->wParam);
            auto* session = static_cast<SharedSession*>(MapViewOfFile(mapping, FILE_MAP_WRITE, 0, 0, sizeof(SharedSession)));
            if (session) {
                const bool isRequest = session->protocol == Protocol && session->explorerId == GetCurrentProcessId() &&
                    session->mapping == mapping && session->nonce == static_cast<ULONG_PTR>(message->lParam);
                if (isRequest && InterlockedCompareExchange(&session->handoff, Claimed, Waiting) == Waiting) {
                    // Consume this process-local message instead of delivering
                    // its handle and generation to the taskbar WndProc.
                    message->message = WM_NULL;
                    message->wParam = 0;
                    message->lParam = 0;
                    if (InterlockedCompareExchange(&g_remoteBusy, TRUE, FALSE) != FALSE) {
                        ReleaseRemoteSession(session, ERROR_BUSY);
                    } else {
                        HMODULE self = nullptr;
                        HANDLE worker = nullptr;
                        if (GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
                            reinterpret_cast<LPCWSTR>(BootstrapExplorer), &self)) {
                            session->bootstrapReady = CreateEventW(nullptr, FALSE, FALSE, nullptr);
                            if (session->bootstrapReady)
                                worker = CreateThread(nullptr, 0, RunInExplorer, session, 0, nullptr);
                        }
                        if (worker) {
                            const HWND button = FindWindowExW(message->hwnd, nullptr, L"Start", nullptr);
                            if (button && SetWindowSubclass(button, StartButtonSubclass, 1, reinterpret_cast<DWORD_PTR>(session))) {
                                session->startButtonInstalled = TRUE;
                                InterlockedExchangePointer(&session->startButton, button);
                            }
                            SetEvent(session->bootstrapReady);
                            CloseHandle(worker);
                        } else {
                            const auto error = LastErrorOrFailure();
                            if (session->bootstrapReady)
                                CloseHandle(session->bootstrapReady);
                            InterlockedExchange(&g_remoteBusy, FALSE);
                            ReleaseRemoteSession(session, error);
                            if (self)
                                FreeLibrary(self);
                        }
                    }
                } else {
                    UnmapViewOfFile(session);
                }
            }
        }
    }
    return CallNextHookEx(nullptr, code, removed, parameter);
}

void RevokeRemoteHandle(HANDLE explorer, HANDLE handle)
{
    if (!handle)
        return;
    HANDLE local = nullptr;
    if (DuplicateHandle(explorer, handle, GetCurrentProcess(), &local, 0, FALSE,
        DUPLICATE_SAME_ACCESS | DUPLICATE_CLOSE_SOURCE))
        CloseHandle(local);
}

DWORD ReleaseBootstrapHook(Controller& owner)
{
    if (!owner.bootstrap)
        return ERROR_SUCCESS;
    if (!UnhookWindowsHookEx(owner.bootstrap)) {
        const DWORD status = LastErrorOrFailure();
        if (status != ERROR_INVALID_HOOK_HANDLE && WaitForSingleObject(owner.explorer, 0) != WAIT_OBJECT_0)
            return status;
    }
    owner.bootstrap = nullptr;
    return ERROR_SUCCESS;
}

void CloseLocalSession()
{
    auto& owner = g_controller;
    if (owner.shared)
        UnmapViewOfFile(owner.shared);
    for (HANDLE handle : { owner.stop, owner.progress, owner.notify, owner.mapping, owner.explorer }) {
        if (handle)
            CloseHandle(handle);
    }
    owner = {};
}

DWORD WaitForState(SharedSession& session, Phase target)
{
    const auto since = GetTickCount64();
    const HANDLE events[]{ g_controller.progress, g_controller.explorer };
    for (;;) {
        const auto current = Read(session.phase);
        if (current == Released)
            return target == Released ? ERROR_SUCCESS : static_cast<DWORD>(Read(session.status));
        if (current == ReleaseFailed)
            return static_cast<DWORD>(Read(session.status));
        if (current == target)
            return ERROR_SUCCESS;
        const auto elapsed = GetTickCount64() - since;
        if (elapsed >= TimeoutMs)
            return WAIT_TIMEOUT;
        const auto outcome = WaitForMultipleObjects(ARRAYSIZE(events), events, FALSE, TimeoutMs - static_cast<DWORD>(elapsed));
        if (outcome == WAIT_OBJECT_0 + 1)
            return target == Released ? ERROR_SUCCESS : ERROR_PROCESS_ABORTED;
        if (outcome != WAIT_OBJECT_0)
            return outcome == WAIT_TIMEOUT ? WAIT_TIMEOUT : LastErrorOrFailure();
    }
}

DWORD FindExplorer(HWND& tray, HANDLE& process, DWORD& thread, DWORD& processId, DWORD& sessionId)
{
    DWORD desktopId = 0;
    if (!GetWindowThreadProcessId(GetShellWindow(), &desktopId) || !desktopId)
        return ERROR_NOT_READY;
    tray = FindWindowW(L"Shell_TrayWnd", nullptr);
    thread = GetWindowThreadProcessId(tray, &processId);
    if (!thread || processId != desktopId || !ProcessIdToSessionId(processId, &sessionId))
        return ERROR_NOT_READY;
    process = OpenProcess(PROCESS_DUP_HANDLE | PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, FALSE, processId);
    if (!process)
        return LastErrorOrFailure();
    if (!IsExpectedExplorer(process) || !VerifyPeer(process, processId, sessionId))
        return ERROR_ACCESS_DENIED;
    return ERROR_SUCCESS;
}

} // namespace

BOOL WINAPI DllMain(HINSTANCE module, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
        g_module = module;
    return TRUE;
}

extern "C" __declspec(dllexport) DWORD WINAPI TWStartGetSupportStatus()
{
    return ControllerSupportStatus() == ERROR_SUCCESS ? ERROR_SUCCESS : ERROR_NOT_SUPPORTED;
}

extern "C" __declspec(dllexport) DWORD WINAPI TWStartPrepare(HANDLE* notifyEvent, HANDLE* explorerExitEvent)
{
    if (!notifyEvent || !explorerExitEvent)
        return ERROR_INVALID_PARAMETER;
    *notifyEvent = nullptr;
    *explorerExitEvent = nullptr;

    const ControllerLock lock;
    if (g_controller.shared)
        return ERROR_BUSY;
    const DWORD support = ControllerSupportStatus();
    if (support)
        return support;

    auto& owner = g_controller;
    DWORD thread = 0, processId = 0, sessionId = 0;
    const auto identified = FindExplorer(owner.tray, owner.explorer, thread, processId, sessionId);
    if (identified) {
        CloseLocalSession();
        return identified;
    }

    owner.stop = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    owner.progress = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    owner.notify = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    owner.mapping = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0, sizeof(SharedSession), nullptr);
    if (owner.mapping)
        owner.shared = static_cast<SharedSession*>(MapViewOfFile(owner.mapping, FILE_MAP_WRITE, 0, 0, sizeof(SharedSession)));
    if (!owner.stop || !owner.progress || !owner.notify || !owner.shared) {
        const auto error = LastErrorOrFailure();
        CloseLocalSession();
        return error;
    }
    auto& shared = *owner.shared;
    shared.protocol = Protocol;
    shared.explorerId = processId;
    shared.ownerId = GetCurrentProcessId();
    shared.sessionId = sessionId;
    if (!SystemFunction036(&shared.nonce, sizeof(shared.nonce)) || !shared.nonce) {
        CloseLocalSession();
        return ERROR_GEN_FAILURE;
    }

    // The mapping and signals are unnamed kernel capabilities. The only
    // receiver is the taskbar thread's already verified Explorer process.
    const HANDLE self = GetCurrentProcess();
    constexpr DWORD EventSender = EVENT_MODIFY_STATE;
    if (!DuplicateHandle(self, owner.mapping, owner.explorer, &shared.mapping, FILE_MAP_WRITE, FALSE, 0) ||
        !DuplicateHandle(self, owner.notify, owner.explorer, &shared.notify, EventSender, FALSE, 0) ||
        !DuplicateHandle(self, owner.progress, owner.explorer, &shared.progress, EventSender, FALSE, 0) ||
        !DuplicateHandle(self, owner.stop, owner.explorer, &shared.stop, SYNCHRONIZE, FALSE, 0) ||
        !DuplicateHandle(self, self, owner.explorer, &shared.owner, SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, FALSE, 0))
        return LastErrorOrFailure();

    const UINT message = RegisterWindowMessageW(MessageName);
    if (!message)
        return LastErrorOrFailure();
    owner.bootstrap = SetWindowsHookExW(WH_GETMESSAGE, BootstrapExplorer, g_module, thread);
    if (!owner.bootstrap)
        return LastErrorOrFailure();
    if (!PostMessageW(owner.tray, message, reinterpret_cast<WPARAM>(shared.mapping), static_cast<LPARAM>(shared.nonce)))
        return LastErrorOrFailure();

    const auto prepared = WaitForState(shared, Prepared);
    if (prepared)
        return prepared;
    const auto unhooked = ReleaseBootstrapHook(owner);
    if (unhooked)
        return unhooked;
    if (!DuplicateHandle(self, owner.explorer, self, explorerExitEvent, SYNCHRONIZE, FALSE, 0))
        return LastErrorOrFailure();
    if (!DuplicateHandle(self, owner.notify, self, notifyEvent, SYNCHRONIZE, FALSE, 0)) {
        const auto error = LastErrorOrFailure();
        CloseHandle(*explorerExitEvent);
        *explorerExitEvent = nullptr;
        return error;
    }
    return ERROR_SUCCESS;
}

extern "C" __declspec(dllexport) DWORD WINAPI TWStartEnable()
{
    const ControllerLock lock;
    auto& owner = g_controller;
    if (!owner.shared || Read(owner.shared->phase) != Prepared || Read(owner.shared->stopRequested) ||
        WaitForSingleObject(owner.explorer, 0) != WAIT_TIMEOUT)
        return ERROR_INVALID_STATE;
    InterlockedExchange(&owner.shared->enabled, TRUE);
    return ERROR_SUCCESS;
}

extern "C" __declspec(dllexport) BOOL WINAPI TWStartTakeRequest(StartRequest* request)
{
    const ControllerLock lock;
    return request && g_controller.shared && TakeStartRequest(*g_controller.shared, *request);
}

extern "C" __declspec(dllexport) DWORD WINAPI TWStartStop(StartRequest* pending, DWORD capacity, DWORD* pendingCount)
{
    if (!pending || capacity < RequestCapacity || !pendingCount)
        return ERROR_INVALID_PARAMETER;
    *pendingCount = 0;
    const ControllerLock lock;
    auto& owner = g_controller;
    if (!owner.shared)
        return ERROR_SUCCESS;

    auto& shared = *owner.shared;
    InterlockedExchange(&shared.enabled, FALSE);
    InterlockedExchange(&shared.stopRequested, TRUE);
    InterlockedCompareExchange(&shared.phase, Releasing, ReleaseFailed);
    if (!SetEvent(owner.stop))
        return LastErrorOrFailure();

    const auto unhooked = ReleaseBootstrapHook(owner);
    if (unhooked)
        return unhooked;

    if (InterlockedCompareExchange(&shared.handoff, Canceled, Waiting) == Waiting) {
        for (HANDLE handle : { shared.owner, shared.stop, shared.progress, shared.notify, shared.mapping })
            RevokeRemoteHandle(owner.explorer, handle);
        InterlockedExchange(&shared.phase, Released);
    }

    const auto released = WaitForState(shared, Released);
    if (released)
        return released;
    while (*pendingCount < capacity && TakeStartRequest(shared, pending[*pendingCount]))
        ++*pendingCount;
    CloseLocalSession();
    return ERROR_SUCCESS;
}
