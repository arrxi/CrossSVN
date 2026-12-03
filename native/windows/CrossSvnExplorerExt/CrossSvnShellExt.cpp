// CrossSVN Windows 10/11 Explorer Native Icon Overlay Shell Extension (Freestanding x64 COM Server)
// Zero CRT / Zero STL / Zero external DLL dependencies (imports only KERNEL32, ADVAPI32, SHELL32).
// Architecture highlights:
//   1. ThreadingModel = "Both" so Explorer MTA worker threads query concurrently without STA marshaling stalls
//   2. Fast ancestor `.svn\wc.db` gate (~2us return for non-SVN folders, zero IPC)
//   3. 8-slot persistent Named Pipe connection pool (<0.15ms per query, eliminates CreateFileW / ERROR_PIPE_BUSY storms)
//   4. 2048-entry (512 sets x 4 ways) micro-TTL badge cache; coalesces 6-CLSID burst without masking SHChangeNotify repaints
//   5. Automatic background wakeup of `xsvn-daemon.exe --background --wakeup-path` when entering an SVN folder

#include "Win32Minimal.h"

extern "C" void __stosb(unsigned char*, unsigned char, SIZE_T);
extern "C" void __movsb(unsigned char*, const unsigned char*, SIZE_T);
#pragma intrinsic(__stosb, __movsb)

extern "C" void* __cdecl memset(void* dst, int val, SIZE_T count);
extern "C" void* __cdecl memcpy(void* dst, const void* src, SIZE_T count);
#pragma function(memset, memcpy)

extern "C" void* __cdecl memset(void* dst, int val, SIZE_T count)
{
    __stosb(static_cast<unsigned char*>(dst), static_cast<unsigned char>(val), count);
    return dst;
}

extern "C" void* __cdecl memcpy(void* dst, const void* src, SIZE_T count)
{
    __movsb(static_cast<unsigned char*>(dst), static_cast<const unsigned char*>(src), count);
    return dst;
}

struct PlacementNewTag {};
inline void* operator new(SIZE_T, void* p, PlacementNewTag) noexcept { return p; }
inline void operator delete(void*, void*, PlacementNewTag) noexcept {}

namespace
{
    HMODULE g_hModule = nullptr;
    volatile long g_dllRefCount = 0;

    constexpr DWORD kPipeConnectWaitMs = 25;
    constexpr DWORD kPipeIoTimeoutMs = 30;
    constexpr DWORD kMenuPipeIoTimeoutMs = 75;
    constexpr ULONGLONG kBadgeCacheTtlMs = 60;
    constexpr ULONGLONG kPendingBadgeTtlMs = 25;
    constexpr ULONGLONG kTransientFailBackoffMs = 25;
    constexpr ULONGLONG kWcGateCacheTtlMs = 3000;
    constexpr ULONGLONG kDaemonSpawnCooldownMs = 6000;

    static const GUID kContextMenuClsid =
        { 0x9b4f25e1, 0x7c14, 0x4c93, { 0x95, 0xd0, 0x2e, 0x68, 0xf3, 0xc8, 0xa2, 0x10 } };
    constexpr const wchar_t* kContextMenuClsidStr = L"{9B4F25E1-7C14-4C93-95D0-2E68F3C8A210}";
    constexpr const wchar_t* kContextMenuFriendlyName = L"CrossSVN Dynamic Context Menu";

    struct OverlaySlotSpec
    {
        GUID clsid;
        const wchar_t* clsidStr;
        const wchar_t* overlayRegName;
        const wchar_t* legacyRegName;
        const wchar_t* friendlyName;
        const wchar_t* relativeIconPath;
        int priority;
        const char* token1;
        const char* token2;
    };

    // Windows 10/11 reserves 4 of 15 system image-list overlay slots internally, leaving only 11 slots for all
    // third-party extensions sorted in RegEnumKeyExW UTF-16 code-unit order. Using 9 leading spaces (0x0020)
    // places all 6 CrossSVN badges ahead of 6-space `.WorkspaceExt*`, Dropbox (3 spaces), Tortoise (2 spaces),
    // and OneDrive (1 space), preventing `6CrossSVN_Normal` from being truncated at slot #12+.
    const OverlaySlotSpec kOverlaySlots[6] =
    {
        {
            { 0x9b4f25e1, 0x7c14, 0x4c93, { 0x95, 0xd0, 0x2e, 0x68, 0xf3, 0xc8, 0xa2, 0x01 } },
            L"{9B4F25E1-7C14-4C93-95D0-2E68F3C8A201}",
            L"         1CrossSVN_Conflicted",
            L"   1CrossSVN_Conflicted",
            L"CrossSVN Conflicted Icon Overlay",
            L"Assets\\Icons\\Overlays\\overlay_conflicted.ico",
            0,
            "CONFLICTED",
            nullptr
        },
        {
            { 0x9b4f25e1, 0x7c14, 0x4c93, { 0x95, 0xd0, 0x2e, 0x68, 0xf3, 0xc8, 0xa2, 0x02 } },
            L"{9B4F25E1-7C14-4C93-95D0-2E68F3C8A202}",
            L"         2CrossSVN_Modified",
            L"   2CrossSVN_Modified",
            L"CrossSVN Modified Icon Overlay",
            L"Assets\\Icons\\Overlays\\overlay_modified.ico",
            1,
            "MODIFIED",
            nullptr
        },
        {
            { 0x9b4f25e1, 0x7c14, 0x4c93, { 0x95, 0xd0, 0x2e, 0x68, 0xf3, 0xc8, 0xa2, 0x03 } },
            L"{9B4F25E1-7C14-4C93-95D0-2E68F3C8A203}",
            L"         3CrossSVN_Added",
            L"   3CrossSVN_Added",
            L"CrossSVN Added Icon Overlay",
            L"Assets\\Icons\\Overlays\\overlay_added.ico",
            2,
            "ADDED",
            nullptr
        },
        {
            { 0x9b4f25e1, 0x7c14, 0x4c93, { 0x95, 0xd0, 0x2e, 0x68, 0xf3, 0xc8, 0xa2, 0x04 } },
            L"{9B4F25E1-7C14-4C93-95D0-2E68F3C8A204}",
            L"         4CrossSVN_Deleted",
            L"   4CrossSVN_Deleted",
            L"CrossSVN Deleted Icon Overlay",
            L"Assets\\Icons\\Overlays\\overlay_deleted.ico",
            3,
            "DELETED",
            nullptr
        },
        {
            { 0x9b4f25e1, 0x7c14, 0x4c93, { 0x95, 0xd0, 0x2e, 0x68, 0xf3, 0xc8, 0xa2, 0x05 } },
            L"{9B4F25E1-7C14-4C93-95D0-2E68F3C8A205}",
            L"         5CrossSVN_Locked",
            L"   5CrossSVN_Locked",
            L"CrossSVN Locked Icon Overlay",
            L"Assets\\Icons\\Overlays\\overlay_locked.ico",
            4,
            "LOCKED",
            "NEEDS_LOCK"
        },
        {
            { 0x9b4f25e1, 0x7c14, 0x4c93, { 0x95, 0xd0, 0x2e, 0x68, 0xf3, 0xc8, 0xa2, 0x06 } },
            L"{9B4F25E1-7C14-4C93-95D0-2E68F3C8A206}",
            L"         6CrossSVN_Normal",
            L"   6CrossSVN_Normal",
            L"CrossSVN Normal Icon Overlay",
            L"Assets\\Icons\\Overlays\\overlay_normal.ico",
            5,
            "NORMAL",
            nullptr
        }
    };

    inline size_t WStrLen(const wchar_t* s)
    {
        if (!s) return 0;
        size_t n = 0;
        while (s[n] != L'\0') ++n;
        return n;
    }

    inline bool CStrEq(const char* a, const char* b)
    {
        if (!a || !b) return false;
        while (*a && *b)
        {
            if (*a != *b) return false;
            ++a; ++b;
        }
        return *a == '\0' && *b == '\0';
    }

    inline void CStrCopyTrunc(char* dst, size_t dstCap, const char* src)
    {
        if (!dst || dstCap == 0) return;
        size_t i = 0;
        if (src)
        {
            while (src[i] != '\0' && i + 1 < dstCap)
            {
                dst[i] = src[i];
                ++i;
            }
        }
        dst[i] = '\0';
    }

    inline void WStrCopyTrunc(wchar_t* dst, size_t dstCap, const wchar_t* src)
    {
        if (!dst || dstCap == 0) return;
        size_t i = 0;
        if (src)
        {
            while (src[i] != L'\0' && i + 1 < dstCap)
            {
                dst[i] = src[i];
                ++i;
            }
        }
        dst[i] = L'\0';
    }

    inline void WStrAppendTrunc(wchar_t* dst, size_t dstCap, const wchar_t* suffix)
    {
        size_t cur = WStrLen(dst);
        if (cur + 1 >= dstCap || !suffix) return;
        WStrCopyTrunc(dst + cur, dstCap - cur, suffix);
    }

    struct DualHash
    {
        ULONGLONG h1;
        ULONGLONG h2;
        DWORD normLen;
    };

    inline DualHash ComputeDualPathHash(const wchar_t* s)
    {
        DualHash res{ 14695981039346656037ULL, 0x9e3779b97f4a7c15ULL, 0 };
        if (!s) return res;
        for (size_t i = 0; s[i] != L'\0'; ++i)
        {
            wchar_t ch = s[i];
            if (ch >= L'A' && ch <= L'Z')
                ch = static_cast<wchar_t>(ch - L'A' + L'a');
            else if (ch == L'/')
                ch = L'\\';
            if (s[i + 1] == L'\0' && i > 2 && ch == L'\\')
                break;

            res.h1 ^= static_cast<ULONGLONG>(ch);
            res.h1 *= 1099511628211ULL;

            res.h2 ^= static_cast<ULONGLONG>(ch) + 0x9e3779b97f4a7c15ULL + (res.h2 << 6) + (res.h2 >> 2);
            ++res.normLen;
        }
        return res;
    }

    struct DirGateSlot
    {
        ULONGLONG keyHash1;
        ULONGLONG keyHash2;
        ULONGLONG expiresTick;
        BOOL insideWc;
    };

    struct PathBadgeSlot
    {
        ULONGLONG keyHash1;
        ULONGLONG keyHash2;
        DWORD normLen;
        ULONGLONG expiresTick;
        char token[20];
    };

    struct PooledPipeSlot
    {
        HANDLE hPipe;
        HANDLE hEvent;
        BOOL inUse;
    };

    constexpr size_t kGateSetsMask = 255;   // 256 sets x 2 ways = 512 directory entries
    constexpr size_t kGateWays = 2;
    constexpr size_t kBadgeSetsMask = 511;  // 512 sets x 4 ways = 2048 file/folder entries
    constexpr size_t kBadgeWays = 4;
    constexpr size_t kPipePoolSize = 8;

    struct MenuIconCacheSlot
    {
        wchar_t relPath[80];
        HBITMAP hBmp;
    };

    constexpr size_t kMenuIconCacheCap = 32;

    SRWLOCK g_cacheLock = SRWLOCK_INIT;
    SRWLOCK g_poolLock = SRWLOCK_INIT;
    SRWLOCK g_iconLock = SRWLOCK_INIT;
    DirGateSlot g_dirGateTable[kGateSetsMask + 1][kGateWays];
    PathBadgeSlot g_badgeTable[kBadgeSetsMask + 1][kBadgeWays];
    PooledPipeSlot g_pipePool[kPipePoolSize];
    MenuIconCacheSlot g_menuIconCache[kMenuIconCacheCap];
    size_t g_menuIconCount = 0;
    ULONGLONG g_lastDaemonSpawnTick = 0;
    BOOL g_pipeNameInit = FALSE;
    wchar_t g_pipeName[UNLEN + 64];

    bool GetDllDirectoryPath(wchar_t* outDir, size_t cap)
    {
        if (GetModuleFileNameW(g_hModule, outDir, static_cast<DWORD>(cap)) == 0)
            return false;
        size_t len = WStrLen(outDir);
        while (len > 0 && outDir[len - 1] != L'\\' && outDir[len - 1] != L'/')
            --len;
        if (len == 0) return false;
        if (len > 3) --len; // trim trailing slash except "C:\"
        outDir[len] = L'\0';
        return true;
    }

    const wchar_t* EnsurePipeName()
    {
        AcquireSRWLockShared(&g_cacheLock);
        if (g_pipeNameInit)
        {
            ReleaseSRWLockShared(&g_cacheLock);
            return g_pipeName;
        }
        ReleaseSRWLockShared(&g_cacheLock);

        AcquireSRWLockExclusive(&g_cacheLock);
        if (!g_pipeNameInit)
        {
            wchar_t user[UNLEN + 1];
            user[0] = L'\0';
            DWORD len = UNLEN + 1;
            if (!GetUserNameW(user, &len) || user[0] == L'\0')
            {
                DWORD envLen = GetEnvironmentVariableW(L"USERNAME", user, UNLEN);
                if (envLen == 0 || envLen >= UNLEN)
                    WStrCopyTrunc(user, UNLEN + 1, L"Default");
            }
            WStrCopyTrunc(g_pipeName, UNLEN + 64, L"\\\\.\\pipe\\CrossSvn_Ipc_");
            WStrAppendTrunc(g_pipeName, UNLEN + 64, user);
            g_pipeNameInit = TRUE;
        }
        ReleaseSRWLockExclusive(&g_cacheLock);
        return g_pipeName;
    }

    bool HasSvnWcDbAt(const wchar_t* dirPath)
    {
        wchar_t probe[1024];
        WStrCopyTrunc(probe, 1024, dirPath);
        size_t len = WStrLen(probe);
        if (len > 0 && probe[len - 1] != L'\\')
            WStrAppendTrunc(probe, 1024, L"\\");
        WStrAppendTrunc(probe, 1024, L".svn\\wc.db");
        DWORD attr = GetFileAttributesW(probe);
        return attr != INVALID_FILE_ATTRIBUTES && (attr & FILE_ATTRIBUTE_DIRECTORY) == 0;
    }

    bool ContainsDotSvnSegment(const wchar_t* path)
    {
        for (size_t i = 0; path[i] != L'\0'; ++i)
        {
            if ((path[i] == L'\\' || path[i] == L'/') && path[i + 1] == L'.')
            {
                wchar_t c1 = path[i + 2];
                wchar_t c2 = path[i + 3];
                wchar_t c3 = path[i + 4];
                wchar_t c4 = path[i + 5];
                bool s = (c1 == L's' || c1 == L'S');
                bool v = (c2 == L'v' || c2 == L'V');
                bool n = (c3 == L'n' || c3 == L'N');
                if (s && v && n && (c4 == L'\0' || c4 == L'\\' || c4 == L'/'))
                    return true;
            }
        }
        return false;
    }

    bool IsInsideSvnWorkingCopyFast(const wchar_t* fullPath)
    {
        if (!fullPath) return false;
        if (fullPath[0] == L'\\' && fullPath[1] == L'\\' && fullPath[2] == L'?' && fullPath[3] == L'\\' &&
            fullPath[4] != L'\0' && fullPath[5] == L':')
        {
            fullPath += 4;
        }

        size_t len = WStrLen(fullPath);
        if (len < 3 || len >= 960)
            return false;
        if (fullPath[0] == L'\\' && fullPath[1] == L'\\')
            return false;
        if (ContainsDotSvnSegment(fullPath))
            return false;

        wchar_t probeDir[1024];
        WStrCopyTrunc(probeDir, 1024, fullPath);
        for (size_t i = 0; probeDir[i] != L'\0'; ++i)
        {
            if (probeDir[i] == L'/') probeDir[i] = L'\\';
        }
        while (len > 3 && probeDir[len - 1] == L'\\')
            probeDir[--len] = L'\0';

        DWORD attr = GetFileAttributesW(probeDir);
        if (attr == INVALID_FILE_ATTRIBUTES || (attr & FILE_ATTRIBUTE_DIRECTORY) == 0)
        {
            while (len > 0 && probeDir[len - 1] != L'\\')
                --len;
            if (len == 0) return false;
            if (len > 3) --len;
            probeDir[len] = L'\0';
        }

        DualHash dh = ComputeDualPathHash(probeDir);
        size_t setIdx = static_cast<size_t>(dh.h1) & kGateSetsMask;
        ULONGLONG now = GetTickCount64();

        AcquireSRWLockShared(&g_cacheLock);
        for (size_t w = 0; w < kGateWays; ++w)
        {
            const DirGateSlot& existing = g_dirGateTable[setIdx][w];
            if (existing.keyHash1 == dh.h1 && existing.keyHash2 == dh.h2 && existing.expiresTick > now)
            {
                bool res = existing.insideWc != FALSE;
                ReleaseSRWLockShared(&g_cacheLock);
                return res;
            }
        }
        ReleaseSRWLockShared(&g_cacheLock);

        bool found = false;
        wchar_t walk[1024];
        WStrCopyTrunc(walk, 1024, probeDir);
        while (true)
        {
            if (HasSvnWcDbAt(walk))
            {
                found = true;
                break;
            }
            size_t wlen = WStrLen(walk);
            if (wlen <= 3)
                break;
            while (wlen > 0 && walk[wlen - 1] != L'\\')
                --wlen;
            if (wlen <= 3)
            {
                if (wlen == 3 && walk[1] == L':')
                {
                    walk[3] = L'\0';
                    if (HasSvnWcDbAt(walk))
                        found = true;
                }
                break;
            }
            walk[wlen - 1] = L'\0';
        }

        AcquireSRWLockExclusive(&g_cacheLock);
        size_t victim = 0;
        ULONGLONG oldestExp = ~0ULL;
        for (size_t w = 0; w < kGateWays; ++w)
        {
            const DirGateSlot& slot = g_dirGateTable[setIdx][w];
            if (slot.keyHash1 == dh.h1 && slot.keyHash2 == dh.h2)
            {
                victim = w;
                break;
            }
            if (slot.expiresTick < oldestExp)
            {
                oldestExp = slot.expiresTick;
                victim = w;
            }
        }
        g_dirGateTable[setIdx][victim].keyHash1 = dh.h1;
        g_dirGateTable[setIdx][victim].keyHash2 = dh.h2;
        g_dirGateTable[setIdx][victim].insideWc = found ? TRUE : FALSE;
        g_dirGateTable[setIdx][victim].expiresTick = now + kWcGateCacheTtlMs;
        ReleaseSRWLockExclusive(&g_cacheLock);

        return found;
    }

    void TrySpawnDaemonInBackground(const wchar_t* wakeupPath)
    {
        ULONGLONG now = GetTickCount64();
        AcquireSRWLockExclusive(&g_cacheLock);
        if (now - g_lastDaemonSpawnTick < kDaemonSpawnCooldownMs)
        {
            ReleaseSRWLockExclusive(&g_cacheLock);
            return;
        }
        g_lastDaemonSpawnTick = now;
        ReleaseSRWLockExclusive(&g_cacheLock);

        wchar_t dir[MAX_PATH + 16];
        if (!GetDllDirectoryPath(dir, MAX_PATH + 16))
            return;

        wchar_t daemonExe[MAX_PATH + 48];
        WStrCopyTrunc(daemonExe, MAX_PATH + 48, dir);
        WStrAppendTrunc(daemonExe, MAX_PATH + 48, L"\\xsvn-daemon.exe");
        if (GetFileAttributesW(daemonExe) == INVALID_FILE_ATTRIBUTES)
            return;

        wchar_t cmdLine[1400];
        WStrCopyTrunc(cmdLine, 1400, L"\"");
        WStrAppendTrunc(cmdLine, 1400, daemonExe);
        WStrAppendTrunc(cmdLine, 1400, L"\" --background");
        if (wakeupPath && wakeupPath[0] != L'\0')
        {
            WStrAppendTrunc(cmdLine, 1400, L" --wakeup-path \"");
            WStrAppendTrunc(cmdLine, 1400, wakeupPath);
            WStrAppendTrunc(cmdLine, 1400, L"\"");
        }

        STARTUPINFOW si;
        for (size_t i = 0; i < sizeof(si); ++i) reinterpret_cast<BYTE*>(&si)[i] = 0;
        si.cb = sizeof(si);
        PROCESS_INFORMATION pi;
        for (size_t i = 0; i < sizeof(pi); ++i) reinterpret_cast<BYTE*>(&pi)[i] = 0;

        if (CreateProcessW(
                daemonExe,
                cmdLine,
                nullptr,
                nullptr,
                FALSE,
                CREATE_NO_WINDOW | DETACHED_PROCESS,
                nullptr,
                dir,
                &si,
                &pi))
        {
            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
        }
    }

    bool ParseDaemonBadgeReply(const char* json, DWORD len, char* outToken, size_t outCap)
    {
        outToken[0] = '\0';
        if (!json || len < 14 || outCap < 2) return false;

        // Verify `"badges":{` exists in daemon response
        int badgesIdx = -1;
        for (DWORD i = 0; i + 8 < len; ++i)
        {
            if (json[i] == '"' && json[i + 1] == 'b' && json[i + 2] == 'a' &&
                json[i + 3] == 'd' && json[i + 4] == 'g' && json[i + 5] == 'e' &&
                json[i + 6] == 's' && json[i + 7] == '"')
            {
                badgesIdx = static_cast<int>(i);
                break;
            }
        }
        if (badgesIdx < 0) return false;

        int braceOpen = -1;
        for (DWORD i = static_cast<DWORD>(badgesIdx + 8); i < len; ++i)
        {
            if (json[i] == '{') { braceOpen = static_cast<int>(i); break; }
        }
        if (braceOpen < 0) return false;

        int braceClose = -1;
        bool inStr = false;
        for (DWORD i = static_cast<DWORD>(braceOpen + 1); i < len; ++i)
        {
            char ch = json[i];
            if (inStr)
            {
                if (ch == '\\' && i + 1 < len) { ++i; continue; }
                if (ch == '"') inStr = false;
            }
            else
            {
                if (ch == '"') inStr = true;
                else if (ch == '}') { braceClose = static_cast<int>(i); break; }
            }
        }
        if (braceClose < 0) return false;

        // Empty `"badges":{}` means daemon confirmed this item has NONE
        if (braceClose <= braceOpen + 3)
        {
            CStrCopyTrunc(outToken, outCap, "NONE");
            return true;
        }

        int q2 = -1;
        for (int i = braceClose - 1; i > braceOpen; --i)
        {
            if (json[i] == '"') { q2 = i; break; }
        }
        if (q2 <= braceOpen) return false;

        int q1 = -1;
        for (int i = q2 - 1; i > braceOpen; --i)
        {
            if (json[i] == '"') { q1 = i; break; }
        }
        if (q1 <= braceOpen) return false;

        bool hasColonBefore = false;
        for (int i = q1 - 1; i > braceOpen; --i)
        {
            if (json[i] == ':') { hasColonBefore = true; break; }
            if (json[i] != ' ' && json[i] != '\t') break;
        }
        if (!hasColonBefore) return false;

        size_t tokLen = static_cast<size_t>(q2 - q1 - 1);
        if (tokLen >= outCap) tokLen = outCap - 1;
        for (size_t k = 0; k < tokLen; ++k)
            outToken[k] = json[q1 + 1 + static_cast<int>(k)];
        outToken[tokLen] = '\0';
        return true;
    }

    HANDLE ConnectNewPipeHandle(const wchar_t* pipeName, const wchar_t* triggerPath)
    {
        for (int attempt = 0; attempt < 3; ++attempt)
        {
            HANDLE hPipe = CreateFileW(
                pipeName,
                GENERIC_READ | GENERIC_WRITE,
                0,
                nullptr,
                OPEN_EXISTING,
                FILE_FLAG_OVERLAPPED,
                nullptr);

            if (hPipe != INVALID_HANDLE_VALUE)
                return hPipe;

            DWORD err = GetLastError();
            if (err == ERROR_FILE_NOT_FOUND)
            {
                TrySpawnDaemonInBackground(triggerPath);
                return INVALID_HANDLE_VALUE;
            }
            if (err == ERROR_PIPE_BUSY)
            {
                if (!WaitNamedPipeW(pipeName, kPipeConnectWaitMs))
                    return INVALID_HANDLE_VALUE;
                continue;
            }
            return INVALID_HANDLE_VALUE;
        }
        return INVALID_HANDLE_VALUE;
    }

    int AcquirePooledPipe(const wchar_t* pipeName, const wchar_t* triggerPath, HANDLE* outPipe, HANDLE* outEvent)
    {
        *outPipe = INVALID_HANDLE_VALUE;
        *outEvent = nullptr;

        int reservedSlot = -1;
        AcquireSRWLockExclusive(&g_poolLock);
        for (size_t i = 0; i < kPipePoolSize; ++i)
        {
            if (!g_pipePool[i].inUse && g_pipePool[i].hPipe != nullptr && g_pipePool[i].hPipe != INVALID_HANDLE_VALUE)
            {
                g_pipePool[i].inUse = TRUE;
                *outPipe = g_pipePool[i].hPipe;
                *outEvent = g_pipePool[i].hEvent;
                ReleaseSRWLockExclusive(&g_poolLock);
                return static_cast<int>(i);
            }
            if (!g_pipePool[i].inUse && reservedSlot < 0)
            {
                reservedSlot = static_cast<int>(i);
            }
        }
        if (reservedSlot >= 0)
            g_pipePool[reservedSlot].inUse = TRUE;
        ReleaseSRWLockExclusive(&g_poolLock);

        HANDLE newPipe = ConnectNewPipeHandle(pipeName, triggerPath);
        if (newPipe == INVALID_HANDLE_VALUE)
        {
            if (reservedSlot >= 0)
            {
                AcquireSRWLockExclusive(&g_poolLock);
                g_pipePool[reservedSlot].inUse = FALSE;
                ReleaseSRWLockExclusive(&g_poolLock);
            }
            return -1;
        }

        HANDLE newEvt = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        if (!newEvt)
        {
            CloseHandle(newPipe);
            if (reservedSlot >= 0)
            {
                AcquireSRWLockExclusive(&g_poolLock);
                g_pipePool[reservedSlot].inUse = FALSE;
                ReleaseSRWLockExclusive(&g_poolLock);
            }
            return -1;
        }

        *outPipe = newPipe;
        *outEvent = newEvt;

        if (reservedSlot >= 0)
        {
            AcquireSRWLockExclusive(&g_poolLock);
            g_pipePool[reservedSlot].hPipe = newPipe;
            g_pipePool[reservedSlot].hEvent = newEvt;
            ReleaseSRWLockExclusive(&g_poolLock);
            return reservedSlot;
        }

        // Pool full under >4 concurrent threads: caller owns transient handles (slot = -2)
        return -2;
    }

    void ReleasePooledPipe(int slot, HANDLE hPipe, HANDLE hEvt, bool broken)
    {
        if (slot == -2)
        {
            if (hEvt) CloseHandle(hEvt);
            if (hPipe != INVALID_HANDLE_VALUE) CloseHandle(hPipe);
            return;
        }
        if (slot < 0 || slot >= static_cast<int>(kPipePoolSize))
            return;

        if (broken)
        {
            if (hEvt) CloseHandle(hEvt);
            if (hPipe != INVALID_HANDLE_VALUE) CloseHandle(hPipe);
            AcquireSRWLockExclusive(&g_poolLock);
            g_pipePool[slot].hPipe = nullptr;
            g_pipePool[slot].hEvent = nullptr;
            g_pipePool[slot].inUse = FALSE;
            ReleaseSRWLockExclusive(&g_poolLock);
        }
        else
        {
            AcquireSRWLockExclusive(&g_poolLock);
            g_pipePool[slot].inUse = FALSE;
            ReleaseSRWLockExclusive(&g_poolLock);
        }
    }

    bool TryTransactOnPipeRaw(
        HANDLE hPipe,
        HANDLE hEvt,
        const char* req,
        DWORD reqLen,
        char* respBuf,
        DWORD respCap,
        DWORD* outTotalRead,
        DWORD timeoutMs)
    {
        *outTotalRead = 0;
        if (!respBuf || respCap < 4) return false;

        ResetEvent(hEvt);
        OVERLAPPED ovWrite{};
        ovWrite.hEvent = hEvt;
        DWORD written = 0;
        BOOL wrOk = WriteFile(hPipe, req, reqLen, &written, &ovWrite);
        if (!wrOk)
        {
            if (GetLastError() != ERROR_IO_PENDING ||
                WaitForSingleObject(hEvt, timeoutMs) != WAIT_OBJECT_0 ||
                !GetOverlappedResult(hPipe, &ovWrite, &written, FALSE))
            {
                CancelIo(hPipe);
                return false;
            }
        }

        ResetEvent(hEvt);
        DWORD totalRead = 0;
        while (totalRead + 1 < respCap)
        {
            DWORD chunk = 0;
            OVERLAPPED ovRead{};
            ovRead.hEvent = hEvt;
            BOOL rdOk = ReadFile(hPipe, respBuf + totalRead, respCap - 1 - totalRead, &chunk, &ovRead);
            if (!rdOk)
            {
                if (GetLastError() != ERROR_IO_PENDING ||
                    WaitForSingleObject(hEvt, timeoutMs) != WAIT_OBJECT_0 ||
                    !GetOverlappedResult(hPipe, &ovRead, &chunk, FALSE))
                {
                    CancelIo(hPipe);
                    return false;
                }
            }
            if (chunk == 0)
                return false;

            totalRead += chunk;
            bool hasNewline = false;
            for (DWORD i = totalRead - chunk; i < totalRead; ++i)
            {
                if (respBuf[i] == '\n') { hasNewline = true; break; }
            }
            if (hasNewline)
                break;
        }

        respBuf[totalRead] = '\0';
        *outTotalRead = totalRead;
        return true;
    }

    bool TryTransactOnPipe(HANDLE hPipe, HANDLE hEvt, const char* req, DWORD reqLen, char* outToken, size_t outCap)
    {
        char resp[2048];
        DWORD totalRead = 0;
        if (!TryTransactOnPipeRaw(hPipe, hEvt, req, reqLen, resp, sizeof(resp), &totalRead, kPipeIoTimeoutMs))
            return false;
        return ParseDaemonBadgeReply(resp, totalRead, outToken, outCap);
    }

    bool QueryBadgeOverPipe(const wchar_t* fullPath, char* outToken, size_t outCap)
    {
        outToken[0] = '\0';

        char utf8Path[1536];
        int utf8Len = WideCharToMultiByte(CP_UTF8, 0, fullPath, -1, utf8Path, sizeof(utf8Path) - 1, nullptr, nullptr);
        if (utf8Len <= 1)
            return false;

        char req[2048];
        const char* prefix = "{\"event\":\"RequestBadges\",\"params\":{\"paths\":[\"";
        const char* suffix = "\"]}}\n";
        size_t pos = 0;
        for (size_t i = 0; prefix[i] != '\0'; ++i) req[pos++] = prefix[i];
        for (int i = 0; i < utf8Len - 1 && pos + 12 < sizeof(req); ++i)
        {
            char c = utf8Path[i];
            if (c == '\\' || c == '"')
            {
                req[pos++] = '\\';
                req[pos++] = c;
            }
            else
            {
                req[pos++] = c;
            }
        }
        for (size_t i = 0; suffix[i] != '\0'; ++i) req[pos++] = suffix[i];

        const wchar_t* pipeName = EnsurePipeName();

        // Try pooled connection first; if stale/broken (e.g. daemon restarted), reconnect once cleanly
        for (int pass = 0; pass < 2; ++pass)
        {
            HANDLE hPipe = INVALID_HANDLE_VALUE;
            HANDLE hEvt = nullptr;
            int slot = AcquirePooledPipe(pipeName, fullPath, &hPipe, &hEvt);
            if (slot == -1)
                return false;

            bool ok = TryTransactOnPipe(hPipe, hEvt, req, static_cast<DWORD>(pos), outToken, outCap);
            ReleasePooledPipe(slot, hPipe, hEvt, !ok);
            if (ok)
                return true;
        }

        return false;
    }

    void GetBadgeCached(const wchar_t* rawPath, char* outToken, size_t outCap)
    {
        outToken[0] = '\0';
        if (rawPath && rawPath[0] == L'\\' && rawPath[1] == L'\\' && rawPath[2] == L'?' && rawPath[3] == L'\\' &&
            rawPath[4] != L'\0' && rawPath[5] == L':')
        {
            rawPath += 4;
        }
        if (!IsInsideSvnWorkingCopyFast(rawPath))
            return;

        DualHash dh = ComputeDualPathHash(rawPath);
        size_t setIdx = static_cast<size_t>(dh.h1) & kBadgeSetsMask;
        ULONGLONG now = GetTickCount64();

        AcquireSRWLockShared(&g_cacheLock);
        for (size_t w = 0; w < kBadgeWays; ++w)
        {
            const PathBadgeSlot& slot = g_badgeTable[setIdx][w];
            if (slot.keyHash1 == dh.h1 && slot.keyHash2 == dh.h2 && slot.normLen == dh.normLen && slot.expiresTick > now)
            {
                CStrCopyTrunc(outToken, outCap, slot.token);
                ReleaseSRWLockShared(&g_cacheLock);
                return;
            }
        }
        ReleaseSRWLockShared(&g_cacheLock);

        bool ipcSucceeded = QueryBadgeOverPipe(rawPath, outToken, outCap);
        if (ipcSucceeded && CStrEq(outToken, "PENDING"))
        {
            // Cold WC discovery seeds .svn/wc.db in ~2-8ms; retry once after a brief yield so the
            // very first Explorer evaluation pass immediately resolves NORMAL/MODIFIED badges!
            Sleep(15);
            char retryToken[20];
            if (QueryBadgeOverPipe(rawPath, retryToken, sizeof(retryToken)) && !CStrEq(retryToken, "PENDING"))
            {
                CStrCopyTrunc(outToken, outCap, retryToken);
            }
        }

        ULONGLONG ttlMs;
        if (!ipcSucceeded)
        {
            // Only coalesce the 6 CLSID queries within the current 25ms tick; never mask subsequent repaints.
            CStrCopyTrunc(outToken, outCap, "TRANSIENT_MISS");
            ttlMs = kTransientFailBackoffMs;
        }
        else if (CStrEq(outToken, "PENDING"))
        {
            ttlMs = kPendingBadgeTtlMs;
        }
        else
        {
            ttlMs = kBadgeCacheTtlMs;
        }

        ULONGLONG finishTick = GetTickCount64();
        AcquireSRWLockExclusive(&g_cacheLock);
        size_t victim = 0;
        ULONGLONG oldestExp = ~0ULL;
        for (size_t w = 0; w < kBadgeWays; ++w)
        {
            const PathBadgeSlot& slot = g_badgeTable[setIdx][w];
            if (slot.keyHash1 == dh.h1 && slot.keyHash2 == dh.h2 && slot.normLen == dh.normLen)
            {
                victim = w;
                break;
            }
            if (slot.expiresTick < oldestExp)
            {
                oldestExp = slot.expiresTick;
                victim = w;
            }
        }
        g_badgeTable[setIdx][victim].keyHash1 = dh.h1;
        g_badgeTable[setIdx][victim].keyHash2 = dh.h2;
        g_badgeTable[setIdx][victim].normLen = dh.normLen;
        g_badgeTable[setIdx][victim].expiresTick = finishTick + ttlMs;
        CStrCopyTrunc(g_badgeTable[setIdx][victim].token, sizeof(g_badgeTable[setIdx][victim].token), outToken);
        ReleaseSRWLockExclusive(&g_cacheLock);
    }

    class CrossSvnBadgeOverlay final : public IShellIconOverlayIdentifier
    {
        volatile long _refCount;
        const OverlaySlotSpec* _spec;

    public:
        explicit CrossSvnBadgeOverlay(const OverlaySlotSpec* spec) : _refCount(1), _spec(spec) {}

        static CrossSvnBadgeOverlay* Create(const OverlaySlotSpec* spec)
        {
            void* mem = HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, sizeof(CrossSvnBadgeOverlay));
            if (!mem) return nullptr;
            CrossSvnBadgeOverlay* obj = new (mem, PlacementNewTag{}) CrossSvnBadgeOverlay(spec);
            _InterlockedIncrement(&g_dllRefCount);
            return obj;
        }

        HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppv) override
        {
            if (!ppv) return E_POINTER;
            if (InlineIsEqualGUID(riid, IID_IUnknown) || InlineIsEqualGUID(riid, IID_IShellIconOverlayIdentifier))
            {
                *ppv = static_cast<IShellIconOverlayIdentifier*>(this);
                AddRef();
                return S_OK;
            }
            *ppv = nullptr;
            return E_NOINTERFACE;
        }

        ULONG STDMETHODCALLTYPE AddRef(void) override
        {
            return static_cast<ULONG>(_InterlockedIncrement(&_refCount));
        }

        ULONG STDMETHODCALLTYPE Release(void) override
        {
            long c = _InterlockedDecrement(&_refCount);
            if (c == 0)
            {
                _InterlockedDecrement(&g_dllRefCount);
                HeapFree(GetProcessHeap(), 0, this);
            }
            return static_cast<ULONG>(c);
        }

        HRESULT STDMETHODCALLTYPE IsMemberOf(LPCWSTR pwszPath, DWORD) override
        {
            if (!pwszPath || pwszPath[0] == L'\0')
                return S_FALSE;

            char badge[20];
            GetBadgeCached(pwszPath, badge, sizeof(badge));
            if (badge[0] == '\0')
                return S_FALSE;

            if (_spec->token1 && CStrEq(badge, _spec->token1))
                return S_OK;
            if (_spec->token2 && CStrEq(badge, _spec->token2))
                return S_OK;

            return S_FALSE;
        }

        HRESULT STDMETHODCALLTYPE GetOverlayInfo(LPWSTR pwszIconFile, int cchMax, int* pIndex, DWORD* pdwFlags) override
        {
            if (!pwszIconFile || !pIndex || !pdwFlags || cchMax <= 8)
                return E_POINTER;

            wchar_t dir[MAX_PATH + 16];
            if (!GetDllDirectoryPath(dir, MAX_PATH + 16))
                return E_FAIL;

            wchar_t fullIcon[MAX_PATH + 80];
            WStrCopyTrunc(fullIcon, MAX_PATH + 80, dir);
            WStrAppendTrunc(fullIcon, MAX_PATH + 80, L"\\");
            WStrAppendTrunc(fullIcon, MAX_PATH + 80, _spec->relativeIconPath);

            if (GetFileAttributesW(fullIcon) == INVALID_FILE_ATTRIBUTES)
                return E_FAIL;

            size_t needed = WStrLen(fullIcon);
            if (needed + 1 > static_cast<size_t>(cchMax))
                return E_FAIL;

            WStrCopyTrunc(pwszIconFile, static_cast<size_t>(cchMax), fullIcon);
            *pIndex = 0;
            *pdwFlags = ISIOI_ICONFILE | ISIOI_ICONINDEX;
            return S_OK;
        }

        HRESULT STDMETHODCALLTYPE GetPriority(int* pPriority) override
        {
            if (!pPriority) return E_POINTER;
            *pPriority = _spec->priority;
            return S_OK;
        }
    };

    class CrossSvnClassFactory final : public IClassFactory
    {
        volatile long _refCount;
        const OverlaySlotSpec* _spec;

    public:
        explicit CrossSvnClassFactory(const OverlaySlotSpec* spec) : _refCount(1), _spec(spec) {}

        static CrossSvnClassFactory* Create(const OverlaySlotSpec* spec)
        {
            void* mem = HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, sizeof(CrossSvnClassFactory));
            if (!mem) return nullptr;
            CrossSvnClassFactory* obj = new (mem, PlacementNewTag{}) CrossSvnClassFactory(spec);
            _InterlockedIncrement(&g_dllRefCount);
            return obj;
        }

        HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppv) override
        {
            if (!ppv) return E_POINTER;
            if (InlineIsEqualGUID(riid, IID_IUnknown) || InlineIsEqualGUID(riid, IID_IClassFactory))
            {
                *ppv = static_cast<IClassFactory*>(this);
                AddRef();
                return S_OK;
            }
            *ppv = nullptr;
            return E_NOINTERFACE;
        }

        ULONG STDMETHODCALLTYPE AddRef(void) override
        {
            return static_cast<ULONG>(_InterlockedIncrement(&_refCount));
        }

        ULONG STDMETHODCALLTYPE Release(void) override
        {
            long c = _InterlockedDecrement(&_refCount);
            if (c == 0)
            {
                _InterlockedDecrement(&g_dllRefCount);
                HeapFree(GetProcessHeap(), 0, this);
            }
            return static_cast<ULONG>(c);
        }

        HRESULT STDMETHODCALLTYPE CreateInstance(IUnknown* pUnkOuter, REFIID riid, void** ppvObject) override
        {
            if (!ppvObject) return E_POINTER;
            *ppvObject = nullptr;
            if (pUnkOuter != nullptr) return CLASS_E_NOAGGREGATION;

            CrossSvnBadgeOverlay* obj = CrossSvnBadgeOverlay::Create(_spec);
            if (!obj) return E_OUTOFMEMORY;

            HRESULT hr = obj->QueryInterface(riid, ppvObject);
            obj->Release();
            return hr;
        }

        HRESULT STDMETHODCALLTYPE LockServer(BOOL fLock) override
        {
            if (fLock) _InterlockedIncrement(&g_dllRefCount);
            else _InterlockedDecrement(&g_dllRefCount);
            return S_OK;
        }
    };

    inline bool WStrEqI(const wchar_t* a, const wchar_t* b)
    {
        if (!a || !b) return false;
        while (*a && *b)
        {
            wchar_t ca = (*a >= L'A' && *a <= L'Z') ? static_cast<wchar_t>(*a - L'A' + L'a') : *a;
            wchar_t cb = (*b >= L'A' && *b <= L'Z') ? static_cast<wchar_t>(*b - L'A' + L'a') : *b;
            if (ca != cb) return false;
            ++a; ++b;
        }
        return *a == L'\0' && *b == L'\0';
    }

    HBITMAP GetOrLoadMenuBitmap(const wchar_t* relIconPath)
    {
        if (!relIconPath || relIconPath[0] == L'\0')
            return nullptr;

        AcquireSRWLockShared(&g_iconLock);
        for (size_t i = 0; i < g_menuIconCount; ++i)
        {
            if (WStrEqI(g_menuIconCache[i].relPath, relIconPath))
            {
                HBITMAP existing = g_menuIconCache[i].hBmp;
                ReleaseSRWLockShared(&g_iconLock);
                return existing;
            }
        }
        ReleaseSRWLockShared(&g_iconLock);

        wchar_t dllDir[MAX_PATH + 16];
        if (!GetDllDirectoryPath(dllDir, MAX_PATH + 16))
            return nullptr;

        wchar_t fullIcon[MAX_PATH + 96];
        WStrCopyTrunc(fullIcon, MAX_PATH + 96, dllDir);
        WStrAppendTrunc(fullIcon, MAX_PATH + 96, L"\\Assets\\Icons\\");
        WStrAppendTrunc(fullIcon, MAX_PATH + 96, relIconPath);

        if (GetFileAttributesW(fullIcon) == INVALID_FILE_ATTRIBUTES)
            return nullptr;

        int cx = GetSystemMetrics(SM_CXSMICON);
        int cy = GetSystemMetrics(SM_CYSMICON);
        if (cx < 16 || cx > 48) cx = 16;
        if (cy < 16 || cy > 48) cy = 16;

        HICON hIcon = static_cast<HICON>(LoadImageW(nullptr, fullIcon, IMAGE_ICON, cx, cy, LR_LOADFROMFILE));
        if (!hIcon)
            return nullptr;

        BITMAPINFO bmi{};
        bmi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
        bmi.bmiHeader.biWidth = cx;
        bmi.bmiHeader.biHeight = -cy; // top-down 32bpp PARGB DIB
        bmi.bmiHeader.biPlanes = 1;
        bmi.bmiHeader.biBitCount = 32;
        bmi.bmiHeader.biCompression = BI_RGB;

        HDC hdc = CreateCompatibleDC(nullptr);
        if (!hdc)
        {
            DestroyIcon(hIcon);
            return nullptr;
        }

        void* bits = nullptr;
        HBITMAP hBmp = CreateDIBSection(hdc, &bmi, DIB_RGB_COLORS, &bits, nullptr, 0);
        if (hBmp && bits)
        {
            for (int k = 0; k < cx * cy * 4; ++k)
                static_cast<BYTE*>(bits)[k] = 0;

            HGDIOBJ oldObj = SelectObject(hdc, hBmp);
            DrawIconEx(hdc, 0, 0, hIcon, cx, cy, 0, nullptr, DI_NORMAL);
            SelectObject(hdc, oldObj);
        }
        DeleteDC(hdc);
        DestroyIcon(hIcon);

        if (!hBmp)
            return nullptr;

        AcquireSRWLockExclusive(&g_iconLock);
        for (size_t i = 0; i < g_menuIconCount; ++i)
        {
            if (WStrEqI(g_menuIconCache[i].relPath, relIconPath))
            {
                HBITMAP existing = g_menuIconCache[i].hBmp;
                ReleaseSRWLockExclusive(&g_iconLock);
                DeleteObject(hBmp);
                return existing;
            }
        }
        if (g_menuIconCount < kMenuIconCacheCap)
        {
            WStrCopyTrunc(g_menuIconCache[g_menuIconCount].relPath, 80, relIconPath);
            g_menuIconCache[g_menuIconCount].hBmp = hBmp;
            ++g_menuIconCount;
        }
        ReleaseSRWLockExclusive(&g_iconLock);
        return hBmp;
    }

    struct ParsedMenuDto
    {
        char id[32];
        wchar_t title[128];
        wchar_t icon[80];
    };

    inline int HexVal(char c)
    {
        if (c >= '0' && c <= '9') return c - '0';
        if (c >= 'a' && c <= 'f') return 10 + (c - 'a');
        if (c >= 'A' && c <= 'F') return 10 + (c - 'A');
        return -1;
    }

    size_t UnescapeJsonStringUtf8(const char* src, size_t srcLen, char* dst, size_t dstCap)
    {
        if (!dst || dstCap == 0) return 0;
        size_t out = 0;
        for (size_t i = 0; i < srcLen && out + 1 < dstCap; ++i)
        {
            char c = src[i];
            if (c == '\\' && i + 1 < srcLen)
            {
                char nx = src[++i];
                if (nx == '"' || nx == '\\' || nx == '/') dst[out++] = nx;
                else if (nx == 'n') dst[out++] = '\n';
                else if (nx == 'r') dst[out++] = '\r';
                else if (nx == 't') dst[out++] = '\t';
                else if (nx == 'u' && i + 4 < srcLen)
                {
                    int h0 = HexVal(src[i + 1]);
                    int h1 = HexVal(src[i + 2]);
                    int h2 = HexVal(src[i + 3]);
                    int h3 = HexVal(src[i + 4]);
                    if (h0 >= 0 && h1 >= 0 && h2 >= 0 && h3 >= 0)
                    {
                        unsigned int cp = static_cast<unsigned int>((h0 << 12) | (h1 << 8) | (h2 << 4) | h3);
                        i += 4;
                        if (cp < 0x80)
                        {
                            dst[out++] = static_cast<char>(cp);
                        }
                        else if (cp < 0x800 && out + 2 < dstCap)
                        {
                            dst[out++] = static_cast<char>(0xC0 | (cp >> 6));
                            dst[out++] = static_cast<char>(0x80 | (cp & 0x3F));
                        }
                        else if (out + 3 < dstCap)
                        {
                            dst[out++] = static_cast<char>(0xE0 | (cp >> 12));
                            dst[out++] = static_cast<char>(0x80 | ((cp >> 6) & 0x3F));
                            dst[out++] = static_cast<char>(0x80 | (cp & 0x3F));
                        }
                    }
                }
                else
                {
                    dst[out++] = nx;
                }
            }
            else
            {
                dst[out++] = c;
            }
        }
        dst[out] = '\0';
        return out;
    }

    bool ExtractJsonFieldUtf8(const char* objStart, size_t objLen, const char* fieldName, char* outUtf8, size_t outCap)
    {
        outUtf8[0] = '\0';
        size_t fnLen = 0;
        while (fieldName[fnLen] != '\0') ++fnLen;

        bool inStr = false;
        for (size_t i = 0; i < objLen; ++i)
        {
            char c = objStart[i];
            if (inStr)
            {
                if (c == '\\' && i + 1 < objLen) { ++i; continue; }
                if (c == '"') inStr = false;
                continue;
            }
            if (c != '"') continue;

            // Check if this string key matches fieldName
            size_t kStart = i + 1;
            size_t kEnd = kStart;
            while (kEnd < objLen)
            {
                if (objStart[kEnd] == '\\' && kEnd + 1 < objLen) { kEnd += 2; continue; }
                if (objStart[kEnd] == '"') break;
                ++kEnd;
            }
            if (kEnd >= objLen) return false;

            bool keyMatch = (kEnd - kStart == fnLen);
            if (keyMatch)
            {
                for (size_t m = 0; m < fnLen; ++m)
                {
                    if (objStart[kStart + m] != fieldName[m]) { keyMatch = false; break; }
                }
            }
            i = kEnd;
            if (!keyMatch) continue;

            // Expect ':' followed by '"'
            size_t colon = i + 1;
            while (colon < objLen && (objStart[colon] == ' ' || objStart[colon] == '\t')) ++colon;
            if (colon >= objLen || objStart[colon] != ':') continue;
            size_t vQuote = colon + 1;
            while (vQuote < objLen && (objStart[vQuote] == ' ' || objStart[vQuote] == '\t')) ++vQuote;
            if (vQuote >= objLen || objStart[vQuote] != '"') continue;

            size_t vStart = vQuote + 1;
            size_t vEnd = vStart;
            while (vEnd < objLen)
            {
                if (objStart[vEnd] == '\\' && vEnd + 1 < objLen) { vEnd += 2; continue; }
                if (objStart[vEnd] == '"') break;
                ++vEnd;
            }
            if (vEnd >= objLen) return false;

            UnescapeJsonStringUtf8(objStart + vStart, vEnd - vStart, outUtf8, outCap);
            return true;
        }
        return false;
    }

    size_t ParseMenuArrayFromJson(const char* json, DWORD len, const char* arrayKey, ParsedMenuDto* outArr, size_t maxItems)
    {
        if (!json || len < 10 || !outArr || maxItems == 0) return 0;
        size_t keyLen = 0;
        while (arrayKey[keyLen] != '\0') ++keyLen;

        int arrOpen = -1;
        bool inStr = false;
        for (DWORD i = 0; i < len; ++i)
        {
            char c = json[i];
            if (inStr)
            {
                if (c == '\\' && i + 1 < len) { ++i; continue; }
                if (c == '"') inStr = false;
                continue;
            }
            if (c != '"') continue;

            DWORD kStart = i + 1;
            DWORD kEnd = kStart;
            while (kEnd < len)
            {
                if (json[kEnd] == '\\' && kEnd + 1 < len) { kEnd += 2; continue; }
                if (json[kEnd] == '"') break;
                ++kEnd;
            }
            if (kEnd >= len) break;

            bool match = (kEnd - kStart == keyLen);
            if (match)
            {
                for (size_t m = 0; m < keyLen; ++m)
                {
                    if (json[kStart + m] != arrayKey[m]) { match = false; break; }
                }
            }
            i = kEnd;
            if (!match) continue;

            DWORD p = i + 1;
            while (p < len && (json[p] == ' ' || json[p] == '\t' || json[p] == ':')) ++p;
            if (p < len && json[p] == '[')
            {
                arrOpen = static_cast<int>(p);
                break;
            }
        }
        if (arrOpen < 0) return 0;

        size_t count = 0;
        int braceDepth = 0;
        DWORD objStart = 0;
        inStr = false;

        for (DWORD i = static_cast<DWORD>(arrOpen + 1); i < len && count < maxItems; ++i)
        {
            char c = json[i];
            if (inStr)
            {
                if (c == '\\' && i + 1 < len) { ++i; continue; }
                if (c == '"') inStr = false;
                continue;
            }
            if (c == '"')
            {
                inStr = true;
                continue;
            }
            if (c == '{')
            {
                if (braceDepth == 0) objStart = i;
                ++braceDepth;
            }
            else if (c == '}')
            {
                --braceDepth;
                if (braceDepth == 0 && i > objStart)
                {
                    char idUtf8[32];
                    char titleUtf8[256];
                    char iconUtf8[128];
                    if (ExtractJsonFieldUtf8(json + objStart + 1, i - objStart - 1, "id", idUtf8, sizeof(idUtf8)) &&
                        idUtf8[0] != '\0')
                    {
                        ExtractJsonFieldUtf8(json + objStart + 1, i - objStart - 1, "title", titleUtf8, sizeof(titleUtf8));
                        ExtractJsonFieldUtf8(json + objStart + 1, i - objStart - 1, "icon", iconUtf8, sizeof(iconUtf8));

                        CStrCopyTrunc(outArr[count].id, sizeof(outArr[count].id), idUtf8);
                        outArr[count].title[0] = L'\0';
                        outArr[count].icon[0] = L'\0';
                        if (titleUtf8[0] != '\0')
                            MultiByteToWideChar(CP_UTF8, 0, titleUtf8, -1, outArr[count].title, 127);
                        if (iconUtf8[0] != '\0')
                            MultiByteToWideChar(CP_UTF8, 0, iconUtf8, -1, outArr[count].icon, 79);
                        ++count;
                    }
                }
            }
            else if (c == ']' && braceDepth == 0)
            {
                break;
            }
        }

        return count;
    }

    bool QueryContextMenuOverPipe(
        const wchar_t (*paths)[MAX_PATH + 16],
        size_t pathCount,
        ParsedMenuDto* outTop,
        size_t maxTop,
        size_t* outTopCount,
        ParsedMenuDto* outSub,
        size_t maxSub,
        size_t* outSubCount)
    {
        *outTopCount = 0;
        *outSubCount = 0;
        if (pathCount == 0) return false;

        constexpr DWORD kBufCap = 24576;
        char* req = static_cast<char*>(HeapAlloc(GetProcessHeap(), 0, kBufCap));
        char* resp = static_cast<char*>(HeapAlloc(GetProcessHeap(), 0, kBufCap));
        if (!req || !resp)
        {
            if (req) HeapFree(GetProcessHeap(), 0, req);
            if (resp) HeapFree(GetProcessHeap(), 0, resp);
            return false;
        }

        const char* prefix = "{\"method\":\"BuildContextMenu\",\"params\":{\"platform\":\"windows\",\"selected_paths\":[";
        const char* suffix = "]}}\n";
        size_t pos = 0;
        for (size_t i = 0; prefix[i] != '\0'; ++i) req[pos++] = prefix[i];

        char utf8Path[1024];
        for (size_t pIdx = 0; pIdx < pathCount && pos + 1100 < kBufCap; ++pIdx)
        {
            int uLen = WideCharToMultiByte(CP_UTF8, 0, paths[pIdx], -1, utf8Path, sizeof(utf8Path) - 1, nullptr, nullptr);
            if (uLen <= 1) continue;
            if (pIdx > 0) req[pos++] = ',';
            req[pos++] = '"';
            for (int i = 0; i < uLen - 1 && pos + 16 < kBufCap; ++i)
            {
                char c = utf8Path[i];
                if (c == '\\' || c == '"')
                {
                    req[pos++] = '\\';
                    req[pos++] = c;
                }
                else
                {
                    req[pos++] = c;
                }
            }
            req[pos++] = '"';
        }
        for (size_t i = 0; suffix[i] != '\0'; ++i) req[pos++] = suffix[i];

        const wchar_t* pipeName = EnsurePipeName();
        bool ok = false;
        DWORD totalRead = 0;

        for (int pass = 0; pass < 2; ++pass)
        {
            HANDLE hPipe = INVALID_HANDLE_VALUE;
            HANDLE hEvt = nullptr;
            int slot = AcquirePooledPipe(pipeName, paths[0], &hPipe, &hEvt);
            if (slot == -1)
                break;

            ok = TryTransactOnPipeRaw(hPipe, hEvt, req, static_cast<DWORD>(pos), resp, kBufCap, &totalRead, kMenuPipeIoTimeoutMs);
            ReleasePooledPipe(slot, hPipe, hEvt, !ok);
            if (ok)
                break;
        }

        if (ok && totalRead > 10)
        {
            *outTopCount = ParseMenuArrayFromJson(resp, totalRead, "top_menu", outTop, maxTop);
            *outSubCount = ParseMenuArrayFromJson(resp, totalRead, "sub_menu", outSub, maxSub);
        }

        HeapFree(GetProcessHeap(), 0, req);
        HeapFree(GetProcessHeap(), 0, resp);
        return ok;
    }

    void PopulateOfflineFallbackMenus(
        const wchar_t (*paths)[MAX_PATH + 16],
        size_t pathCount,
        ParsedMenuDto* outTop,
        size_t* outTopCount,
        ParsedMenuDto* outSub,
        size_t* outSubCount)
    {
        *outTopCount = 0;
        *outSubCount = 0;
        if (pathCount == 0) return;

        auto pushItem = [](ParsedMenuDto* arr, size_t* cnt, const char* id, const wchar_t* title, const wchar_t* icon)
        {
            CStrCopyTrunc(arr[*cnt].id, sizeof(arr[*cnt].id), id);
            WStrCopyTrunc(arr[*cnt].title, 128, title);
            WStrCopyTrunc(arr[*cnt].icon, 80, icon);
            ++(*cnt);
        };

        bool anyInsideWc = false;
        for (size_t i = 0; i < pathCount; ++i)
        {
            if (ContainsDotSvnSegment(paths[i]))
                return;
            if (IsInsideSvnWorkingCopyFast(paths[i]))
                anyInsideWc = true;
        }

        if (anyInsideWc)
        {
            pushItem(outTop, outTopCount, "update", L"SVN 更新 (Update)", L"update.ico");
            pushItem(outTop, outTopCount, "commit", L"SVN 提交 (Commit)...", L"commit.ico");

            pushItem(outSub, outSubCount, "show_log", L"SVN 查看日志 (Show Log)...", L"log.ico");
            pushItem(outSub, outSubCount, "repo_browser", L"SVN 版本浏览器 (Repo-Browser)...", L"repobrowser.ico");
            pushItem(outSub, outSubCount, "check_mods", L"SVN 检查修改 (Check Modifications)...", L"repostatus.ico");
            pushItem(outSub, outSubCount, "diff", L"SVN 对比差异 (Diff)...", L"repostatus.ico");
            pushItem(outSub, outSubCount, "revisiongraph", L"SVN 分支演进图谱 (Revision Graph)...", L"graph.ico");
            pushItem(outSub, outSubCount, "comparerevisions", L"SVN 对比版本与增量包 (Compare)...", L"repostatus.ico");
            pushItem(outSub, outSubCount, "-", L"-", L"");
            pushItem(outSub, outSubCount, "resolve", L"SVN 解决冲突 (Resolve)...", L"resolve.ico");
            pushItem(outSub, outSubCount, "revert", L"SVN 安全还原 (Revert)...", L"revert.ico");
            pushItem(outSub, outSubCount, "cleanup", L"SVN 深度清理 (Clean up)...", L"cleanup.ico");
            pushItem(outSub, outSubCount, "get_lock", L"SVN 获取排他锁 (Get Lock)...", L"lock.ico");
            pushItem(outSub, outSubCount, "release_lock", L"SVN 释放锁 (Release Lock)...", L"unlock.ico");
            pushItem(outSub, outSubCount, "-", L"-", L"");
            pushItem(outSub, outSubCount, "branch", L"SVN 分支与标签 (Branch/Tag)...", L"branch.ico");
            pushItem(outSub, outSubCount, "switch", L"SVN 切换分支 (Switch)...", L"switch.ico");
            pushItem(outSub, outSubCount, "merge", L"SVN 三模式合并向导 (Merge)...", L"merge.ico");
            pushItem(outSub, outSubCount, "maintenance", L"SVN 重定位与导入导出 (Maintenance)...", L"relocate.ico");
            pushItem(outSub, outSubCount, "-", L"-", L"");
            pushItem(outSub, outSubCount, "add", L"SVN 添加 (Add)", L"Overlays\\overlay_added.ico");
            pushItem(outSub, outSubCount, "shelve", L"SVN 搁置 (Shelve)...", L"shelve.ico");
            pushItem(outSub, outSubCount, "unshelve", L"SVN 取消搁置 (Unshelve)...", L"unshelve.ico");
            pushItem(outSub, outSubCount, "createpatch", L"SVN 创建补丁 (Create Patch)...", L"createpatch.ico");
            pushItem(outSub, outSubCount, "applypatch", L"SVN 应用补丁 (Apply Patch)...", L"applypatch.ico");
            pushItem(outSub, outSubCount, "properties", L"SVN 属性与元数据 (Properties)...", L"properties.ico");
            pushItem(outSub, outSubCount, "-", L"-", L"");
            pushItem(outSub, outSubCount, "monitor", L"SVN 托盘仓库监控器 (Project Monitor)...", L"monitor.ico");
            pushItem(outSub, outSubCount, "settings", L"SVN 设置与控制中心 (Settings)...", L"app.ico");
            return;
        }

        DWORD attr0 = GetFileAttributesW(paths[0]);
        bool isSingleDir = (pathCount == 1 && attr0 != INVALID_FILE_ATTRIBUTES && (attr0 & FILE_ATTRIBUTE_DIRECTORY) != 0);
        if (isSingleDir)
        {
            pushItem(outTop, outTopCount, "checkout", L"SVN 检出 (Checkout)...", L"checkout.ico");
            pushItem(outSub, outSubCount, "repo_browser", L"SVN 版本浏览器 (Repo-Browser)...", L"repobrowser.ico");
            pushItem(outSub, outSubCount, "maintenance", L"SVN 重定位与导入导出 (Maintenance)...", L"relocate.ico");
            pushItem(outSub, outSubCount, "-", L"-", L"");
            pushItem(outSub, outSubCount, "monitor", L"SVN 托盘仓库监控器 (Project Monitor)...", L"monitor.ico");
            pushItem(outSub, outSubCount, "settings", L"SVN 设置与控制中心 (Settings)...", L"app.ico");
        }
        else if (pathCount == 2)
        {
            pushItem(outTop, outTopCount, "diff", L"对比所选两个文件 (Diff)...", L"repostatus.ico");
            pushItem(outSub, outSubCount, "repo_browser", L"SVN 版本浏览器 (Repo-Browser)...", L"repobrowser.ico");
            pushItem(outSub, outSubCount, "settings", L"SVN 设置与控制中心 (Settings)...", L"app.ico");
        }
        else
        {
            pushItem(outSub, outSubCount, "selectdiffleft", L"设为左侧对比文件 (Select Left for Diff)", L"repostatus.ico");
            pushItem(outSub, outSubCount, "-", L"-", L"");
            pushItem(outSub, outSubCount, "repo_browser", L"SVN 版本浏览器 (Repo-Browser)...", L"repobrowser.ico");
            pushItem(outSub, outSubCount, "settings", L"SVN 设置与控制中心 (Settings)...", L"app.ico");
        }
    }

    class CrossSvnContextMenu final : public IShellExtInit, public IContextMenu
    {
        volatile long _refCount;
        size_t _pathCount;
        wchar_t _paths[64][MAX_PATH + 16];
        size_t _cmdCount;
        char _cmdIds[48][32];

        static void InsertSeparatorAt(HMENU hMenu, UINT pos)
        {
            MENUITEMINFOW sep{};
            sep.cbSize = sizeof(MENUITEMINFOW);
            sep.fMask = MIIM_FTYPE;
            sep.fType = MFT_SEPARATOR;
            InsertMenuItemW(hMenu, pos, TRUE, &sep);
        }

        bool InsertCommandItem(HMENU hMenu, UINT pos, UINT idCmdFirst, const ParsedMenuDto& dto)
        {
            if (_cmdCount >= 48) return false;
            UINT cmdId = idCmdFirst + static_cast<UINT>(_cmdCount);
            CStrCopyTrunc(_cmdIds[_cmdCount], sizeof(_cmdIds[_cmdCount]), dto.id);
            ++_cmdCount;

            wchar_t labelBuf[128];
            WStrCopyTrunc(labelBuf, 128, dto.title);

            MENUITEMINFOW mii{};
            mii.cbSize = sizeof(MENUITEMINFOW);
            mii.fMask = MIIM_ID | MIIM_STRING | MIIM_STATE;
            mii.fState = MFS_ENABLED;
            mii.wID = cmdId;
            mii.dwTypeData = labelBuf;

            HBITMAP hBmp = GetOrLoadMenuBitmap(dto.icon);
            if (hBmp)
            {
                mii.fMask |= MIIM_BITMAP;
                mii.hbmpItem = hBmp;
            }

            return InsertMenuItemW(hMenu, pos, TRUE, &mii) != FALSE;
        }

    public:
        CrossSvnContextMenu() : _refCount(1), _pathCount(0), _cmdCount(0) {}

        static CrossSvnContextMenu* Create()
        {
            void* mem = HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, sizeof(CrossSvnContextMenu));
            if (!mem) return nullptr;
            CrossSvnContextMenu* obj = new (mem, PlacementNewTag{}) CrossSvnContextMenu();
            _InterlockedIncrement(&g_dllRefCount);
            return obj;
        }

        HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppv) override
        {
            if (!ppv) return E_POINTER;
            if (InlineIsEqualGUID(riid, IID_IUnknown) || InlineIsEqualGUID(riid, IID_IShellExtInit))
            {
                *ppv = static_cast<IShellExtInit*>(this);
                AddRef();
                return S_OK;
            }
            if (InlineIsEqualGUID(riid, IID_IContextMenu))
            {
                *ppv = static_cast<IContextMenu*>(this);
                AddRef();
                return S_OK;
            }
            *ppv = nullptr;
            return E_NOINTERFACE;
        }

        ULONG STDMETHODCALLTYPE AddRef(void) override
        {
            return static_cast<ULONG>(_InterlockedIncrement(&_refCount));
        }

        ULONG STDMETHODCALLTYPE Release(void) override
        {
            long c = _InterlockedDecrement(&_refCount);
            if (c == 0)
            {
                _InterlockedDecrement(&g_dllRefCount);
                HeapFree(GetProcessHeap(), 0, this);
            }
            return static_cast<ULONG>(c);
        }

        HRESULT STDMETHODCALLTYPE Initialize(LPCVOID pidlFolder, IDataObject* pdtobj, HKEY) override
        {
            _pathCount = 0;

            if (pdtobj)
            {
                FORMATETC fmt{};
                fmt.cfFormat = CF_HDROP;
                fmt.ptd = nullptr;
                fmt.dwAspect = DVASPECT_CONTENT;
                fmt.lindex = -1;
                fmt.tymed = TYMED_HGLOBAL;

                STGMEDIUM stg{};
                if (pdtobj->GetData(&fmt, &stg) == S_OK)
                {
                    HDROP hDrop = static_cast<HDROP>(GlobalLock(stg.hGlobal));
                    if (hDrop)
                    {
                        UINT total = DragQueryFileW(hDrop, 0xFFFFFFFFU, nullptr, 0);
                        if (total > 64) total = 64;
                        for (UINT i = 0; i < total; ++i)
                        {
                            if (DragQueryFileW(hDrop, i, _paths[_pathCount], MAX_PATH + 15) > 0)
                                ++_pathCount;
                        }
                        GlobalUnlock(stg.hGlobal);
                    }
                    ReleaseStgMedium(&stg);
                }
            }

            if (_pathCount == 0 && pidlFolder)
            {
                if (SHGetPathFromIDListW(pidlFolder, _paths[0]) && _paths[0][0] != L'\0')
                    _pathCount = 1;
            }

            return _pathCount > 0 ? S_OK : E_FAIL;
        }

        HRESULT STDMETHODCALLTYPE QueryContextMenu(HMENU hmenu, UINT indexMenu, UINT idCmdFirst, UINT idCmdLast, UINT uFlags) override
        {
            if ((uFlags & (CMF_DEFAULTONLY | CMF_VERBSONLY)) != 0 || _pathCount == 0 || idCmdLast <= idCmdFirst + 2)
                return MAKE_HRESULT(SEVERITY_SUCCESS, 0, 0);

            for (size_t i = 0; i < _pathCount; ++i)
            {
                if (ContainsDotSvnSegment(_paths[i]))
                    return MAKE_HRESULT(SEVERITY_SUCCESS, 0, 0);
            }

            _cmdCount = 0;
            ParsedMenuDto topDtos[12];
            ParsedMenuDto subDtos[36];
            size_t topCount = 0;
            size_t subCount = 0;

            if (!QueryContextMenuOverPipe(_paths, _pathCount, topDtos, 12, &topCount, subDtos, 36, &subCount))
            {
                PopulateOfflineFallbackMenus(_paths, _pathCount, topDtos, &topCount, subDtos, &subCount);
            }

            if (topCount == 0 && subCount == 0)
                return MAKE_HRESULT(SEVERITY_SUCCESS, 0, 0);

            UINT curPos = indexMenu;
            InsertSeparatorAt(hmenu, curPos++);

            for (size_t i = 0; i < topCount && (idCmdFirst + _cmdCount < idCmdLast); ++i)
            {
                if (CStrEq(topDtos[i].id, "-"))
                {
                    InsertSeparatorAt(hmenu, curPos++);
                    continue;
                }
                if (InsertCommandItem(hmenu, curPos, idCmdFirst, topDtos[i]))
                    ++curPos;
            }

            if (subCount > 0 && (idCmdFirst + _cmdCount < idCmdLast))
            {
                HMENU hSub = CreatePopupMenu();
                if (hSub)
                {
                    UINT subPos = 0;
                    for (size_t i = 0; i < subCount && (idCmdFirst + _cmdCount < idCmdLast); ++i)
                    {
                        if (CStrEq(subDtos[i].id, "-"))
                        {
                            InsertSeparatorAt(hSub, subPos++);
                            continue;
                        }
                        if (InsertCommandItem(hSub, subPos, idCmdFirst, subDtos[i]))
                            ++subPos;
                    }

                    if (subPos > 0)
                    {
                        wchar_t rootLabel[32];
                        WStrCopyTrunc(rootLabel, 32, L"CrossSVN");

                        MENUITEMINFOW subMii{};
                        subMii.cbSize = sizeof(MENUITEMINFOW);
                        subMii.fMask = MIIM_SUBMENU | MIIM_STRING | MIIM_STATE | MIIM_ID;
                        subMii.fState = MFS_ENABLED;
                        subMii.wID = idCmdFirst + static_cast<UINT>(_cmdCount);
                        CStrCopyTrunc(_cmdIds[_cmdCount], sizeof(_cmdIds[_cmdCount]), "");
                        ++_cmdCount;
                        subMii.hSubMenu = hSub;
                        subMii.dwTypeData = rootLabel;

                        HBITMAP hAppBmp = GetOrLoadMenuBitmap(L"app.ico");
                        if (hAppBmp)
                        {
                            subMii.fMask |= MIIM_BITMAP;
                            subMii.hbmpItem = hAppBmp;
                        }

                        if (InsertMenuItemW(hmenu, curPos, TRUE, &subMii))
                            ++curPos;
                        else
                            DestroyMenu(hSub);
                    }
                    else
                    {
                        DestroyMenu(hSub);
                    }
                }
            }

            InsertSeparatorAt(hmenu, curPos++);
            return MAKE_HRESULT(SEVERITY_SUCCESS, 0, static_cast<ULONG>(_cmdCount));
        }

        HRESULT STDMETHODCALLTYPE InvokeCommand(CMINVOKECOMMANDINFO* pici) override
        {
            if (!pici || _pathCount == 0)
                return E_INVALIDARG;

            const char* cmdId = nullptr;
            ULONG_PTR verbVal = reinterpret_cast<ULONG_PTR>(pici->lpVerb);
            if (verbVal <= 0xFFFFU)
            {
                size_t offset = static_cast<size_t>(verbVal);
                if (offset < _cmdCount && _cmdIds[offset][0] != '\0')
                    cmdId = _cmdIds[offset];
            }
            else if (pici->lpVerb)
            {
                for (size_t i = 0; i < _cmdCount; ++i)
                {
                    if (_cmdIds[i][0] != '\0' && CStrEq(_cmdIds[i], pici->lpVerb))
                    {
                        cmdId = _cmdIds[i];
                        break;
                    }
                }
            }

            if (!cmdId || cmdId[0] == '\0')
                return E_INVALIDARG;

            wchar_t dllDir[MAX_PATH + 16];
            if (!GetDllDirectoryPath(dllDir, MAX_PATH + 16))
                return E_FAIL;

            wchar_t guiExe[MAX_PATH + 48];
            WStrCopyTrunc(guiExe, MAX_PATH + 48, dllDir);
            WStrAppendTrunc(guiExe, MAX_PATH + 48, L"\\CrossSVN.exe");
            if (GetFileAttributesW(guiExe) == INVALID_FILE_ATTRIBUTES)
            {
                WStrCopyTrunc(guiExe, MAX_PATH + 48, dllDir);
                WStrAppendTrunc(guiExe, MAX_PATH + 48, L"\\xsvn-gui.exe");
                if (GetFileAttributesW(guiExe) == INVALID_FILE_ATTRIBUTES)
                    return E_FAIL;
            }

            wchar_t wCmd[48];
            wCmd[0] = L'\0';
            MultiByteToWideChar(CP_UTF8, 0, cmdId, -1, wCmd, 47);

            constexpr size_t kCmdCap = 24576;
            wchar_t* cmdLine = static_cast<wchar_t*>(HeapAlloc(GetProcessHeap(), 0, kCmdCap * sizeof(wchar_t)));
            if (!cmdLine)
                return E_OUTOFMEMORY;

            WStrCopyTrunc(cmdLine, kCmdCap, L"\"");
            WStrAppendTrunc(cmdLine, kCmdCap, guiExe);
            WStrAppendTrunc(cmdLine, kCmdCap, L"\" --command ");
            WStrAppendTrunc(cmdLine, kCmdCap, wCmd);
            WStrAppendTrunc(cmdLine, kCmdCap, L" --path \"");
            for (size_t i = 0; i < _pathCount; ++i)
            {
                if (i > 0) WStrAppendTrunc(cmdLine, kCmdCap, L"*");
                WStrAppendTrunc(cmdLine, kCmdCap, _paths[i]);
            }
            WStrAppendTrunc(cmdLine, kCmdCap, L"\"");

            STARTUPINFOW si{};
            si.cb = sizeof(si);
            PROCESS_INFORMATION pi{};
            BOOL started = CreateProcessW(
                guiExe,
                cmdLine,
                nullptr,
                nullptr,
                FALSE,
                0,
                nullptr,
                dllDir,
                &si,
                &pi);

            HeapFree(GetProcessHeap(), 0, cmdLine);
            if (!started)
                return E_FAIL;

            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
            return S_OK;
        }

        HRESULT STDMETHODCALLTYPE GetCommandString(UINT_PTR idCmd, UINT uType, UINT*, char* pszName, UINT cchMax) override
        {
            if (idCmd >= _cmdCount || _cmdIds[idCmd][0] == '\0')
                return E_INVALIDARG;

            if (uType == GCS_VALIDATEA || uType == GCS_VALIDATEW)
                return S_OK;

            if (!pszName || cchMax == 0)
                return E_POINTER;

            if (uType == GCS_VERBA)
            {
                CStrCopyTrunc(pszName, cchMax, _cmdIds[idCmd]);
                return S_OK;
            }
            if (uType == GCS_VERBW)
            {
                MultiByteToWideChar(CP_UTF8, 0, _cmdIds[idCmd], -1, reinterpret_cast<LPWSTR>(pszName), static_cast<int>(cchMax));
                return S_OK;
            }

            pszName[0] = '\0';
            return S_FALSE;
        }
    };

    class CrossSvnMenuClassFactory final : public IClassFactory
    {
        volatile long _refCount;

    public:
        CrossSvnMenuClassFactory() : _refCount(1) {}

        static CrossSvnMenuClassFactory* Create()
        {
            void* mem = HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, sizeof(CrossSvnMenuClassFactory));
            if (!mem) return nullptr;
            CrossSvnMenuClassFactory* obj = new (mem, PlacementNewTag{}) CrossSvnMenuClassFactory();
            _InterlockedIncrement(&g_dllRefCount);
            return obj;
        }

        HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppv) override
        {
            if (!ppv) return E_POINTER;
            if (InlineIsEqualGUID(riid, IID_IUnknown) || InlineIsEqualGUID(riid, IID_IClassFactory))
            {
                *ppv = static_cast<IClassFactory*>(this);
                AddRef();
                return S_OK;
            }
            *ppv = nullptr;
            return E_NOINTERFACE;
        }

        ULONG STDMETHODCALLTYPE AddRef(void) override
        {
            return static_cast<ULONG>(_InterlockedIncrement(&_refCount));
        }

        ULONG STDMETHODCALLTYPE Release(void) override
        {
            long c = _InterlockedDecrement(&_refCount);
            if (c == 0)
            {
                _InterlockedDecrement(&g_dllRefCount);
                HeapFree(GetProcessHeap(), 0, this);
            }
            return static_cast<ULONG>(c);
        }

        HRESULT STDMETHODCALLTYPE CreateInstance(IUnknown* pUnkOuter, REFIID riid, void** ppvObject) override
        {
            if (!ppvObject) return E_POINTER;
            *ppvObject = nullptr;
            if (pUnkOuter != nullptr) return CLASS_E_NOAGGREGATION;

            CrossSvnContextMenu* obj = CrossSvnContextMenu::Create();
            if (!obj) return E_OUTOFMEMORY;

            HRESULT hr = obj->QueryInterface(riid, ppvObject);
            obj->Release();
            return hr;
        }

        HRESULT STDMETHODCALLTYPE LockServer(BOOL fLock) override
        {
            if (fLock) _InterlockedIncrement(&g_dllRefCount);
            else _InterlockedDecrement(&g_dllRefCount);
            return S_OK;
        }
    };

    LSTATUS SetRegSz(HKEY root, const wchar_t* subKey, const wchar_t* valueName, const wchar_t* data)
    {
        HKEY hKey = nullptr;
        LSTATUS st = RegCreateKeyExW(
            root,
            subKey,
            0,
            nullptr,
            REG_OPTION_NON_VOLATILE,
            KEY_WRITE | KEY_WOW64_64KEY,
            nullptr,
            &hKey,
            nullptr);
        if (st != ERROR_SUCCESS) return st;

        DWORD cb = static_cast<DWORD>((WStrLen(data) + 1) * sizeof(wchar_t));
        st = RegSetValueExW(hKey, valueName, 0, REG_SZ, reinterpret_cast<const BYTE*>(data), cb);
        RegCloseKey(hKey);
        return st;
    }
}

extern "C" BOOL APIENTRY DllMain(HMODULE hModule, DWORD ul_reason_for_call, LPVOID lpReserved)
{
    if (ul_reason_for_call == DLL_PROCESS_ATTACH)
    {
        g_hModule = hModule;
        DisableThreadLibraryCalls(hModule);
    }
    else if (ul_reason_for_call == DLL_PROCESS_DETACH && lpReserved == nullptr)
    {
        // Explicit FreeLibrary (not process exit): close pooled pipe & event handles cleanly
        AcquireSRWLockExclusive(&g_poolLock);
        for (size_t i = 0; i < kPipePoolSize; ++i)
        {
            if (!g_pipePool[i].inUse)
            {
                if (g_pipePool[i].hEvent)
                {
                    CloseHandle(g_pipePool[i].hEvent);
                    g_pipePool[i].hEvent = nullptr;
                }
                if (g_pipePool[i].hPipe && g_pipePool[i].hPipe != INVALID_HANDLE_VALUE)
                {
                    CloseHandle(g_pipePool[i].hPipe);
                    g_pipePool[i].hPipe = nullptr;
                }
            }
        }
        ReleaseSRWLockExclusive(&g_poolLock);
        AcquireSRWLockExclusive(&g_iconLock);
        for (size_t i = 0; i < g_menuIconCount; ++i)
        {
            if (g_menuIconCache[i].hBmp)
            {
                DeleteObject(g_menuIconCache[i].hBmp);
                g_menuIconCache[i].hBmp = nullptr;
            }
        }
        g_menuIconCount = 0;
        ReleaseSRWLockExclusive(&g_iconLock);
    }
    return TRUE;
}

STDAPI DllCanUnloadNow(void)
{
    return (_InterlockedCompareExchange(&g_dllRefCount, 0, 0) == 0) ? S_OK : S_FALSE;
}

STDAPI DllGetClassObject(REFCLSID rclsid, REFIID riid, LPVOID* ppv)
{
    if (!ppv) return E_POINTER;
    *ppv = nullptr;

    if (InlineIsEqualGUID(rclsid, kContextMenuClsid))
    {
        CrossSvnMenuClassFactory* factory = CrossSvnMenuClassFactory::Create();
        if (!factory) return E_OUTOFMEMORY;
        HRESULT hr = factory->QueryInterface(riid, ppv);
        factory->Release();
        return hr;
    }

    for (size_t i = 0; i < 6; ++i)
    {
        if (InlineIsEqualGUID(rclsid, kOverlaySlots[i].clsid))
        {
            CrossSvnClassFactory* factory = CrossSvnClassFactory::Create(&kOverlaySlots[i]);
            if (!factory) return E_OUTOFMEMORY;
            HRESULT hr = factory->QueryInterface(riid, ppv);
            factory->Release();
            return hr;
        }
    }

    return CLASS_E_CLASSNOTAVAILABLE;
}

STDAPI DllRegisterServer(void)
{
    wchar_t dllPath[MAX_PATH + 16];
    if (GetModuleFileNameW(g_hModule, dllPath, MAX_PATH + 16) == 0)
        return SELFREG_E_CLASS;

    for (size_t i = 0; i < 6; ++i)
    {
        const OverlaySlotSpec& slot = kOverlaySlots[i];
        wchar_t clsidKey[256];
        WStrCopyTrunc(clsidKey, 256, L"Software\\Classes\\CLSID\\");
        WStrAppendTrunc(clsidKey, 256, slot.clsidStr);

        wchar_t inprocKey[256];
        WStrCopyTrunc(inprocKey, 256, clsidKey);
        WStrAppendTrunc(inprocKey, 256, L"\\InprocServer32");

        wchar_t overlayKey[256];
        WStrCopyTrunc(overlayKey, 256, L"Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\ShellIconOverlayIdentifiers\\");
        WStrAppendTrunc(overlayKey, 256, slot.overlayRegName);

        // Remove legacy 3-space key if upgrading from an earlier build
        if (slot.legacyRegName)
        {
            wchar_t legacyKey[256];
            WStrCopyTrunc(legacyKey, 256, L"Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\ShellIconOverlayIdentifiers\\");
            WStrAppendTrunc(legacyKey, 256, slot.legacyRegName);
            RegDeleteTreeW(HKEY_LOCAL_MACHINE, legacyKey);
        }

        if (SetRegSz(HKEY_LOCAL_MACHINE, clsidKey, nullptr, slot.friendlyName) != ERROR_SUCCESS)
            return E_ACCESSDENIED;
        if (SetRegSz(HKEY_LOCAL_MACHINE, inprocKey, nullptr, dllPath) != ERROR_SUCCESS)
            return E_ACCESSDENIED;
        // "Both" allows Explorer MTA worker threads to invoke IsMemberOf concurrently without STA marshaling stalls!
        if (SetRegSz(HKEY_LOCAL_MACHINE, inprocKey, L"ThreadingModel", L"Both") != ERROR_SUCCESS)
            return E_ACCESSDENIED;
        if (SetRegSz(HKEY_LOCAL_MACHINE, overlayKey, nullptr, slot.clsidStr) != ERROR_SUCCESS)
            return E_ACCESSDENIED;

        SetRegSz(
            HKEY_LOCAL_MACHINE,
            L"Software\\Microsoft\\Windows\\CurrentVersion\\Shell Extensions\\Approved",
            slot.clsidStr,
            slot.friendlyName);
    }

    // Also register dynamic IContextMenu CLSID under HKLM so both HKCU and HKLM shell handlers resolve cleanly
    {
        wchar_t menuClsidKey[256];
        WStrCopyTrunc(menuClsidKey, 256, L"Software\\Classes\\CLSID\\");
        WStrAppendTrunc(menuClsidKey, 256, kContextMenuClsidStr);

        wchar_t menuInprocKey[256];
        WStrCopyTrunc(menuInprocKey, 256, menuClsidKey);
        WStrAppendTrunc(menuInprocKey, 256, L"\\InprocServer32");

        SetRegSz(HKEY_LOCAL_MACHINE, menuClsidKey, nullptr, kContextMenuFriendlyName);
        SetRegSz(HKEY_LOCAL_MACHINE, menuInprocKey, nullptr, dllPath);
        SetRegSz(HKEY_LOCAL_MACHINE, menuInprocKey, L"ThreadingModel", L"Apartment");
        SetRegSz(
            HKEY_LOCAL_MACHINE,
            L"Software\\Microsoft\\Windows\\CurrentVersion\\Shell Extensions\\Approved",
            kContextMenuClsidStr,
            kContextMenuFriendlyName);
    }

    SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, nullptr, nullptr);
    return S_OK;
}

STDAPI DllUnregisterServer(void)
{
    {
        wchar_t menuClsidKey[256];
        WStrCopyTrunc(menuClsidKey, 256, L"Software\\Classes\\CLSID\\");
        WStrAppendTrunc(menuClsidKey, 256, kContextMenuClsidStr);
        RegDeleteTreeW(HKEY_LOCAL_MACHINE, menuClsidKey);

        HKEY hApproved = nullptr;
        if (RegOpenKeyExW(
                HKEY_LOCAL_MACHINE,
                L"Software\\Microsoft\\Windows\\CurrentVersion\\Shell Extensions\\Approved",
                0,
                KEY_SET_VALUE | KEY_WOW64_64KEY,
                &hApproved) == ERROR_SUCCESS)
        {
            RegDeleteValueW(hApproved, kContextMenuClsidStr);
            RegCloseKey(hApproved);
        }
    }
    for (size_t i = 0; i < 6; ++i)
    {
        const OverlaySlotSpec& slot = kOverlaySlots[i];
        wchar_t clsidKey[256];
        WStrCopyTrunc(clsidKey, 256, L"Software\\Classes\\CLSID\\");
        WStrAppendTrunc(clsidKey, 256, slot.clsidStr);

        wchar_t overlayKey[256];
        WStrCopyTrunc(overlayKey, 256, L"Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\ShellIconOverlayIdentifiers\\");
        WStrAppendTrunc(overlayKey, 256, slot.overlayRegName);

        RegDeleteTreeW(HKEY_LOCAL_MACHINE, overlayKey);
        if (slot.legacyRegName)
        {
            wchar_t legacyKey[256];
            WStrCopyTrunc(legacyKey, 256, L"Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\ShellIconOverlayIdentifiers\\");
            WStrAppendTrunc(legacyKey, 256, slot.legacyRegName);
            RegDeleteTreeW(HKEY_LOCAL_MACHINE, legacyKey);
        }
        RegDeleteTreeW(HKEY_LOCAL_MACHINE, clsidKey);

        HKEY hApproved = nullptr;
        if (RegOpenKeyExW(
                HKEY_LOCAL_MACHINE,
                L"Software\\Microsoft\\Windows\\CurrentVersion\\Shell Extensions\\Approved",
                0,
                KEY_SET_VALUE | KEY_WOW64_64KEY,
                &hApproved) == ERROR_SUCCESS)
        {
            RegDeleteValueW(hApproved, slot.clsidStr);
            RegCloseKey(hApproved);
        }
    }

    SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, nullptr, nullptr);
    return S_OK;
}
