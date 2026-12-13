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
constexpr BYTE Windows11Arm64_26100_9711_Prologue[] = {
    0x7f, 0x23, 0x03, 0xd5, 0xfd, 0x7b, 0xbc, 0xa9,
    0xf3, 0x53, 0x01, 0xa9, 0xf5, 0x5b, 0x02, 0xa9,
    0xf7, 0x1b, 0x00, 0xf9
};
constexpr BYTE Windows11Arm64_22621_3880_Prologue[] = {
    0x7f, 0x23, 0x03, 0xd5, 0xfd, 0x7b, 0xbd, 0xa9,
    0xf3, 0x53, 0x01, 0xa9, 0xf5, 0x5b, 0x02, 0xa9,
    0xfd, 0x03, 0x00, 0x91
};
constexpr BYTE Windows11Arm64_19045_7943_Prologue[] = {
    0xfd, 0x7b, 0xbd, 0xa9, 0xf3, 0x53, 0x01, 0xa9,
    0xf5, 0x5b, 0x02, 0xa9, 0xfd, 0x03, 0x00, 0x91,
    0x88, 0xbf, 0xfd, 0x97
};
constexpr BYTE Windows11Arm64_22000_3260_Prologue[] = {
    0x7f, 0x23, 0x03, 0xd5, 0xfd, 0x7b, 0xbc, 0xa9,
    0xf3, 0x53, 0x01, 0xa9, 0xf5, 0x5b, 0x02, 0xa9,
    0xf9, 0x6b, 0x03, 0xa9
};

constexpr BYTE Windows10Arm64_19041_610_Prologue[] = {
    0xfd, 0x7b, 0xbd, 0xa9, 0xf3, 0x53, 0x01, 0xa9, 0xf5, 0x5b,
    0x02, 0xa9, 0xfd, 0x03, 0x00, 0x91, 0x38, 0x1d, 0xfe, 0x97
};
constexpr BYTE Windows10Arm64_19041_662_Prologue[] = {
    0xfd, 0x7b, 0xbd, 0xa9, 0xf3, 0x53, 0x01, 0xa9, 0xf5, 0x5b,
    0x02, 0xa9, 0xfd, 0x03, 0x00, 0x91, 0x40, 0x1a, 0xfe, 0x97
};
constexpr BYTE Windows10Arm64_19041_1081_Prologue[] = {
    0xfd, 0x7b, 0xbd, 0xa9, 0xf3, 0x53, 0x01, 0xa9, 0xf5, 0x5b,
    0x02, 0xa9, 0xfd, 0x03, 0x00, 0x91, 0x80, 0x33, 0xfe, 0x97
};
constexpr BYTE Windows10Arm64_19041_1320_Prologue[] = {
    0xfd, 0x7b, 0xbd, 0xa9, 0xf3, 0x53, 0x01, 0xa9, 0xf5, 0x5b,
    0x02, 0xa9, 0xfd, 0x03, 0x00, 0x91, 0x44, 0x35, 0xfe, 0x97
};
constexpr BYTE Windows10Arm64_18362_1256_Prologue[] = {
    0xfd, 0x7b, 0xbd, 0xa9, 0xf3, 0x53, 0x01, 0xa9, 0xf5, 0x5b,
    0x02, 0xa9, 0xfd, 0x03, 0x00, 0x91, 0x20, 0x9a, 0xff, 0x97
};
constexpr BYTE Windows10Arm64_18363_2274_Prologue[] = {
    0xfd, 0x7b, 0xbd, 0xa9, 0xf3, 0x53, 0x01, 0xa9, 0xf5, 0x5b,
    0x02, 0xa9, 0xfd, 0x03, 0x00, 0x91, 0x50, 0xd8, 0xfd, 0x97
};
constexpr BYTE Windows10Arm64_19041_1415_Prologue[] = {
    0xfd, 0x7b, 0xbd, 0xa9, 0xf3, 0x53, 0x01, 0xa9, 0xf5, 0x5b,
    0x02, 0xa9, 0xfd, 0x03, 0x00, 0x91, 0x6c, 0x14, 0xfe, 0x97
};
constexpr BYTE Windows10Arm64_19042_2965_Prologue[] = {
    0xfd, 0x7b, 0xbd, 0xa9, 0xf3, 0x53, 0x01, 0xa9, 0xf5, 0x5b,
    0x02, 0xa9, 0xfd, 0x03, 0x00, 0x91, 0x20, 0x4d, 0xfd, 0x97
};

struct TargetProfile {
    WORD machine;
    DWORD showStartRva;
    DWORD imageSize;
    DWORD timestamp;
    GUID pdb;
    const BYTE* prologue;
    size_t prologueLength;
};

// Keep this table limited to builds at or above the app's minimum OS (18362).
// Older ARM64 fingerprints were research-only and must not be counted as support.
constexpr TargetProfile ObservedTargets[] = {
    { IMAGE_FILE_MACHINE_AMD64, 0x141af0, 0x9d3000, 0x59290a19,
        { 0x0c0264b1, 0xdc91, 0x4a0a, { 0xcf, 0x98, 0xda, 0x9b, 0xd6, 0xf2, 0x02, 0x29 } },
        Windows11Prologue, sizeof(Windows11Prologue) },
    { IMAGE_FILE_MACHINE_AMD64, 0xe9b0, 0x6b5000, 0x4604d69a,
        { 0xf394a3c1, 0x6bdd, 0x9ede, { 0x12, 0x7a, 0xc2, 0x1d, 0x6c, 0x77, 0x91, 0x16 } },
        Windows10Prologue, sizeof(Windows10Prologue) },
    // Windows 11 ARM64 24H2 (26100.10248); same ShowStartView prologue as
    // 26100.9711, but a separate PE/PDB fingerprint.
    { IMAGE_FILE_MACHINE_ARM64, 0x13fd10, 0x14f2000, 0x205f0e22,
        { 0x44a4f38f, 0x318e, 0x6330, { 0xca, 0x3f, 0x48, 0x9f, 0x45, 0x3c, 0x53, 0xf1 } },
        Windows11Arm64_26100_9711_Prologue, sizeof(Windows11Arm64_26100_9711_Prologue) },
    { IMAGE_FILE_MACHINE_ARM64, 0x34dd80, 0x146a000, 0x39a97d1f,
        { 0x06d62d08, 0x667c, 0xa301, { 0x2f, 0xf8, 0xdc, 0x46, 0x2a, 0xc5, 0x5b, 0xd4 } },
        Windows11Arm64_26100_9711_Prologue, sizeof(Windows11Arm64_26100_9711_Prologue) },
    { IMAGE_FILE_MACHINE_ARM64, 0x92780, 0x168a000, 0x11032524,
        { 0x2687e225, 0xfaf7, 0x0c26, { 0x30, 0x73, 0xaa, 0xba, 0x4b, 0xc0, 0x15, 0x8b } },
        Windows11Arm64_22621_3880_Prologue, sizeof(Windows11Arm64_22621_3880_Prologue) },
    // Windows 10 ARM64 22H2 (19045.7943).
    { IMAGE_FILE_MACHINE_ARM64, 0x92a40, 0x7d3000, 0x8330bcb2,
        { 0xa484b848, 0xdd77, 0x6b9c, { 0x83, 0x54, 0x0a, 0x3a, 0xb6, 0xd9, 0xe2, 0x13 } },
        Windows11Arm64_19045_7943_Prologue, sizeof(Windows11Arm64_19045_7943_Prologue) },
    // Windows 11 ARM64 21H2 (22000.3260).
    { IMAGE_FILE_MACHINE_ARM64, 0x6a5a0, 0x11ae000, 0xb3dd852c,
        { 0x977dc885, 0xa461, 0xc4e8, { 0x05, 0xa8, 0x6d, 0x1a, 0x62, 0xf6, 0x7c, 0xdb } },
        Windows11Arm64_22000_3260_Prologue, sizeof(Windows11Arm64_22000_3260_Prologue) },
    // Windows 11 ARM64 22H2 latest (22621.6060); same prologue as 22621.3880.
    { IMAGE_FILE_MACHINE_ARM64, 0xa5820, 0x1706000, 0x3245b1c0,
        { 0xf1b90329, 0xbf77, 0x9df7, { 0x71, 0xc9, 0x9c, 0xbf, 0xe7, 0x3a, 0x84, 0x48 } },
        Windows11Arm64_22621_3880_Prologue, sizeof(Windows11Arm64_22621_3880_Prologue) },
    // Windows 11 ARM64 23H2 (22631.7714); same prologue as 22621.3880.
    { IMAGE_FILE_MACHINE_ARM64, 0xa5aa0, 0x1708000, 0x225f369a,
        { 0x53556c28, 0x78f7, 0x6590, { 0x4d, 0xc3, 0x54, 0x9d, 0x42, 0xd3, 0x65, 0x6f } },
        Windows11Arm64_22621_3880_Prologue, sizeof(Windows11Arm64_22621_3880_Prologue) },
    // Windows 11 ARM64 25H2 (26100.10068); same prologue as 26100.9711.
    { IMAGE_FILE_MACHINE_ARM64, 0x13fd10, 0x14f3000, 0x8d42ff75,
        { 0xe6c6806b, 0xb85d, 0xd9cd, { 0x96, 0x3b, 0x0e, 0x16, 0x5c, 0x28, 0xbe, 0xd2 } },
        Windows11Arm64_26100_9711_Prologue, sizeof(Windows11Arm64_26100_9711_Prologue) },
    // Windows 11 ARM64 26H1 (28000.3779); same prologue as 26100.9711.
    { IMAGE_FILE_MACHINE_ARM64, 0x475ea0, 0x1527000, 0xc901fbf6,
        { 0x94bbde88, 0xf420, 0xd404, { 0x3d, 0xea, 0xe5, 0x4a, 0xd2, 0x9c, 0x4b, 0x55 } },
        Windows11Arm64_26100_9711_Prologue, sizeof(Windows11Arm64_26100_9711_Prologue) },
    // Windows ARM64 22621.1105
    { IMAGE_FILE_MACHINE_ARM64, 0x1b110, 0x137f000, 0xbd5d5db1,
        { 0x68b56aed, 0x5578, 0xd0ae, { 0x2b, 0x89, 0x4e, 0xea, 0x20, 0xec, 0x0f, 0x41 } },
        Windows11Arm64_22621_3880_Prologue, sizeof(Windows11Arm64_22621_3880_Prologue) },
    // Windows ARM64 22621.2215
    { IMAGE_FILE_MACHINE_ARM64, 0x94ed0, 0x14e8000, 0x71564dbc,
        { 0xda4ad047, 0x7331, 0xb4e9, { 0x2b, 0xa5, 0x64, 0x7f, 0x5d, 0x7c, 0x27, 0x69 } },
        Windows11Arm64_22621_3880_Prologue, sizeof(Windows11Arm64_22621_3880_Prologue) },
    // Windows ARM64 26100.3912
    { IMAGE_FILE_MACHINE_ARM64, 0x3284b0, 0x130e000, 0x86c3ffbe,
        { 0x25ba2970, 0xf2eb, 0xbff4, { 0xbe, 0x6a, 0x1f, 0xf9, 0xbe, 0x9d, 0x81, 0xce } },
        Windows11Arm64_22621_3880_Prologue, sizeof(Windows11Arm64_22621_3880_Prologue) },
    // Windows ARM64 26100.4061
    { IMAGE_FILE_MACHINE_ARM64, 0x328580, 0x130e000, 0x9b09a720,
        { 0x80668f3e, 0x00d6, 0xe7b5, { 0x8b, 0x1b, 0xc2, 0xcb, 0x23, 0x6e, 0x85, 0xc4 } },
        Windows11Arm64_22621_3880_Prologue, sizeof(Windows11Arm64_22621_3880_Prologue) },
    // Windows ARM64 26100.7171
    { IMAGE_FILE_MACHINE_ARM64, 0x337b80, 0x1372000, 0x22541b63,
        { 0x97417242, 0x8cac, 0x02ad, { 0x05, 0x6c, 0x5d, 0x30, 0x5b, 0x89, 0x15, 0x26 } },
        Windows11Arm64_22621_3880_Prologue, sizeof(Windows11Arm64_22621_3880_Prologue) },
    // Windows ARM64 26100.8875
    { IMAGE_FILE_MACHINE_ARM64, 0x345310, 0x143e000, 0x25d0fbea,
        { 0x56994420, 0x5af1, 0xefda, { 0x35, 0x7e, 0x25, 0x61, 0x43, 0x01, 0xe6, 0x95 } },
        Windows11Arm64_26100_9711_Prologue, sizeof(Windows11Arm64_26100_9711_Prologue) },
    // Windows ARM64 28000.2269
    { IMAGE_FILE_MACHINE_ARM64, 0x13b670, 0x13da000, 0xe32349a8,
        { 0xdc0853c1, 0x5577, 0x6995, { 0xf3, 0x54, 0xa9, 0x25, 0xc5, 0x0d, 0x6b, 0xbe } },
        Windows11Arm64_26100_9711_Prologue, sizeof(Windows11Arm64_26100_9711_Prologue) },

    // Windows ARM64 10.0.19041.610
    { IMAGE_FILE_MACHINE_ARM64, 0x79b60, 0x6fc000, 0x18a16668,
        { 0x2deda03a, 0xe628, 0xa4cd, { 0xfb, 0xb7, 0xe0, 0x48, 0x2b, 0x6c, 0x46, 0xba } },
        Windows10Arm64_19041_610_Prologue, sizeof(Windows10Arm64_19041_610_Prologue) },
    // Windows ARM64 10.0.19041.662
    { IMAGE_FILE_MACHINE_ARM64, 0x7a870, 0x701000, 0x44394a64,
        { 0x13b7e662, 0x151e, 0x4b26, { 0x5e, 0x91, 0xb0, 0x05, 0x23, 0x40, 0x68, 0x0f } },
        Windows10Arm64_19041_662_Prologue, sizeof(Windows10Arm64_19041_662_Prologue) },
    // Windows ARM64 10.0.19041.1081
    { IMAGE_FILE_MACHINE_ARM64, 0x74370, 0x724000, 0x9f719f21,
        { 0x173ac3f2, 0xf4d6, 0xcbed, { 0xfa, 0xf9, 0x8f, 0xdf, 0x00, 0x73, 0x9d, 0xa1 } },
        Windows10Arm64_19041_1081_Prologue, sizeof(Windows10Arm64_19041_1081_Prologue) },
    // Windows ARM64 10.0.19041.1320
    { IMAGE_FILE_MACHINE_ARM64, 0x73c60, 0x73f000, 0x5849e7b9,
        { 0xe69973ef, 0x3247, 0x1c00, { 0x34, 0x99, 0x7d, 0xb4, 0xf4, 0x13, 0xc3, 0xe1 } },
        Windows10Arm64_19041_1320_Prologue, sizeof(Windows10Arm64_19041_1320_Prologue) },
    // Windows ARM64 10.0.26100.6584
    { IMAGE_FILE_MACHINE_ARM64, 0x32c350, 0x1346000, 0x33292a03,
        { 0xa2c0c320, 0xfe26, 0x6d12, { 0xdc, 0xf1, 0x70, 0x5e, 0x5a, 0xdb, 0xb3, 0xf4 } },
        Windows11Arm64_22621_3880_Prologue, sizeof(Windows11Arm64_22621_3880_Prologue) },
    // Windows ARM64 10.0.26100.8655
    { IMAGE_FILE_MACHINE_ARM64, 0x344b20, 0x13c6000, 0x07e9e85b,
        { 0x2ec73b39, 0x597c, 0xd36b, { 0xa1, 0xd4, 0x10, 0x76, 0x67, 0xab, 0x06, 0x5f } },
        Windows11Arm64_26100_9711_Prologue, sizeof(Windows11Arm64_26100_9711_Prologue) },
    // Windows 10 ARM64 1903 (18362.1256).
    { IMAGE_FILE_MACHINE_ARM64, 0x1a7c0, 0x69d000, 0x7b9814f8,
        { 0x3a234f33, 0x8d1b, 0x6330, { 0xdb, 0x60, 0x69, 0xa0, 0x3e, 0xfc, 0x4e, 0x11 } },
        Windows10Arm64_18362_1256_Prologue, sizeof(Windows10Arm64_18362_1256_Prologue) },
    // Windows 10 ARM64 1909 (18363.2274).
    { IMAGE_FILE_MACHINE_ARM64, 0x8af00, 0x6d5000, 0xc68b2c9b,
        { 0x8d3a0e32, 0x2c11, 0x1fb9, { 0x3f, 0x3d, 0xee, 0x2e, 0x96, 0x48, 0x6c, 0x11 } },
        Windows10Arm64_18363_2274_Prologue, sizeof(Windows10Arm64_18363_2274_Prologue) },
    // Windows 10 ARM64 2004 (19041.1415).
    { IMAGE_FILE_MACHINE_ARM64, 0x7bfc0, 0x73e000, 0xe81b7c5a,
        { 0xa390651e, 0x2402, 0x2b74, { 0x2a, 0x76, 0xa2, 0x9a, 0x81, 0x53, 0xef, 0xab } },
        Windows10Arm64_19041_1415_Prologue, sizeof(Windows10Arm64_19041_1415_Prologue) },
    // Windows 10 ARM64 20H2 (19042.2965).
    { IMAGE_FILE_MACHINE_ARM64, 0xadeb0, 0x73c000, 0xe29acc7f,
        { 0xbf763a09, 0xb9bf, 0x41d5, { 0x8d, 0x9c, 0x60, 0x41, 0x0e, 0x52, 0x8f, 0xd2 } },
        Windows10Arm64_19042_2965_Prologue, sizeof(Windows10Arm64_19042_2965_Prologue) },
    // Windows 10 ARM64 21H2 (19044.6693); same prologue as 19045.7943.
    { IMAGE_FILE_MACHINE_ARM64, 0x92a40, 0x7d3000, 0x6dc21f66,
        { 0xdd5ef888, 0x61e2, 0x92f4, { 0xee, 0x84, 0x8b, 0x7a, 0xd3, 0x99, 0x85, 0xda } },
        Windows11Arm64_19045_7943_Prologue, sizeof(Windows11Arm64_19045_7943_Prologue) },
    // Windows 11 ARM64 24H2 (26100.6725); same prologue as 22621.3880.
    { IMAGE_FILE_MACHINE_ARM64, 0x332130, 0x135c000, 0x17d6e21d,
        { 0xea9c64ac, 0x890e, 0x17f2, { 0x60, 0x8d, 0xb2, 0xd6, 0x27, 0x62, 0x05, 0xe4 } },
        Windows11Arm64_22621_3880_Prologue, sizeof(Windows11Arm64_22621_3880_Prologue) },
};

constexpr wchar_t SystemLauncherPath[] = L"System32\\twinui.pcshell.dll";
constexpr wchar_t MessageName[] = L"TileWall.StartInterception.Bootstrap.6";
constexpr DWORD Protocol = 0x36535754;
constexpr DWORD RequestCapacity = 1024;
// The taskbar Start button uses invocation method 11.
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
    if (header->Signature != IMAGE_NT_SIGNATURE ||
        header->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC ||
        header->OptionalHeader.NumberOfRvaAndSizes <= IMAGE_DIRECTORY_ENTRY_DEBUG)
        return nullptr;

    for (const auto& target : ObservedTargets) {
        if (header->FileHeader.Machine != target.machine || header->FileHeader.TimeDateStamp != target.timestamp ||
            header->OptionalHeader.SizeOfImage != target.imageSize ||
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
    if (!IsExpectedOwner(GetCurrentProcess()))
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
                }
#ifdef DETOURS_ARM64
                else if (context.Pc >= base && context.Pc < end) {
#else
                else if (context.Rip >= base && context.Rip < end) {
#endif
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
