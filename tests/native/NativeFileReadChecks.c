/* Exercise Windows file I/O end to end using an ordinary temporary file as the disk.
   Disk discovery, geometry and elevation are simulated. Buffers, events and data transfers use Win32. */
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <setupapi.h>
#include <winioctl.h>
#include <assert.h>
#include <stdio.h>
#include "../../src/native/system/process_access.h"

#define SECTOR_SIZE 4096u
#define MIB (1024u * 1024u)
#define FIXTURE_BYTES (10u * MIB + 3u * SECTOR_SIZE)
#define INTERFACE_PATH L"sector-atlas-test-file"

static LPCWSTR fixturePath;
static LONGLONG nextReported, rangeEnd;
static unsigned readCount, checkedBuffers;

DWORD __cdecl DmGetProcessElevation(BOOL *elevated)
{
    *elevated = TRUE;
    return ERROR_SUCCESS;
}

static BYTE pattern(DWORD position)
{
    return (BYTE)((position / SECTOR_SIZE * 31u + position % SECTOR_SIZE) % 251u);
}

static HDEVINFO fixture_set(const GUID *type, HWND owner)
{
    (void)type; (void)owner;
    return (HDEVINFO)(INT_PTR)1;
}

static BOOL fixture_interface(HDEVINFO set, LPCWSTR path, DWORD flags, PSP_DEVICE_INTERFACE_DATA data)
{
    (void)set; (void)flags;
    assert(wcscmp(path, INTERFACE_PATH) == 0);
    data->InterfaceClassGuid = GUID_DEVINTERFACE_DISK;
    data->Flags = SPINT_ACTIVE;
    return TRUE;
}

static BOOL fixture_destroy(HDEVINFO set)
{
    (void)set;
    return TRUE;
}

static HANDLE fixture_open(LPCWSTR path, DWORD access, DWORD share, LPSECURITY_ATTRIBUTES security,
    DWORD disposition, DWORD attributes, HANDLE templateFile)
{
    assert(wcscmp(path, INTERFACE_PATH) == 0 && access == GENERIC_READ && disposition == OPEN_EXISTING);
    return CreateFileW(fixturePath, access, share, security, disposition, attributes, templateFile);
}

static BOOL fixture_metadata(HANDLE file, DWORD code, LPVOID in, DWORD inSize,
    LPVOID out, DWORD outSize, LPDWORD used, LPOVERLAPPED request)
{
    DWORD bytes;
    (void)file; (void)in; (void)inSize;
    if (code == IOCTL_DISK_GET_DRIVE_GEOMETRY_EX) {
        DISK_GEOMETRY_EX *geometry = (DISK_GEOMETRY_EX *)out;
        assert(outSize >= sizeof(*geometry));
        ZeroMemory(geometry, sizeof(*geometry));
        geometry->Geometry.MediaType = FixedMedia;
        geometry->Geometry.BytesPerSector = SECTOR_SIZE;
        geometry->DiskSize.QuadPart = FIXTURE_BYTES;
        bytes = sizeof(*geometry);
    } else if (code == IOCTL_STORAGE_GET_DEVICE_NUMBER) {
        assert(outSize >= sizeof(STORAGE_DEVICE_NUMBER));
        ((STORAGE_DEVICE_NUMBER *)out)->DeviceNumber = 7;
        bytes = sizeof(STORAGE_DEVICE_NUMBER);
    } else {
        assert(code == IOCTL_STORAGE_CHECK_VERIFY2 && outSize >= sizeof(DWORD));
        *(DWORD *)out = 0;
        bytes = sizeof(DWORD);
    }
    if (used) *used = bytes;
    if (request) {
        request->Internal = 0;
        request->InternalHigh = bytes;
        if (request->hEvent) SetEvent(request->hEvent);
    }
    return TRUE;
}

/* Save each issued buffer by operation. Verify its actual file contents after completion. */
static struct { LPOVERLAPPED request; const BYTE *buffer; DWORD count; } outstanding[32];

static void check_data(const BYTE *buffer, DWORD offset, DWORD count)
{
    DWORD index;
    for (index = 0; index < count; index += SECTOR_SIZE)
        assert(buffer[index] == pattern(offset + index));
    assert(count && buffer[count - 1] == pattern(offset + count - 1));
    ++checkedBuffers;
}

static BOOL file_read(HANDLE file, LPVOID buffer, DWORD bytes, LPDWORD used, LPOVERLAPPED request)
{
    DWORD transferred, error;
    size_t i;
    BOOL result;
    assert(request && !request->OffsetHigh && bytes <= FIXTURE_BYTES && request->Offset <= FIXTURE_BYTES - bytes);
    ++readCount;
    result = ReadFile(file, buffer, bytes, used, request);
    if (result) {
        assert(GetOverlappedResult(file, request, &transferred, FALSE) && transferred == bytes);
        check_data((const BYTE *)buffer, request->Offset, transferred);
        return TRUE;
    }
    error = GetLastError();
    if (error == ERROR_IO_PENDING) {
        for (i = 0; i < ARRAYSIZE(outstanding) && outstanding[i].request; ++i) { }
        assert(i < ARRAYSIZE(outstanding));
        outstanding[i].request = request;
        outstanding[i].buffer = (const BYTE *)buffer;
        outstanding[i].count = bytes;
    }
    SetLastError(error);
    return FALSE;
}

static BOOL file_completion(HANDLE file, LPOVERLAPPED request, LPDWORD transferred, BOOL wait)
{
    size_t i;
    BOOL result = GetOverlappedResult(file, request, transferred, wait);
    if (!result) return FALSE;
    for (i = 0; i < ARRAYSIZE(outstanding); ++i) {
        if (outstanding[i].request != request) continue;
        assert(*transferred == outstanding[i].count);
        check_data(outstanding[i].buffer, request->Offset, *transferred);
        outstanding[i].request = NULL;
        break;
    }
    return TRUE;
}

#define SetupDiCreateDeviceInfoList fixture_set
#define SetupDiOpenDeviceInterfaceW fixture_interface
#define SetupDiDestroyDeviceInfoList fixture_destroy
#define CreateFileW fixture_open
#define DeviceIoControl fixture_metadata
#define ReadFile file_read
#define GetOverlappedResult file_completion
#include "../../src/native/disk/sector_io.c"
#undef CreateFileW

static int __cdecl never_cancel(void) { return 0; }

static int __cdecl got_result(LONGLONG first, LONGLONG count, DWORD error)
{
    assert(error == ERROR_SUCCESS && first == nextReported && count > 0 && count <= rangeEnd - first);
    nextReported += count;
    return 1;
}

static void check_range(LONGLONG start, LONGLONG count, DWORD depth)
{
    int attempted = 0;
    unsigned initialReads = readCount;
    DWORD result;
    nextReported = start;
    rangeEnd = start + count;
    result = DmProbeRangeWithDepth(INTERFACE_PATH, 7, FIXTURE_BYTES, SECTOR_SIZE, start, count,
        -1, depth, never_cancel, got_result, &attempted);
    if (result) fwprintf(stderr, L"File-backed range read failed with Win32 %lu.\n", result);
    assert(result == ERROR_SUCCESS && attempted == 1 && nextReported == rangeEnd);
    assert(readCount > initialReads + 1 && checkedBuffers == readCount);
}

int wmain(int argc, wchar_t **argv)
{
    BYTE block[32 * 1024];
    DWORD offset, i, count, written;
    HANDLE file;
    if (argc != 2) return 2;
    fixturePath = argv[1];
    /* CREATE_NEW protects any preexisting file supplied by mistake. */
    file = CreateFileW(fixturePath, GENERIC_WRITE, 0, NULL, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, NULL);
    if (file == INVALID_HANDLE_VALUE) return 2;
    for (offset = 0; offset < FIXTURE_BYTES; offset += count) {
        count = min((DWORD)sizeof(block), FIXTURE_BYTES - offset);
        for (i = 0; i < count; ++i) block[i] = pattern(offset + i);
        assert(WriteFile(file, block, count, &written, NULL) && written == count);
    }
    assert(CloseHandle(file));
    check_range(11, FIXTURE_BYTES / SECTOR_SIZE - 11, 1);
    check_range(2049, MIB / SECTOR_SIZE, 32);
    assert(DeleteFileW(fixturePath));
    printf("PASS  Real Win32 file reads at depths 1 and 32 returned the expected data and ordered LBA ranges (%u transfers).\n", readCount);
    return 0;
}
