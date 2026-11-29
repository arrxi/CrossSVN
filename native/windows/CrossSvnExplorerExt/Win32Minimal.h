#pragma once
// Self-contained frozen Win64 ABI declarations for CrossSVN Shell Icon Overlay & Dynamic Context Menu COM Server.
// Allows building CrossSvnShellExt.dll with bare MSVC cl.exe + link.exe even without Windows Kits C++ SDK installed.

typedef int BOOL;
typedef unsigned char BYTE;
typedef unsigned short WORD;
typedef unsigned int UINT;
typedef unsigned long DWORD;
typedef long LONG;
typedef unsigned long ULONG;
typedef long long LONGLONG;
typedef unsigned long long ULONGLONG;
typedef long HRESULT;
typedef LONG LSTATUS;
typedef void* HANDLE;
typedef void* HMODULE;
typedef void* HINSTANCE;
typedef void* HKEY;
typedef void* HWND;
typedef void* HMENU;
typedef void* HBITMAP;
typedef void* HICON;
typedef void* HDC;
typedef void* HGDIOBJ;
typedef void* HBRUSH;
typedef void* HDROP;
typedef void* LPVOID;
typedef const void* LPCVOID;
typedef char* LPSTR;
typedef const char* LPCSTR;
typedef wchar_t WCHAR;
typedef WCHAR* LPWSTR;
typedef const WCHAR* LPCWSTR;
typedef unsigned long long ULONG_PTR;
typedef unsigned long long UINT_PTR;
typedef unsigned long long SIZE_T;
typedef long long LONG_PTR;
typedef WORD CLIPFORMAT;

#define TRUE 1
#define FALSE 0
#define MAX_PATH 260
#define UNLEN 256
#define INVALID_HANDLE_VALUE ((HANDLE)(LONG_PTR)-1)

#define WINAPI __stdcall
#define STDMETHODCALLTYPE __stdcall
#define APIENTRY __stdcall
#define STDAPI extern "C" HRESULT __stdcall

#define S_OK ((HRESULT)0L)
#define S_FALSE ((HRESULT)1L)
#define E_NOTIMPL ((HRESULT)0x80004001L)
#define E_NOINTERFACE ((HRESULT)0x80004002L)
#define E_POINTER ((HRESULT)0x80004003L)
#define E_FAIL ((HRESULT)0x80004005L)
#define E_INVALIDARG ((HRESULT)0x80070057L)
#define E_ACCESSDENIED ((HRESULT)0x80070005L)
#define E_OUTOFMEMORY ((HRESULT)0x8007000EL)
#define CLASS_E_NOAGGREGATION ((HRESULT)0x80040110L)
#define CLASS_E_CLASSNOTAVAILABLE ((HRESULT)0x80040111L)
#define SELFREG_E_CLASS ((HRESULT)0x80040201L)
#define MAKE_HRESULT(sev, fac, code) ((HRESULT)(((ULONG)(sev) << 31) | ((ULONG)(fac) << 16) | ((ULONG)(code))))
#define SEVERITY_SUCCESS 0

#define DLL_PROCESS_DETACH 0
#define DLL_PROCESS_ATTACH 1
#define CP_UTF8 65001
#define GENERIC_READ 0x80000000UL
#define GENERIC_WRITE 0x40000000UL
#define OPEN_EXISTING 3
#define FILE_FLAG_OVERLAPPED 0x40000000UL
#define INVALID_FILE_ATTRIBUTES ((DWORD)-1)
#define FILE_ATTRIBUTE_DIRECTORY 0x00000010UL
#define ERROR_SUCCESS 0L
#define ERROR_FILE_NOT_FOUND 2UL
#define ERROR_BROKEN_PIPE 109UL
#define ERROR_PIPE_BUSY 231UL
#define ERROR_NO_DATA 232UL
#define ERROR_IO_PENDING 997UL
#define WAIT_OBJECT_0 0x00000000UL
#define CREATE_NO_WINDOW 0x08000000UL
#define DETACHED_PROCESS 0x00000008UL
#define HEAP_ZERO_MEMORY 0x00000008UL

#define HKEY_LOCAL_MACHINE ((HKEY)(ULONG_PTR)((LONG)0x80000002))
#define REG_OPTION_NON_VOLATILE 0x00000000UL
#define KEY_SET_VALUE 0x0002UL
#define KEY_WRITE 0x20006UL
#define KEY_WOW64_64KEY 0x0100UL
#define REG_SZ 1UL

#define SHCNE_ASSOCCHANGED 0x08000000L
#define SHCNF_IDLIST 0x0000U

#define ISIOI_ICONFILE 0x00000001UL
#define ISIOI_ICONINDEX 0x00000002UL

#define CF_HDROP 15
#define DVASPECT_CONTENT 1UL
#define TYMED_HGLOBAL 1UL

#define CMF_NORMAL 0x00000000U
#define CMF_DEFAULTONLY 0x00000001U
#define CMF_VERBSONLY 0x00000002U

#define GCS_VERBA 0x00000000U
#define GCS_HELPTEXTA 0x00000001U
#define GCS_VALIDATEA 0x00000002U
#define GCS_VERBW 0x00000004U
#define GCS_HELPTEXTW 0x00000005U
#define GCS_VALIDATEW 0x00000006U

#define MIIM_STATE 0x00000001U
#define MIIM_ID 0x00000002U
#define MIIM_SUBMENU 0x00000004U
#define MIIM_STRING 0x00000040U
#define MIIM_BITMAP 0x00000080U
#define MIIM_FTYPE 0x00000100U
#define MFT_STRING 0x00000000U
#define MFT_SEPARATOR 0x00000800U
#define MFS_ENABLED 0x00000000U

#define IMAGE_ICON 1U
#define LR_LOADFROMFILE 0x00000010U
#define DI_NORMAL 0x0003U
#define SM_CXSMICON 49
#define SM_CYSMICON 50
#define BI_RGB 0UL
#define DIB_RGB_COLORS 0U

struct GUID
{
    unsigned long Data1;
    unsigned short Data2;
    unsigned short Data3;
    unsigned char Data4[8];
};
typedef const GUID& REFGUID;
typedef const GUID& REFIID;
typedef const GUID& REFCLSID;

inline bool InlineIsEqualGUID(REFGUID a, REFGUID b)
{
    const ULONGLONG* pa = reinterpret_cast<const ULONGLONG*>(&a);
    const ULONGLONG* pb = reinterpret_cast<const ULONGLONG*>(&b);
    return pa[0] == pb[0] && pa[1] == pb[1];
}

static const GUID IID_IUnknown =
    { 0x00000000, 0x0000, 0x0000, { 0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46 } };
static const GUID IID_IClassFactory =
    { 0x00000001, 0x0000, 0x0000, { 0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46 } };
static const GUID IID_IShellIconOverlayIdentifier =
    { 0x0c6c4200, 0xc589, 0x11d0, { 0x99, 0x9a, 0x00, 0xc0, 0x4f, 0xd6, 0x55, 0xe1 } };
static const GUID IID_IShellExtInit =
    { 0x000214e8, 0x0000, 0x0000, { 0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46 } };
static const GUID IID_IContextMenu =
    { 0x000214e4, 0x0000, 0x0000, { 0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46 } };

struct __declspec(novtable) IUnknown
{
    virtual HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppvObject) = 0;
    virtual ULONG STDMETHODCALLTYPE AddRef(void) = 0;
    virtual ULONG STDMETHODCALLTYPE Release(void) = 0;
};

struct __declspec(novtable) IClassFactory : public IUnknown
{
    virtual HRESULT STDMETHODCALLTYPE CreateInstance(IUnknown* pUnkOuter, REFIID riid, void** ppvObject) = 0;
    virtual HRESULT STDMETHODCALLTYPE LockServer(BOOL fLock) = 0;
};

struct __declspec(novtable) IShellIconOverlayIdentifier : public IUnknown
{
    virtual HRESULT STDMETHODCALLTYPE IsMemberOf(LPCWSTR pwszPath, DWORD dwAttrib) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetOverlayInfo(LPWSTR pwszIconFile, int cchMax, int* pIndex, DWORD* pdwFlags) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetPriority(int* pPriority) = 0;
};

struct DVTARGETDEVICE
{
    DWORD tdSize;
    WORD tdDriverNameOffset;
    WORD tdDeviceNameOffset;
    WORD tdPortNameOffset;
    WORD tdExtDevmodeOffset;
    BYTE tdData[1];
};

struct FORMATETC
{
    CLIPFORMAT cfFormat;
    DVTARGETDEVICE* ptd;
    DWORD dwAspect;
    LONG lindex;
    DWORD tymed;
};

struct STGMEDIUM
{
    DWORD tymed;
    union
    {
        HANDLE hGlobal;
        LPWSTR lpszFileName;
        IUnknown* pstm;
        IUnknown* pstg;
    };
    IUnknown* pUnkForRelease;
};

struct __declspec(novtable) IDataObject : public IUnknown
{
    virtual HRESULT STDMETHODCALLTYPE GetData(FORMATETC* pformatetcIn, STGMEDIUM* pmedium) = 0;
};

struct __declspec(novtable) IShellExtInit : public IUnknown
{
    virtual HRESULT STDMETHODCALLTYPE Initialize(LPCVOID pidlFolder, IDataObject* pdtobj, HKEY hkeyProgID) = 0;
};

struct CMINVOKECOMMANDINFO
{
    DWORD cbSize;
    DWORD fMask;
    HWND hwnd;
    LPCSTR lpVerb;
    LPCSTR lpParameters;
    LPCSTR lpDirectory;
    int nShow;
    DWORD dwHotKey;
    HANDLE hIcon;
};

struct __declspec(novtable) IContextMenu : public IUnknown
{
    virtual HRESULT STDMETHODCALLTYPE QueryContextMenu(HMENU hmenu, UINT indexMenu, UINT idCmdFirst, UINT idCmdLast, UINT uFlags) = 0;
    virtual HRESULT STDMETHODCALLTYPE InvokeCommand(CMINVOKECOMMANDINFO* pici) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetCommandString(UINT_PTR idCmd, UINT uType, UINT* pReserved, char* pszName, UINT cchMax) = 0;
};

struct MENUITEMINFOW
{
    UINT cbSize;
    UINT fMask;
    UINT fType;
    UINT fState;
    UINT wID;
    HMENU hSubMenu;
    HBITMAP hbmpChecked;
    HBITMAP hbmpUnchecked;
    ULONG_PTR dwItemData;
    LPWSTR dwTypeData;
    UINT cch;
    HBITMAP hbmpItem;
};

struct BITMAPINFOHEADER
{
    DWORD biSize;
    LONG biWidth;
    LONG biHeight;
    WORD biPlanes;
    WORD biBitCount;
    DWORD biCompression;
    DWORD biSizeImage;
    LONG biXPelsPerMeter;
    LONG biYPelsPerMeter;
    DWORD biClrUsed;
    DWORD biClrImportant;
};

struct RGBQUAD
{
    BYTE rgbBlue;
    BYTE rgbGreen;
    BYTE rgbRed;
    BYTE rgbReserved;
};

struct BITMAPINFO
{
    BITMAPINFOHEADER bmiHeader;
    RGBQUAD bmiColors[1];
};

struct SRWLOCK { void* Ptr; };
#define SRWLOCK_INIT { nullptr }

struct OVERLAPPED
{
    ULONG_PTR Internal;
    ULONG_PTR InternalHigh;
    union
    {
        struct { DWORD Offset; DWORD OffsetHigh; } DUMMYSTRUCTNAME;
        void* Pointer;
    } DUMMYUNIONNAME;
    HANDLE hEvent;
};

struct STARTUPINFOW
{
    DWORD cb;
    LPWSTR lpReserved;
    LPWSTR lpDesktop;
    LPWSTR lpTitle;
    DWORD dwX;
    DWORD dwY;
    DWORD dwXSize;
    DWORD dwYSize;
    DWORD dwXCountChars;
    DWORD dwYCountChars;
    DWORD dwFillAttribute;
    DWORD dwFlags;
    WORD wShowWindow;
    WORD cbReserved2;
    BYTE* lpReserved2;
    HANDLE hStdInput;
    HANDLE hStdOutput;
    HANDLE hStdError;
};

struct PROCESS_INFORMATION
{
    HANDLE hProcess;
    HANDLE hThread;
    DWORD dwProcessId;
    DWORD dwThreadId;
};

extern "C"
{
    long _InterlockedIncrement(long volatile*);
    long _InterlockedDecrement(long volatile*);
    long _InterlockedCompareExchange(long volatile*, long, long);
#pragma intrinsic(_InterlockedIncrement, _InterlockedDecrement, _InterlockedCompareExchange)

    // KERNEL32.dll
    void WINAPI AcquireSRWLockExclusive(SRWLOCK* SRWLock);
    void WINAPI AcquireSRWLockShared(SRWLOCK* SRWLock);
    void WINAPI ReleaseSRWLockExclusive(SRWLOCK* SRWLock);
    void WINAPI ReleaseSRWLockShared(SRWLOCK* SRWLock);
    BOOL WINAPI DisableThreadLibraryCalls(HMODULE hLibModule);
    DWORD WINAPI GetModuleFileNameW(HMODULE hModule, LPWSTR lpFilename, DWORD nSize);
    DWORD WINAPI GetEnvironmentVariableW(LPCWSTR lpName, LPWSTR lpBuffer, DWORD nSize);
    DWORD WINAPI GetFileAttributesW(LPCWSTR lpFileName);
    DWORD WINAPI GetLastError(void);
    void WINAPI Sleep(DWORD dwMilliseconds);
    ULONGLONG WINAPI GetTickCount64(void);
    HANDLE WINAPI GetProcessHeap(void);
    LPVOID WINAPI HeapAlloc(HANDLE hHeap, DWORD dwFlags, SIZE_T dwBytes);
    BOOL WINAPI HeapFree(HANDLE hHeap, DWORD dwFlags, LPVOID lpMem);
    LPVOID WINAPI GlobalLock(HANDLE hMem);
    BOOL WINAPI GlobalUnlock(HANDLE hMem);
    BOOL WINAPI WaitNamedPipeW(LPCWSTR lpNamedPipeName, DWORD nTimeOut);
    HANDLE WINAPI CreateFileW(LPCWSTR lpFileName, DWORD dwDesiredAccess, DWORD dwShareMode, void* lpSecurityAttributes, DWORD dwCreationDisposition, DWORD dwFlagsAndAttributes, HANDLE hTemplateFile);
    HANDLE WINAPI CreateEventW(void* lpEventAttributes, BOOL bManualReset, BOOL bInitialState, LPCWSTR lpName);
    BOOL WINAPI ResetEvent(HANDLE hEvent);
    BOOL WINAPI WriteFile(HANDLE hFile, LPCVOID lpBuffer, DWORD nNumberOfBytesToWrite, DWORD* lpNumberOfBytesWritten, OVERLAPPED* lpOverlapped);
    BOOL WINAPI ReadFile(HANDLE hFile, LPVOID lpBuffer, DWORD nNumberOfBytesToRead, DWORD* lpNumberOfBytesRead, OVERLAPPED* lpOverlapped);
    DWORD WINAPI WaitForSingleObject(HANDLE hHandle, DWORD dwMilliseconds);
    BOOL WINAPI GetOverlappedResult(HANDLE hFile, OVERLAPPED* lpOverlapped, DWORD* lpNumberOfBytesTransferred, BOOL bWait);
    BOOL WINAPI CancelIo(HANDLE hFile);
    BOOL WINAPI CloseHandle(HANDLE hObject);
    int WINAPI WideCharToMultiByte(unsigned int CodePage, DWORD dwFlags, LPCWSTR lpWideCharStr, int cchWideChar, char* lpMultiByteStr, int cbMultiByte, const char* lpDefaultChar, BOOL* lpUsedDefaultChar);
    int WINAPI MultiByteToWideChar(unsigned int CodePage, DWORD dwFlags, LPCSTR lpMultiByteStr, int cbMultiByte, LPWSTR lpWideCharStr, int cchWideChar);
    BOOL WINAPI CreateProcessW(LPCWSTR lpApplicationName, LPWSTR lpCommandLine, void* lpProcessAttributes, void* lpThreadAttributes, BOOL bInheritHandles, DWORD dwCreationFlags, LPVOID lpEnvironment, LPCWSTR lpCurrentDirectory, STARTUPINFOW* lpStartupInfo, PROCESS_INFORMATION* lpProcessInformation);

    // ADVAPI32.dll
    BOOL WINAPI GetUserNameW(LPWSTR lpBuffer, DWORD* pcbBuffer);
    LSTATUS WINAPI RegCreateKeyExW(HKEY hKey, LPCWSTR lpSubKey, DWORD Reserved, LPWSTR lpClass, DWORD dwOptions, DWORD samDesired, void* lpSecurityAttributes, HKEY* phkResult, DWORD* lpdwDisposition);
    LSTATUS WINAPI RegSetValueExW(HKEY hKey, LPCWSTR lpValueName, DWORD Reserved, DWORD dwType, const BYTE* lpData, DWORD cbData);
    LSTATUS WINAPI RegOpenKeyExW(HKEY hKey, LPCWSTR lpSubKey, DWORD ulOptions, DWORD samDesired, HKEY* phkResult);
    LSTATUS WINAPI RegDeleteValueW(HKEY hKey, LPCWSTR lpValueName);
    LSTATUS WINAPI RegDeleteTreeW(HKEY hKey, LPCWSTR lpSubKey);
    LSTATUS WINAPI RegCloseKey(HKEY hKey);

    // SHELL32.dll
    void WINAPI SHChangeNotify(LONG wEventId, unsigned int uFlags, LPCVOID dwItem1, LPCVOID dwItem2);
    BOOL WINAPI SHGetPathFromIDListW(LPCVOID pidl, LPWSTR pszPath);
    UINT WINAPI DragQueryFileW(HDROP hDrop, UINT iFile, LPWSTR lpszFile, UINT cch);

    // USER32.dll
    HMENU WINAPI CreatePopupMenu(void);
    BOOL WINAPI DestroyMenu(HMENU hMenu);
    BOOL WINAPI InsertMenuItemW(HMENU hmenu, UINT item, BOOL fByPosition, const MENUITEMINFOW* lpmii);
    HANDLE WINAPI LoadImageW(HINSTANCE hInst, LPCWSTR name, UINT type, int cx, int cy, UINT fuLoad);
    BOOL WINAPI DestroyIcon(HICON hIcon);
    BOOL WINAPI DrawIconEx(HDC hdc, int xLeft, int yTop, HICON hIcon, int cxWidth, int cyWidth, UINT istepIfAniCur, HBRUSH hbrFlickerFreeDraw, UINT diFlags);
    int WINAPI GetSystemMetrics(int nIndex);

    // GDI32.dll
    HDC WINAPI CreateCompatibleDC(HDC hdc);
    BOOL WINAPI DeleteDC(HDC hdc);
    HBITMAP WINAPI CreateDIBSection(HDC hdc, const BITMAPINFO* pbmi, UINT usage, void** ppvBits, HANDLE hSection, DWORD offset);
    HGDIOBJ WINAPI SelectObject(HDC hdc, HGDIOBJ h);
    BOOL WINAPI DeleteObject(HGDIOBJ ho);

    // OLE32.dll
    void WINAPI ReleaseStgMedium(STGMEDIUM* pmedium);
}
