/* SPDX-License-Identifier: GPL-3.0-only */
#define WIN32_LEAN_AND_MEAN
#include "sector_io.h"
#include "../system/process_access.h"
#include <winioctl.h>
#include <setupapi.h>
#include <limits.h>
#include <stddef.h>


typedef struct {
    HANDLE handle;
    HANDLE controlEvent;
    CancelRequested cancelled;
} DiskIo;

// A timed wait lets the UI cancel even if the earliest requested LBA is slow.
// On return the kernel has released this OVERLAPPED and its buffer.
static DWORD wait_pending(DiskIo *disk, OVERLAPPED *operation, DWORD *transferred)
{
    DWORD error;
    for (;;) {
        DWORD wait;
        if (disk->cancelled()) { error = ERROR_OPERATION_ABORTED; break; }
        wait = WaitForSingleObject(operation->hEvent, 50);
        if (wait == WAIT_TIMEOUT) continue;
        if (wait != WAIT_OBJECT_0) { error = GetLastError(); break; }
        if (GetOverlappedResult(disk->handle, operation, transferred, FALSE))
            return ERROR_SUCCESS;
        error = GetLastError();
        if (error != ERROR_IO_INCOMPLETE) return error;
    }
    // This handle belongs to this scan. Cancel its data and control requests together.
    CancelIoEx(disk->handle, NULL);
    GetOverlappedResult(disk->handle, operation, transferred, TRUE);
    return error;
}

static DWORD disk_control(DiskIo *disk, DWORD control, PVOID output, DWORD size, DWORD *returned)
{
    OVERLAPPED operation = {0};
    BOOL complete;
    DWORD error;
    if (!disk->controlEvent) {
        if (DeviceIoControl(disk->handle, control, NULL, 0, output, size, returned, NULL))
            return ERROR_SUCCESS;
        return GetLastError();
    }
    if (disk->cancelled()) return ERROR_OPERATION_ABORTED;
    operation.hEvent = disk->controlEvent;
    if (!ResetEvent(operation.hEvent)) return GetLastError();
    complete = DeviceIoControl(disk->handle, control, NULL, 0, output, size, returned, &operation);
    if (complete) {
        if (GetOverlappedResult(disk->handle, &operation, returned, FALSE)) return ERROR_SUCCESS;
        error = GetLastError();
        if (error != ERROR_IO_INCOMPLETE) return error;
    } else {
        error = GetLastError();
        if (error != ERROR_IO_PENDING) return error;
    }
    return wait_pending(disk, &operation, returned);
}

static DWORD query_geometry(DiskIo *disk, DISK_GEOMETRY_EX *geometry)
{
    DWORD returned;
    DWORD size;
    DWORD error = disk_control(disk, IOCTL_DISK_GET_DRIVE_GEOMETRY_EX,
        geometry, sizeof(*geometry), &returned);
    if (error) return error;
    if (returned < offsetof(DISK_GEOMETRY_EX, Data))
        return ERROR_INVALID_DATA;
    size = geometry->Geometry.BytesPerSector;
    if (!size || (size & (size - 1)) || geometry->DiskSize.QuadPart <= 0 ||
            geometry->DiskSize.QuadPart % size != 0)
        return ERROR_INVALID_DATA;
    return ERROR_SUCCESS;
}

static DWORD query_number(DiskIo *disk, int *number)
{
    STORAGE_DEVICE_NUMBER device;
    DWORD returned;
    DWORD error = disk_control(disk, IOCTL_STORAGE_GET_DEVICE_NUMBER,
        &device, sizeof(device), &returned);
    if (error) return error;
    if (returned < sizeof(device) || device.DeviceNumber > INT_MAX)
        return ERROR_INVALID_DATA;
    *number = (int)device.DeviceNumber;
    return ERROR_SUCCESS;
}

static DWORD query_media_count(DiskIo *disk, LONGLONG *count)
{
    DWORD changes;
    DWORD returned;
    DWORD error = disk_control(disk, IOCTL_STORAGE_CHECK_VERIFY2,
        &changes, sizeof(changes), &returned);
    if (error) return error;
    if (returned != sizeof(changes))
        return ERROR_NOT_SUPPORTED;
    *count = changes;
    return ERROR_SUCCESS;
}

static void report_disk(HDEVINFO devices, SP_DEVINFO_DATA *device, LPCWSTR path, DiskFound callback)
{
    WCHAR name[512] = L"";
    DiskIo disk = {0};
    DISK_GEOMETRY_EX geometry;
    LONGLONG length = 0, mediaCount = -1;
    DWORD sectorSize = 0, error;
    int number = -1;
    if (!SetupDiGetDeviceRegistryPropertyW(devices, device, SPDRP_FRIENDLYNAME,
            NULL, (PBYTE)name, sizeof(name), NULL) &&
        !SetupDiGetDeviceRegistryPropertyW(devices, device, SPDRP_DEVICEDESC,
            NULL, (PBYTE)name, sizeof(name), NULL))
        name[0] = L'\0';
    name[ARRAYSIZE(name) - 1] = L'\0';

    // Discovery requests attributes alone. Sector reads require a separate handle.
    disk.handle = CreateFileW(path, FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE,
        NULL, OPEN_EXISTING, 0, NULL);
    if (disk.handle == INVALID_HANDLE_VALUE) {
        error = GetLastError();
    } else {
        query_number(&disk, &number);
        error = query_geometry(&disk, &geometry);
        if (error == ERROR_SUCCESS) {
            length = geometry.DiskSize.QuadPart;
            sectorSize = geometry.Geometry.BytesPerSector;
            if (geometry.Geometry.MediaType != FixedMedia)
                query_media_count(&disk, &mediaCount);
        }
        CloseHandle(disk.handle);
    }
    callback(path, name, number, length, sectorSize, error, mediaCount);
}

DWORD __cdecl DmEnumerateDisks(DiskFound callback)
{
    HDEVINFO devices;
    SP_DEVICE_INTERFACE_DATA iface = {sizeof(iface)};
    DWORD index, error = ERROR_SUCCESS;
    if (!callback) return ERROR_INVALID_PARAMETER;
    devices = SetupDiGetClassDevsW(&GUID_DEVINTERFACE_DISK, NULL, NULL,
        DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
    if (devices == INVALID_HANDLE_VALUE) return GetLastError();

    for (index = 0; ; ++index) {
        SP_DEVINFO_DATA device = {sizeof(device)};
        SP_DEVICE_INTERFACE_DETAIL_DATA_W *detail;
        DWORD size = 0;
        if (!SetupDiEnumDeviceInterfaces(devices, NULL, &GUID_DEVINTERFACE_DISK, index, &iface)) {
            error = GetLastError();
            if (error == ERROR_NO_MORE_ITEMS) error = ERROR_SUCCESS;
            break;
        }
        SetupDiGetDeviceInterfaceDetailW(devices, &iface, NULL, 0, &size, NULL);
        error = GetLastError();
        if (error != ERROR_INSUFFICIENT_BUFFER) {
            if (error == ERROR_NO_SUCH_DEVICE || error == ERROR_DEVICE_NOT_CONNECTED) continue;
            break;
        }
        detail = HeapAlloc(GetProcessHeap(), 0, size);
        if (!detail) { error = ERROR_OUTOFMEMORY; break; }
        detail->cbSize = sizeof(*detail);
        if (SetupDiGetDeviceInterfaceDetailW(devices, &iface, detail, size, NULL, &device)) {
            error = ERROR_SUCCESS;
            report_disk(devices, &device, detail->DevicePath, callback);
        } else {
            error = GetLastError();
        }
        HeapFree(GetProcessHeap(), 0, detail);
        if (error && error != ERROR_NO_SUCH_DEVICE && error != ERROR_DEVICE_NOT_CONNECTED) break;
    }
    SetupDiDestroyDeviceInfoList(devices);
    return error;
}

static DWORD validate_interface(LPCWSTR path)
{
    HDEVINFO devices = SetupDiCreateDeviceInfoList(NULL, NULL);
    SP_DEVICE_INTERFACE_DATA iface = {sizeof(iface)};
    DWORD error = ERROR_SUCCESS;
    if (devices == INVALID_HANDLE_VALUE) return GetLastError();
    if (!SetupDiOpenDeviceInterfaceW(devices, path, 0, &iface))
        error = GetLastError();
    else if (!IsEqualGUID(&iface.InterfaceClassGuid, &GUID_DEVINTERFACE_DISK))
        error = ERROR_INVALID_PARAMETER;
    else if (!(iface.Flags & SPINT_ACTIVE))
        error = ERROR_DEVICE_NOT_CONNECTED;
    SetupDiDestroyDeviceInfoList(devices);
    return error;
}

static DWORD verify_media(DiskIo *disk, LONGLONG expected)
{
    LONGLONG current;
    DWORD error;
    if (expected < 0) return ERROR_SUCCESS;
    error = query_media_count(disk, &current);
    if (error) return error;
    return current == expected ? ERROR_SUCCESS : ERROR_MEDIA_CHANGED;
}


#define CHUNK_BYTES (1024u * 1024u)
#define DEFAULT_QUEUE_DEPTH 2u
#define MAX_QUEUE_DEPTH 32u

typedef struct {
    DiskIo disk;
    DWORD sectorBytes;
    int expectedNumber;
    LONGLONG expectedLength;
    LONGLONG mediaCount;
    BOOL removable;
    BOOL verifyOnly;
    ReportSectors report;
    int attempt;
    LONGLONG pendingLba;
    DWORD pendingCount, pendingError;
} ReadContext;

static DWORD verify_identity(ReadContext *read)
{
    DISK_GEOMETRY_EX geometry;
    DWORD error = query_geometry(&read->disk, &geometry);
    int number;
    if (error) return error;
    if (geometry.DiskSize.QuadPart != read->expectedLength ||
            geometry.Geometry.BytesPerSector != read->sectorBytes)
        return ERROR_MEDIA_CHANGED;
    read->removable = geometry.Geometry.MediaType != FixedMedia;
    if (read->expectedNumber >= 0) {
        error = query_number(&read->disk, &number);
        if (error) return error;
        if (number != read->expectedNumber) return ERROR_MEDIA_CHANGED;
    }
    return verify_media(&read->disk, read->mediaCount);
}

static DWORD flush_results(ReadContext *read)
{
    int keepGoing;
    if (!read->pendingCount) return ERROR_SUCCESS;
    keepGoing = read->report(read->pendingLba, read->pendingCount, read->pendingError);
    read->pendingCount = 0;
    return keepGoing ? ERROR_SUCCESS : ERROR_OPERATION_ABORTED;
}

// Only completed sectors and individually isolated media errors are emitted.
static DWORD record_result(ReadContext *read, LONGLONG first, DWORD count, DWORD error)
{
    if (read->pendingCount && read->pendingError != error) {
        DWORD flushError = flush_results(read);
        if (flushError) return flushError;
    }
    if (!read->pendingCount) {
        read->pendingLba = first;
        read->pendingError = error;
    }
    read->pendingCount += count;
    // Show progress on a badly damaged disk before a whole chunk of individual retries finishes.
    if (error && read->pendingCount >= 32) return flush_results(read);
    return ERROR_SUCCESS;
}

static DWORD check_after_read(ReadContext *read, BOOL fullIdentity)
{
    DWORD error = fullIdentity ? verify_identity(read) : verify_media(&read->disk, read->mediaCount);
    if (error && !(error == ERROR_OPERATION_ABORTED && read->disk.cancelled && read->disk.cancelled()))
        read->attempt = 2;
    return error;
}

static DWORD allocate_buffer(DWORD bytes, DWORD sectorBytes, PVOID *allocation, PVOID *buffer)
{
    SIZE_T padding = (SIZE_T)sectorBytes - 1;
    if ((SIZE_T)bytes > (SIZE_T)-1 - padding) return ERROR_OUTOFMEMORY;
    *allocation = VirtualAlloc(NULL, (SIZE_T)bytes + padding, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!*allocation) return GetLastError();
    *buffer = (PVOID)(((ULONG_PTR)*allocation + padding) & ~(ULONG_PTR)padding);
    return ERROR_SUCCESS;
}

static DWORD read_sector(ReadContext *read, LONGLONG lba)
{
    LARGE_INTEGER offset;
    DWORD transferred = 0, identityError, error;
    PVOID allocation, buffer;
    error = allocate_buffer(read->sectorBytes, read->sectorBytes, &allocation, &buffer);
    if (error) return error;
    offset.QuadPart = lba * read->sectorBytes;
    if (!SetFilePointerEx(read->disk.handle, offset, NULL, FILE_BEGIN)) {
        error = GetLastError();
    } else {
        read->attempt = 1;
        if (!ReadFile(read->disk.handle, buffer, read->sectorBytes, &transferred, NULL))
            error = GetLastError();
        else if (transferred != read->sectorBytes)
            error = transferred < read->sectorBytes ? ERROR_HANDLE_EOF : ERROR_INVALID_DATA;
        identityError = check_after_read(read, FALSE);
        if (identityError) error = identityError;
    }
    VirtualFree(allocation, 0, MEM_RELEASE);
    return error;
}

// VERIFY_INFORMATION is the only payload. No sector bytes are requested or returned.
static BOOL verify_span(HANDLE disk, VERIFY_INFORMATION *extent, LONGLONG offset, DWORD bytes,
    DWORD *returned, OVERLAPPED *operation)
{
    extent->StartingOffset.QuadPart = offset;
    extent->Length = bytes;
    return DeviceIoControl(disk, IOCTL_DISK_VERIFY, extent, sizeof(*extent),
        NULL, 0, returned, operation);
}

static DWORD verify_sector(ReadContext *read, LONGLONG lba)
{
    VERIFY_INFORMATION extent = {0};
    DWORD returned = 0, error = ERROR_SUCCESS, identityError;
    read->attempt = 1;
    if (!verify_span(read->disk.handle, &extent, lba * read->sectorBytes, read->sectorBytes, &returned, NULL))
        error = GetLastError();
    else if (returned != 0)
        error = ERROR_INVALID_DATA;
    identityError = check_after_read(read, read->removable && read->mediaCount < 0);
    return identityError ? identityError : error;
}

typedef struct {
    OVERLAPPED operation;
    VERIFY_INFORMATION extent;
    PVOID allocation, buffer;
    LONGLONG first;
    DWORD count, transferred, error;
    BOOL pending;
} ReadSlot;

static void submit_span(ReadContext *read, ReadSlot *slot, LONGLONG first, DWORD count)
{
    HANDLE event = slot->operation.hEvent;
    LONGLONG offset = first * read->sectorBytes;
    DWORD bytes = count * read->sectorBytes;
    BOOL immediate;
    ZeroMemory(&slot->operation, sizeof(slot->operation));
    slot->operation.hEvent = event;
    slot->first = first;
    slot->count = count;
    slot->transferred = 0;
    slot->pending = FALSE;
    slot->error = ERROR_SUCCESS;
    if (!ResetEvent(event)) { slot->error = GetLastError(); return; }
    read->attempt = 1;
    if (read->verifyOnly) {
        immediate = verify_span(read->disk.handle, &slot->extent, offset, bytes, NULL, &slot->operation);
    } else {
        slot->operation.Offset = (DWORD)offset;
        slot->operation.OffsetHigh = (DWORD)(offset >> 32);
        immediate = ReadFile(read->disk.handle, slot->buffer, bytes, NULL, &slot->operation);
    }
    if (immediate) {
        if (GetOverlappedResult(read->disk.handle, &slot->operation, &slot->transferred, FALSE)) return;
        slot->error = GetLastError();
        slot->pending = slot->error == ERROR_IO_INCOMPLETE;
    } else {
        slot->error = GetLastError();
        slot->pending = slot->error == ERROR_IO_PENDING;
    }
}

// Consume only the head of the queue. A failed chunk is bisected on its own free slot
// so read errors are attributed to individual sectors and callbacks remain in LBA order.
static DWORD consume_span(ReadContext *read, ReadSlot *slot)
{
    LONGLONG first = slot->first;
    DWORD count = slot->count, bytes = count * read->sectorBytes;
    DWORD error = slot->error, identityError, left;
    if (read->disk.cancelled()) return ERROR_OPERATION_ABORTED;
    if (slot->pending) {
        error = wait_pending(&read->disk, &slot->operation, &slot->transferred);
        slot->pending = FALSE;
    }
    if (read->disk.cancelled()) return ERROR_OPERATION_ABORTED;
    identityError = check_after_read(read, read->removable && read->mediaCount < 0);
    if (identityError) return identityError;
    if (!error) {
        DWORD complete;
        if (read->verifyOnly)
            return slot->transferred == 0 ? record_result(read, first, count, ERROR_SUCCESS) : ERROR_INVALID_DATA;
        if (slot->transferred > bytes) return ERROR_INVALID_DATA;
        complete = slot->transferred / read->sectorBytes;
        if (complete) {
            error = record_result(read, first, complete, ERROR_SUCCESS);
            if (error) return error;
        }
        return slot->transferred == bytes ? ERROR_SUCCESS : ERROR_HANDLE_EOF;
    }
    if (error != ERROR_CRC && error != ERROR_SECTOR_NOT_FOUND && error != ERROR_READ_FAULT)
        return error;
    if (count == 1) return record_result(read, first, 1, error);
    left = count / 2;
    if (read->disk.cancelled()) return ERROR_OPERATION_ABORTED;
    submit_span(read, slot, first, left);
    error = consume_span(read, slot);
    if (error) return error;
    if (read->disk.cancelled()) return ERROR_OPERATION_ABORTED;
    submit_span(read, slot, first + left, count - left);
    return consume_span(read, slot);
}

static DWORD read_range(ReadContext *read, LONGLONG first, LONGLONG count, DWORD requestedDepth)
{
    ReadSlot slots[MAX_QUEUE_DEPTH] = {0};
    ReadSlot *stoppedAt = NULL;
    DWORD head = 0, active = 0, index, error = ERROR_SUCCESS;
    DWORD maxSectors = max(1u, CHUNK_BYTES / read->sectorBytes);
    DWORD minSectors = max(1u, maxSectors / requestedDepth);
    DWORD depth = (DWORD)min(requestedDepth, (count - 1) / minSectors + 1);
    DWORD chunkSectors = maxSectors, extraSectors = 0, bytes;
    // A logical sector can theoretically exceed the ordinary transfer size.
    depth = min(depth, max(1u, CHUNK_BYTES * requestedDepth / read->sectorBytes));
    // Spread small views evenly across the available slots, including odd depths.
    // Large ranges use whole 1 MiB chunks until the final partial transfer.
    if (count < (LONGLONG)depth * maxSectors) {
        chunkSectors = (DWORD)(count / depth);
        extraSectors = (DWORD)(count % depth);
    }
    bytes = (chunkSectors + (extraSectors != 0)) * read->sectorBytes;
    for (index = 0; index < depth; ++index) {
        ReadSlot *slot = &slots[index];
        slot->operation.hEvent = CreateEventW(NULL, TRUE, FALSE, NULL);
        if (!slot->operation.hEvent) { error = GetLastError(); goto done; }
        if (!read->verifyOnly) {
            error = allocate_buffer(bytes, read->sectorBytes, &slot->allocation, &slot->buffer);
            if (error) goto done;
        }
    }
    while (active || count > 0) {
        while (active < depth && count > 0 && !stoppedAt) {
            ReadSlot *slot = &slots[(head + active) % depth];
            DWORD sectors = (DWORD)min(count, chunkSectors);
            if (read->disk.cancelled()) { error = ERROR_OPERATION_ABORTED; goto done; }
            if (extraSectors) { ++sectors; --extraSectors; }
            submit_span(read, slot, first, sectors);
            // An immediate failure or short read is already known. Resolve it in order
            // before issuing more work beyond that point.
            DWORD expectedBytes = read->verifyOnly ? 0 : sectors * read->sectorBytes;
            if (!slot->pending && (slot->error || slot->transferred != expectedBytes))
                stoppedAt = slot;
            ++active;
            first += sectors;
            count -= sectors;
        }
        error = consume_span(read, &slots[head]);
        if (read->attempt != 2 && read->pendingCount) {
            DWORD flushError = flush_results(read);
            if (flushError) error = flushError;
        }
        if (error) break;
        if (stoppedAt == &slots[head]) stoppedAt = NULL;
        head = (head + 1) % depth;
        --active;
    }
done:
    // Cancellation is asynchronous. Drain every outstanding request before releasing
    // any event, OVERLAPPED or data buffer, including on a callback-initiated stop.
    for (index = 0; index < depth; ++index) {
        if (slots[index].pending) {
            CancelIoEx(read->disk.handle, NULL);
            break;
        }
    }
    for (index = 0; index < depth; ++index)
        if (slots[index].pending)
            GetOverlappedResult(read->disk.handle, &slots[index].operation, &slots[index].transferred, TRUE);
    for (index = 0; index < depth; ++index) {
        if (slots[index].allocation) VirtualFree(slots[index].allocation, 0, MEM_RELEASE);
        if (slots[index].operation.hEvent) CloseHandle(slots[index].operation.hEvent);
    }
    return error;
}

static DWORD probe(LPCWSTR path, int number, LONGLONG length, DWORD sectorBytes,
    LONGLONG first, LONGLONG count, LONGLONG mediaCount, DWORD queueDepth, CancelRequested cancelled,
    ReportSectors report, int *attempted, BOOL verifyOnly)
{
    ReadContext read = {0};
    LONGLONG total;
    DWORD error;
    if (!attempted) return ERROR_INVALID_PARAMETER;
    *attempted = 0;
    if (!path || !*path || number < -1 || length <= 0 || !sectorBytes ||
            (sectorBytes & (sectorBytes - 1)) || length % sectorBytes ||
            mediaCount < -1 || mediaCount > MAXDWORD)
        return ERROR_INVALID_PARAMETER;
    total = length / sectorBytes;
    // Bound the entire request in sectors. Each transfer below is sized independently.
    if (first < 0 || count <= 0 || count > total || first > total - count)
        return ERROR_INVALID_PARAMETER;
    if (queueDepth < 1 || queueDepth > MAX_QUEUE_DEPTH) return ERROR_INVALID_PARAMETER;
    if (cancelled && cancelled()) return ERROR_OPERATION_ABORTED;

    if (!verifyOnly) {
        BOOL elevated = FALSE;
        error = DmGetProcessElevation(&elevated);
        if (error) return error;
        if (!elevated) return ERROR_ACCESS_DENIED;
    }
    error = validate_interface(path);
    if (error) return error;
    DWORD access = verifyOnly ? FILE_READ_ATTRIBUTES : GENERIC_READ;
    DWORD flags = verifyOnly ? 0 : FILE_FLAG_NO_BUFFERING;
    read.disk.handle = CreateFileW(path, access, FILE_SHARE_READ | FILE_SHARE_WRITE,
        NULL, OPEN_EXISTING, flags | (report ? FILE_FLAG_OVERLAPPED : 0), NULL);
    if (read.disk.handle == INVALID_HANDLE_VALUE) return GetLastError();
    read.sectorBytes = sectorBytes;
    read.expectedNumber = number;
    read.expectedLength = length;
    read.mediaCount = mediaCount;
    read.disk.cancelled = cancelled;
    read.report = report;
    read.verifyOnly = verifyOnly;
    if (report) {
        read.disk.controlEvent = CreateEventW(NULL, TRUE, FALSE, NULL);
        if (!read.disk.controlEvent) { error = GetLastError(); goto done; }
    }
    error = verify_identity(&read);
    if (error) goto done;

    if (report) error = read_range(&read, first, count, queueDepth);
    else if (verifyOnly) error = verify_sector(&read, first);
    else error = read_sector(&read, first);
    if (!error && report) error = check_after_read(&read, TRUE);
done:
    *attempted = read.attempt;
    if (read.disk.controlEvent) CloseHandle(read.disk.controlEvent);
    CloseHandle(read.disk.handle);
    return error;
}

DWORD __cdecl DmProbeSector(LPCWSTR path, int number, LONGLONG length, DWORD sectorBytes,
    LONGLONG lba, LONGLONG mediaCount, int *attempted)
{
    return probe(path, number, length, sectorBytes, lba, 1, mediaCount, 1, NULL, NULL, attempted, FALSE);
}

DWORD __cdecl DmVerifySector(LPCWSTR path, int number, LONGLONG length, DWORD sectorBytes,
    LONGLONG lba, LONGLONG mediaCount, int *attempted)
{
    return probe(path, number, length, sectorBytes, lba, 1, mediaCount, 1, NULL, NULL, attempted, TRUE);
}

static DWORD probe_range_with_depth(LPCWSTR path, int number, LONGLONG length, DWORD sectorBytes,
    LONGLONG first, LONGLONG count, LONGLONG mediaCount, DWORD queueDepth, CancelRequested cancelled,
    ReportSectors report, int *attempted, BOOL verifyOnly)
{
    if (!report || !cancelled) {
        if (attempted) *attempted = 0;
        return ERROR_INVALID_PARAMETER;
    }
    return probe(path, number, length, sectorBytes, first, count, mediaCount, queueDepth, cancelled, report, attempted, verifyOnly);
}

DWORD __cdecl DmProbeRangeWithDepth(LPCWSTR path, int number, LONGLONG length, DWORD sectorBytes,
    LONGLONG first, LONGLONG count, LONGLONG mediaCount, DWORD queueDepth, CancelRequested cancelled,
    ReportSectors report, int *attempted)
{
    return probe_range_with_depth(path, number, length, sectorBytes, first, count, mediaCount, queueDepth,
        cancelled, report, attempted, FALSE);
}

DWORD __cdecl DmVerifyRangeWithDepth(LPCWSTR path, int number, LONGLONG length, DWORD sectorBytes,
    LONGLONG first, LONGLONG count, LONGLONG mediaCount, DWORD queueDepth, CancelRequested cancelled,
    ReportSectors report, int *attempted)
{
    return probe_range_with_depth(path, number, length, sectorBytes, first, count, mediaCount, queueDepth,
        cancelled, report, attempted, TRUE);
}

DWORD __cdecl DmProbeRange(LPCWSTR path, int number, LONGLONG length, DWORD sectorBytes,
    LONGLONG first, LONGLONG count, LONGLONG mediaCount, CancelRequested cancelled,
    ReportSectors report, int *attempted)
{
    return DmProbeRangeWithDepth(path, number, length, sectorBytes, first, count, mediaCount,
        DEFAULT_QUEUE_DEPTH, cancelled, report, attempted);
}

DWORD __cdecl DmVerifyRange(LPCWSTR path, int number, LONGLONG length, DWORD sectorBytes,
    LONGLONG first, LONGLONG count, LONGLONG mediaCount, CancelRequested cancelled,
    ReportSectors report, int *attempted)
{
    return DmVerifyRangeWithDepth(path, number, length, sectorBytes, first, count, mediaCount,
        DEFAULT_QUEUE_DEPTH, cancelled, report, attempted);
}
