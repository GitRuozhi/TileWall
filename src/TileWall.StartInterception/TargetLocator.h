#pragma once
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <vector>

namespace tilewall::start_interception {

struct LocatorResult {
    DWORD rva = 0;
    size_t matchCount = 0;
    const char* familyName = nullptr;
    WORD machine = 0;
};

namespace detail {

struct SectionView {
    DWORD virtualAddress;
    DWORD virtualSize;
    DWORD rawOffset;
    DWORD rawSize;
    DWORD characteristics;
    char name[9];
};

struct ImageView {
    const BYTE* base = nullptr;
    size_t totalSize = 0;
    bool isMapped = false;
    WORD machine = 0;
    DWORD sizeOfImage = 0;
    ULONGLONG preferredImageBase = 0;
    IMAGE_DATA_DIRECTORY loadConfigDir{};
    std::vector<SectionView> sections;

    const BYTE* PtrAtRva(DWORD rva, size_t length) const
    {
        if (rva == 0 || length == 0)
            return nullptr;
        if (isMapped) {
            if (rva >= sizeOfImage || length > sizeOfImage - rva)
                return nullptr;
            if (totalSize != 0 && (rva >= totalSize || length > totalSize - rva))
                return nullptr;
            return base + rva;
        }
        for (const auto& s : sections) {
            const DWORD span = (std::min)(s.virtualSize, s.rawSize);
            if (rva >= s.virtualAddress && rva - s.virtualAddress < span) {
                const DWORD delta = rva - s.virtualAddress;
                if (length > span - delta)
                    return nullptr;
                const size_t fileOffset = static_cast<size_t>(s.rawOffset) + delta;
                if (fileOffset >= totalSize || length > totalSize - fileOffset)
                    return nullptr;
                return base + fileOffset;
            }
        }
        return nullptr;
    }

    bool IsExecutableRva(DWORD rva) const
    {
        for (const auto& s : sections) {
            if ((s.characteristics & IMAGE_SCN_MEM_EXECUTE) != 0 &&
                rva >= s.virtualAddress && rva - s.virtualAddress < s.virtualSize) {
                return true;
            }
        }
        return false;
    }

    bool TryPointerToRva(ULONGLONG value, DWORD& rvaOut) const
    {
        if (isMapped) {
            const auto mappedBase = static_cast<ULONGLONG>(reinterpret_cast<ULONG_PTR>(base));
            if (value >= mappedBase && value - mappedBase < sizeOfImage) {
                rvaOut = static_cast<DWORD>(value - mappedBase);
                return true;
            }
        }
        if (value >= preferredImageBase && value - preferredImageBase < sizeOfImage) {
            rvaOut = static_cast<DWORD>(value - preferredImageBase);
            return true;
        }
        return false;
    }
};

inline bool ParseImage(const BYTE* base, size_t limitSize, bool isMapped, ImageView& view)
{
    if (!base)
        return false;
    size_t headerLimit = limitSize;
    if (isMapped) {
        MEMORY_BASIC_INFORMATION mbi{};
        if (!VirtualQuery(base, &mbi, sizeof(mbi)) || mbi.RegionSize < sizeof(IMAGE_DOS_HEADER))
            return false;
        headerLimit = mbi.RegionSize;
    }
    if (headerLimit < sizeof(IMAGE_DOS_HEADER))
        return false;

    const auto dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew < 0 ||
        static_cast<size_t>(dos->e_lfanew) > headerLimit - sizeof(IMAGE_NT_HEADERS64))
        return false;

    const auto nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(base + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE ||
        nt->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC)
        return false;

    const WORD numSections = nt->FileHeader.NumberOfSections;
    if (numSections == 0 || numSections > 96)
        return false;

    const size_t sectionTableOffset = static_cast<size_t>(dos->e_lfanew) +
        offsetof(IMAGE_NT_HEADERS64, OptionalHeader) + nt->FileHeader.SizeOfOptionalHeader;
    if (sectionTableOffset > headerLimit ||
        static_cast<size_t>(numSections) * sizeof(IMAGE_SECTION_HEADER) > headerLimit - sectionTableOffset)
        return false;

    view.base = base;
    view.totalSize = isMapped ? 0 : limitSize;
    view.isMapped = isMapped;
    view.machine = nt->FileHeader.Machine;
    view.sizeOfImage = nt->OptionalHeader.SizeOfImage;
    view.preferredImageBase = nt->OptionalHeader.ImageBase;
    if (nt->OptionalHeader.NumberOfRvaAndSizes > IMAGE_DIRECTORY_ENTRY_LOAD_CONFIG) {
        view.loadConfigDir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_LOAD_CONFIG];
    }

    const auto secHeaders = reinterpret_cast<const IMAGE_SECTION_HEADER*>(base + sectionTableOffset);
    view.sections.clear();
    view.sections.reserve(numSections);
    for (WORD i = 0; i < numSections; ++i) {
        SectionView sv{};
        sv.virtualAddress = secHeaders[i].VirtualAddress;
        sv.virtualSize = secHeaders[i].Misc.VirtualSize ? secHeaders[i].Misc.VirtualSize : secHeaders[i].SizeOfRawData;
        sv.rawOffset = secHeaders[i].PointerToRawData;
        sv.rawSize = secHeaders[i].SizeOfRawData;
        sv.characteristics = secHeaders[i].Characteristics;
        std::memcpy(sv.name, secHeaders[i].Name, 8);
        sv.name[8] = '\0';
        view.sections.push_back(sv);
    }
    return true;
}

struct X64FamilyPattern {
    const char* name;
    const BYTE* bytes;
    const BYTE* mask;
    size_t length;
    int memberDispOffset; // >= 0: verify 8-byte aligned disp32 in [0x80, 0x300]
};

struct Arm64WordRule {
    uint32_t value;
    uint32_t mask;
};

struct Arm64FamilyPattern {
    const char* name;
    const Arm64WordRule* words;
    size_t count;
    int literalLdrIndex; // >= 0: verify ldr w0, [pc, #imm] loads 0x80070490 (E_NOT_FOUND)
    int memberLdrIndex;  // >= 0: verify ldr x8, [xN, #imm] offset is in [0x80, 0x300]
};

// x64 implementation families for XamlLauncher::ShowStartView(int method, int flags).
// Volatile RIP-relative disp32 offsets and `this` member disp32 (range-checked to
// 8-byte aligned [0x80, 0x300]) are masked; prologue, stack frame, register moves,
// E_NOT_FOUND (0x80070490), and flags bit checks stay fixed.

// 1. Windows 10 18362-19045 & Windows 11 21H2 (22000) x64
constexpr BYTE X64Win10And22000Bytes[] = {
    0x48, 0x89, 0x5c, 0x24, 0x20, 0x55, 0x56, 0x57, 0x48, 0x81, 0xec, 0x70, 0x01, 0x00, 0x00,
    0x48, 0x8b, 0x05, 0x00, 0x00, 0x00, 0x00, 0x48, 0x33, 0xc4, 0x48, 0x89, 0x84, 0x24, 0x60, 0x01, 0x00, 0x00,
    0x48, 0x83, 0xb9, 0x00, 0x00, 0x00, 0x00, 0x00, 0x41, 0x8b, 0xe8, 0x8b, 0xf2, 0x48, 0x8b, 0xd9
};
constexpr BYTE X64Win10And22000Mask[] = {
    0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff,
    0xff, 0xff, 0xff, 0x00, 0x00, 0x00, 0x00, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff,
    0xff, 0xff, 0xff, 0x00, 0x00, 0x00, 0x00, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff
};

// 2. Windows 11 22H2/23H2 (22621/22631) x64
constexpr BYTE X64Win11_22621Bytes[] = {
    0x48, 0x89, 0x5c, 0x24, 0x20, 0x55, 0x56, 0x57, 0x48, 0x81, 0xec, 0x80, 0x01, 0x00, 0x00,
    0x48, 0x8b, 0x05, 0x00, 0x00, 0x00, 0x00, 0x48, 0x33, 0xc4, 0x48, 0x89, 0x84, 0x24, 0x70, 0x01, 0x00, 0x00,
    0x48, 0x83, 0xb9, 0x00, 0x00, 0x00, 0x00, 0x00, 0x41, 0x8b, 0xf0, 0x8b, 0xda, 0x48, 0x8b, 0xe9,
    0x75, 0x0a, 0xb8, 0x90, 0x04, 0x07, 0x80, 0xe9, 0x00, 0x00, 0x00, 0x00, 0x40, 0xf6, 0xc6, 0x08
};
constexpr BYTE X64Win11_22621Mask[] = {
    0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff,
    0xff, 0xff, 0xff, 0x00, 0x00, 0x00, 0x00, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff,
    0xff, 0xff, 0xff, 0x00, 0x00, 0x00, 0x00, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff,
    0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0x00, 0x00, 0x00, 0x00, 0xff, 0xff, 0xff, 0xff
};

// 3. Windows 11 24H2 early (26100.x, e.g. 26100.7171) x64
constexpr BYTE X64Win11_26100EarlyBytes[] = {
    0x48, 0x89, 0x5c, 0x24, 0x20, 0x55, 0x56, 0x57, 0x48, 0x81, 0xec, 0x90, 0x01, 0x00, 0x00,
    0x48, 0x8b, 0x05, 0x00, 0x00, 0x00, 0x00, 0x48, 0x33, 0xc4, 0x48, 0x89, 0x84, 0x24, 0x80, 0x01, 0x00, 0x00,
    0x48, 0x83, 0xb9, 0x00, 0x00, 0x00, 0x00, 0x00, 0x41, 0x8b, 0xe8, 0x8b, 0xda, 0x48, 0x8b, 0xf1,
    0x0f, 0x84, 0x00, 0x00, 0x00, 0x00, 0x40, 0xf6, 0xc5, 0x08, 0x74, 0x00, 0x83, 0x64, 0x24
};
constexpr BYTE X64Win11_26100EarlyMask[] = {
    0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff,
    0xff, 0xff, 0xff, 0x00, 0x00, 0x00, 0x00, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff,
    0xff, 0xff, 0xff, 0x00, 0x00, 0x00, 0x00, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff,
    0xff, 0xff, 0x00, 0x00, 0x00, 0x00, 0xff, 0xff, 0xff, 0xff, 0xff, 0x00, 0xff, 0xff, 0xff
};

// 4. Windows 11 24H2/25H2/26H2 (26100) x64
constexpr BYTE X64Win11_26100Bytes[] = {
    0x48, 0x89, 0x5c, 0x24, 0x20, 0x55, 0x56, 0x57, 0x41, 0x56, 0x41, 0x57, 0x48, 0x8d, 0xac, 0x24, 0x70, 0xff, 0xff, 0xff,
    0x48, 0x81, 0xec, 0x90, 0x01, 0x00, 0x00, 0x48, 0x8b, 0x05, 0x00, 0x00, 0x00, 0x00, 0x48, 0x33, 0xc4, 0x48, 0x89, 0x85, 0x80, 0x00, 0x00, 0x00,
    0x45, 0x8b, 0xf0, 0x8b, 0xf2, 0x48, 0x8b, 0xd9, 0x48, 0x83, 0xb9, 0x00, 0x00, 0x00, 0x00, 0x00,
    0x75, 0x0a, 0xb8, 0x90, 0x04, 0x07, 0x80, 0xe9, 0x00, 0x00, 0x00, 0x00, 0x41, 0xf6, 0xc6, 0x08
};
constexpr BYTE X64Win11_26100Mask[] = {
    0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff,
    0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0x00, 0x00, 0x00, 0x00, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff,
    0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0x00, 0x00, 0x00, 0x00, 0xff,
    0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0x00, 0x00, 0x00, 0x00, 0xff, 0xff, 0xff, 0xff
};

// 5. Windows 11 26H1 (28000) x64
constexpr BYTE X64Win11_28000Bytes[] = {
    0x40, 0x55, 0x53, 0x56, 0x57, 0x41, 0x56, 0x48, 0x8d, 0xac, 0x24, 0x70, 0xff, 0xff, 0xff,
    0x48, 0x81, 0xec, 0x90, 0x01, 0x00, 0x00, 0x48, 0x8b, 0x05, 0x00, 0x00, 0x00, 0x00, 0x48, 0x33, 0xc4, 0x48, 0x89, 0x85, 0x80, 0x00, 0x00, 0x00,
    0x45, 0x8b, 0xf0, 0x8b, 0xfa, 0x48, 0x8b, 0xf1, 0x48, 0x83, 0xb9, 0x00, 0x00, 0x00, 0x00, 0x00,
    0x75, 0x0a, 0xb8, 0x90, 0x04, 0x07, 0x80, 0xe9, 0x00, 0x00, 0x00, 0x00, 0x41, 0xf6, 0xc6, 0x08
};
constexpr BYTE X64Win11_28000Mask[] = {
    0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff,
    0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0x00, 0x00, 0x00, 0x00, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff,
    0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0x00, 0x00, 0x00, 0x00, 0xff,
    0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0x00, 0x00, 0x00, 0x00, 0xff, 0xff, 0xff, 0xff
};

constexpr X64FamilyPattern X64Families[] = {
    { "Win10-Win11-22000-x64", X64Win10And22000Bytes, X64Win10And22000Mask, sizeof(X64Win10And22000Bytes), 36 },
    { "Win11-22621-22631-x64", X64Win11_22621Bytes, X64Win11_22621Mask, sizeof(X64Win11_22621Bytes), 36 },
    { "Win11-26100-early-x64", X64Win11_26100EarlyBytes, X64Win11_26100EarlyMask, sizeof(X64Win11_26100EarlyBytes), 36 },
    { "Win11-26100-x64", X64Win11_26100Bytes, X64Win11_26100Mask, sizeof(X64Win11_26100Bytes), 55 },
    { "Win11-28000-x64", X64Win11_28000Bytes, X64Win11_28000Mask, sizeof(X64Win11_28000Bytes), 50 },
};

// ARM64 implementation families (native ARM64 code ranges only; ARM64EC filtered via CHPE CodeMap).
constexpr Arm64WordRule Arm64Win10Words[] = {
    { 0xa9bd7bfd, 0xffffffff }, // stp x29, x30, [sp, #-0x30]!
    { 0xa90153f3, 0xffffffff }, // stp x19, x20, [sp, #0x10]
    { 0xa9025bf5, 0xffffffff }, // stp x21, x22, [sp, #0x20]
    { 0x910003fd, 0xffffffff }, // mov x29, sp
    { 0x94000000, 0xfc000000 }, // bl (cookie/chkstk)
    { 0xd10603ff, 0xffffffff }, // sub sp, sp, #0x180
    { 0xaa0003f3, 0xffffffff }, // mov x19, x0
    { 0xf9400268, 0xffc003ff }, // ldr x8, [x19, #imm]
    { 0x2a0103f0, 0xfffffff0 }, // mov w20/w21, w1
    { 0x2a0203f6, 0xffffffff }, // mov w22, w2
    { 0xb4000008, 0xfe00001f }, // cbz/cbnz x8, ...
};

constexpr Arm64WordRule Arm64Win11_22000Words[] = {
    { 0xd503237f, 0xffffffff }, // pacibsp
    { 0xa9bc7bfd, 0xffffffff }, // stp x29, x30, [sp, #-0x40]!
    { 0xa90153f3, 0xffffffff }, // stp x19, x20, [sp, #0x10]
    { 0xa9025bf5, 0xffffffff }, // stp x21, x22, [sp, #0x20]
    { 0xa9036bf9, 0xffffffff }, // stp x25, x26, [sp, #0x30]
    { 0x910003fd, 0xffffffff }, // mov x29, sp
    { 0x94000000, 0xfc000000 }, // bl
    { 0xd10603ff, 0xffffffff }, // sub sp, sp, #0x180
    { 0xaa0003f5, 0xffffffff }, // mov x21, x0
    { 0xf94002a8, 0xffc003ff }, // ldr x8, [x21, #imm]
    { 0x2a0103f6, 0xffffffff }, // mov w22, w1
    { 0x2a0203f9, 0xffffffff }, // mov w25, w2
    { 0xb5000068, 0xffffffff }, // cbnz x8, +12
    { 0x18000000, 0xff00001f }, // ldr w0, =0x80070490
    { 0x14000000, 0xfc000000 }, // b epilogue
};

constexpr Arm64WordRule Arm64Win11_22621Words[] = {
    { 0xd503237f, 0xffffffff },
    { 0xa9bd7bfd, 0xffffffff },
    { 0xa90153f3, 0xffffffff },
    { 0xa9025bf5, 0xffffffff },
    { 0x910003fd, 0xffffffff },
    { 0x94000000, 0xfc000000 },
    { 0xd10003ff, 0xffc003ff }, // sub sp, sp, #imm
    { 0xaa0003f4, 0xffffffff }, // mov x20, x0
    { 0xf9400288, 0xffc003ff }, // ldr x8, [x20, #imm]
    { 0x2a0103f0, 0xfffffff0 },
    { 0x2a0203f0, 0xfffffff0 },
    { 0xb5000068, 0xffffffff }, // cbnz x8, +12
    { 0x18000000, 0xff00001f }, // ldr w0, =0x80070490
    { 0x14000000, 0xfc000000 },
    { 0x37180000, 0xfff80000 }, // tbnz w?, #3
};

constexpr Arm64WordRule Arm64Win11_26100bWords[] = {
    { 0xd503237f, 0xffffffff },
    { 0xa9bc7bfd, 0xffffffff },
    { 0xa90153f3, 0xffffffff },
    { 0xa9025bf5, 0xffffffff },
    { 0xf9001bf7, 0xffffffff },
    { 0x910003fd, 0xffffffff },
    { 0x94000000, 0xfc000000 },
    { 0xd10003ff, 0xffc003ff },
    { 0x910003f7, 0xffffffff },
    { 0x92800030, 0xffffffff },
    { 0xaa0003f5, 0xffffffff },
    { 0xf90006f0, 0xffffffff },
    { 0xf94002a8, 0xffc003ff }, // ldr x8, [x21, #imm]
    { 0x2a0103f6, 0xffffffff },
    { 0x2a0203f4, 0xffffffff },
    { 0xaa0003f3, 0xffffffff },
    { 0xb5000068, 0xffffffff }, // cbnz x8, +12
    { 0x18000000, 0xff00001f }, // ldr w0, =0x80070490
    { 0x14000000, 0xfc000000 },
    { 0x37180000, 0xfff80000 }, // tbnz w?, #3
};

constexpr Arm64WordRule Arm64Win11_28000Words[] = {
    { 0xd503237f, 0xffffffff },
    { 0xa9bc7bfd, 0xffffffff },
    { 0xa90153f3, 0xffffffff },
    { 0xa9025bf5, 0xffffffff },
    { 0xf9001bf7, 0xffffffff },
    { 0x910003fd, 0xffffffff },
    { 0x94000000, 0xfc000000 },
    { 0xd10003ff, 0xffc003ff },
    { 0x910003f7, 0xffffffff },
    { 0x92800030, 0xffffffff },
    { 0xf90006f0, 0xffffffff },
    { 0xaa0003f5, 0xffffffff },
    { 0x2a0103f4, 0xffffffff },
    { 0x2a0203f3, 0xffffffff },
    { 0xf94002a8, 0xffc003ff }, // ldr x8, [x21, #imm]
    { 0xb5000068, 0xffffffff }, // cbnz x8, +12
    { 0x18000000, 0xff00001f }, // ldr w0, =0x80070490
    { 0x14000000, 0xfc000000 },
    { 0x37180000, 0xfff80000 }, // tbnz w?, #3
};

constexpr Arm64FamilyPattern Arm64Families[] = {
    { "Win10-18362-19045-arm64", Arm64Win10Words, sizeof(Arm64Win10Words) / sizeof(Arm64WordRule), -1, 7 },
    { "Win11-22000-arm64", Arm64Win11_22000Words, sizeof(Arm64Win11_22000Words) / sizeof(Arm64WordRule), 13, 9 },
    { "Win11-22621-26100a-arm64", Arm64Win11_22621Words, sizeof(Arm64Win11_22621Words) / sizeof(Arm64WordRule), 12, 8 },
    { "Win11-26100b-arm64", Arm64Win11_26100bWords, sizeof(Arm64Win11_26100bWords) / sizeof(Arm64WordRule), 17, 12 },
    { "Win11-28000-arm64", Arm64Win11_28000Words, sizeof(Arm64Win11_28000Words) / sizeof(Arm64WordRule), 16, 14 },
};

inline bool IsPlausibleLauncherMemberOffset(uint32_t offset)
{
    return offset >= 0x80u && offset <= 0x300u && (offset & 7u) == 0u;
}

struct CodeRange {
    DWORD start;
    DWORD end;
};

inline bool ReadArm64NativeRanges(const ImageView& view, std::vector<CodeRange>& ranges)
{
    ranges.clear();
    if (view.machine != IMAGE_FILE_MACHINE_ARM64)
        return false;
    if (view.loadConfigDir.VirtualAddress == 0 || view.loadConfigDir.Size < 0xD0)
        return false;
    const BYTE* lc = view.PtrAtRva(view.loadConfigDir.VirtualAddress, 0xD0);
    if (!lc)
        return false;
    DWORD lcSize = 0;
    std::memcpy(&lcSize, lc, sizeof(lcSize));
    if (lcSize < 0xD0)
        return false;
    ULONGLONG chpeVa = 0;
    std::memcpy(&chpeVa, lc + 0xC8, sizeof(chpeVa));
    DWORD chpeRva = 0;
    if (chpeVa == 0 || !view.TryPointerToRva(chpeVa, chpeRva))
        return false;
    const BYTE* chpe = view.PtrAtRva(chpeRva, 12);
    if (!chpe)
        return false;
    DWORD codeMapRva = 0, codeMapCount = 0;
    std::memcpy(&codeMapRva, chpe + 4, sizeof(codeMapRva));
    std::memcpy(&codeMapCount, chpe + 8, sizeof(codeMapCount));
    if (codeMapRva == 0 || codeMapCount == 0 || codeMapCount > 1024)
        return false;
    const BYTE* map = view.PtrAtRva(codeMapRva, static_cast<size_t>(codeMapCount) * 8);
    if (!map)
        return false;
    for (DWORD i = 0; i < codeMapCount; ++i) {
        DWORD addressBits = 0, length = 0;
        std::memcpy(&addressBits, map + i * 8, sizeof(addressBits));
        std::memcpy(&length, map + i * 8 + 4, sizeof(length));
        if ((addressBits & 3u) == 0u && length > 0) {
            const DWORD start = addressBits & ~3u;
            ranges.push_back({ start, start + length });
        }
    }
    return !ranges.empty();
}

inline bool InNativeArm64Range(DWORD rva, const std::vector<CodeRange>& nativeRanges)
{
    if (nativeRanges.empty())
        return true;
    for (const auto& range : nativeRanges) {
        if (rva >= range.start && rva < range.end)
            return true;
    }
    return false;
}

inline bool VerifyArm64NotFoundLiteral(const ImageView& view, DWORD ldrInsnRva, uint32_t insn)
{
    int32_t imm19 = static_cast<int32_t>((insn >> 5) & 0x7FFFFu);
    if ((imm19 & 0x40000) != 0)
        imm19 -= 0x80000;
    const int64_t target = static_cast<int64_t>(ldrInsnRva) + static_cast<int64_t>(imm19) * 4;
    if (target <= 0 || target >= static_cast<int64_t>(view.sizeOfImage))
        return false;
    const BYTE* litPtr = view.PtrAtRva(static_cast<DWORD>(target), 4);
    if (!litPtr)
        return false;
    uint32_t value = 0;
    std::memcpy(&value, litPtr, sizeof(value));
    return value == 0x80070490u; // HRESULT_FROM_WIN32(ERROR_NOT_FOUND)
}

inline bool CollectComVtableTargets(const ImageView& view, std::vector<DWORD>& sortedTargets)
{
    sortedTargets.clear();
    for (const auto& sec : view.sections) {
        if (std::strcmp(sec.name, ".rdata") != 0)
            continue;
        const DWORD span = view.isMapped ? sec.virtualSize : (std::min)(sec.virtualSize, sec.rawSize);
        if (span < 32)
            continue;
        const BYTE* raw = view.PtrAtRva(sec.virtualAddress, span);
        if (!raw)
            continue;
        const size_t qwordCount = span / sizeof(ULONGLONG);
        const auto slots = reinterpret_cast<const ULONGLONG*>(raw);
        for (size_t i = 3; i < qwordCount; ++i) {
            DWORD rva = 0;
            if (!view.TryPointerToRva(slots[i], rva) || !view.IsExecutableRva(rva))
                continue;
            // COM interface method slot: preceded by 3 executable pointers (IUnknown QI/AddRef/Release).
            DWORD p1 = 0, p2 = 0, p3 = 0;
            if (view.TryPointerToRva(slots[i - 1], p1) && view.IsExecutableRva(p1) &&
                view.TryPointerToRva(slots[i - 2], p2) && view.IsExecutableRva(p2) &&
                view.TryPointerToRva(slots[i - 3], p3) && view.IsExecutableRva(p3)) {
                sortedTargets.push_back(rva);
            }
        }
    }
    std::sort(sortedTargets.begin(), sortedTargets.end());
    sortedTargets.erase(std::unique(sortedTargets.begin(), sortedTargets.end()), sortedTargets.end());
    return !sortedTargets.empty();
}

inline bool LocateCore(const ImageView& view, WORD expectedMachine, LocatorResult& out)
{
    out = {};
    out.machine = view.machine;
    if (expectedMachine != 0 && view.machine != expectedMachine)
        return false;
    if (view.machine != IMAGE_FILE_MACHINE_AMD64 && view.machine != IMAGE_FILE_MACHINE_ARM64)
        return false;

    std::vector<DWORD> vtableTargets;
    if (!CollectComVtableTargets(view, vtableTargets))
        return false;

    std::vector<CodeRange> arm64NativeRanges;
    if (view.machine == IMAGE_FILE_MACHINE_ARM64) {
        (void)ReadArm64NativeRanges(view, arm64NativeRanges);
    }

    const size_t pdataStride = view.machine == IMAGE_FILE_MACHINE_AMD64 ? 12u : 8u;
    DWORD matchedRva = 0;
    const char* matchedFamily = nullptr;
    size_t matchCount = 0;

    for (const auto& sec : view.sections) {
        if (std::strcmp(sec.name, ".pdata") != 0)
            continue;
        const DWORD span = view.isMapped ? sec.virtualSize : (std::min)(sec.virtualSize, sec.rawSize);
        const BYTE* pdata = view.PtrAtRva(sec.virtualAddress, span);
        if (!pdata)
            continue;
        const size_t entryCount = span / pdataStride;
        for (size_t i = 0; i < entryCount; ++i) {
            DWORD beginRva = 0;
            std::memcpy(&beginRva, pdata + i * pdataStride, sizeof(beginRva));
            if (beginRva == 0 || !std::binary_search(vtableTargets.begin(), vtableTargets.end(), beginRva))
                continue;
            if (view.machine == IMAGE_FILE_MACHINE_ARM64 && !InNativeArm64Range(beginRva, arm64NativeRanges))
                continue;

            const char* hitFamily = nullptr;
            if (view.machine == IMAGE_FILE_MACHINE_AMD64) {
                const BYTE* fn = view.PtrAtRva(beginRva, 96);
                if (!fn)
                    continue;
                for (const auto& family : X64Families) {
                    bool ok = true;
                    for (size_t j = 0; j < family.length; ++j) {
                        if ((fn[j] & family.mask[j]) != family.bytes[j]) {
                            ok = false;
                            break;
                        }
                    }
                    if (ok && family.memberDispOffset >= 0) {
                        uint32_t disp = 0;
                        std::memcpy(&disp, fn + family.memberDispOffset, sizeof(disp));
                        if (!IsPlausibleLauncherMemberOffset(disp)) {
                            ok = false;
                        }
                    }
                    if (ok) {
                        hitFamily = family.name;
                        break;
                    }
                }
            } else {
                const BYTE* fn = view.PtrAtRva(beginRva, 96);
                if (!fn)
                    continue;
                uint32_t words[24]{};
                std::memcpy(words, fn, sizeof(words));
                for (const auto& family : Arm64Families) {
                    bool ok = true;
                    for (size_t j = 0; j < family.count; ++j) {
                        if ((words[j] & family.words[j].mask) != family.words[j].value) {
                            ok = false;
                            break;
                        }
                    }
                    if (ok && family.memberLdrIndex >= 0) {
                        const uint32_t imm12 = (words[family.memberLdrIndex] >> 10) & 0xFFFu;
                        if (!IsPlausibleLauncherMemberOffset(imm12 * 8u)) {
                            ok = false;
                        }
                    }
                    if (ok && family.literalLdrIndex >= 0) {
                        const auto idx = static_cast<size_t>(family.literalLdrIndex);
                        if (!VerifyArm64NotFoundLiteral(view, beginRva + static_cast<DWORD>(idx * 4), words[idx])) {
                            ok = false;
                        }
                    }
                    if (ok) {
                        hitFamily = family.name;
                        break;
                    }
                }
            }

            if (hitFamily) {
                ++matchCount;
                matchedRva = beginRva;
                matchedFamily = hitFamily;
            }
        }
    }

    out.matchCount = matchCount;
    if (matchCount == 1) {
        out.rva = matchedRva;
        out.familyName = matchedFamily;
        return true;
    }
    // Fail-closed: 0 matches or >=2 ambiguous matches strictly refuse injection.
    out.rva = 0;
    out.familyName = nullptr;
    return false;
}

} // namespace detail

inline bool LocateShowStartViewInMappedImage(const BYTE* base, WORD expectedMachine, LocatorResult& out)
{
    detail::ImageView view;
    if (!detail::ParseImage(base, 0, true, view)) {
        out = {};
        return false;
    }
    return detail::LocateCore(view, expectedMachine, out);
}

inline bool LocateShowStartViewInRawImage(const BYTE* fileBytes, size_t fileSize, WORD expectedMachine, LocatorResult& out)
{
    detail::ImageView view;
    if (!detail::ParseImage(fileBytes, fileSize, false, view)) {
        out = {};
        return false;
    }
    return detail::LocateCore(view, expectedMachine, out);
}

} // namespace tilewall::start_interception
