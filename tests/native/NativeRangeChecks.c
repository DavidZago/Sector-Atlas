/* Run tests/Run-NativeRangeChecks.ps1. The fixture never opens a disk. */
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <setupapi.h>
#include <winioctl.h>
#include <assert.h>
#include <limits.h>
#include <stdio.h>
#include "../../src/native/system/process_access.h"

#define FIXTURE_HANDLE ((HANDLE)(INT_PTR)123)
#define FIXTURE_SET ((HDEVINFO)(INT_PTR)456)
#define FIRST_LBA 100
#define MIB (1024u * 1024u)
#define DRIVE_BYTES (8LL * 1024 * MIB)
#define DEPTH 8
#define MAX_TEST_DEPTH 32u

typedef struct {
    OVERLAPPED *ov;
    void *buffer;
    DWORD bytes, error;
    BOOL finished, cancelled;
    unsigned sequence;  /* Identity controls have no sector operation sequence number. */
    VERIFY_INFORMATION extentAtSubmission;
} Request;

static Request requests[MAX_TEST_DEPTH + 1];
static LONGLONG fixtureLength, firstRequested, lastRequested, nextReported, nextSubmit;
static LONGLONG bad[2], filePointer, readable, unreadable, faultLba;
static DWORD logicalBytes, readError, openError, postReadError, shortBytes;
static unsigned opens, closes, reads, verifies, reports, peakReads, completedHigh, outOfOrder;
static unsigned shortAt, failAt, swapAfterReports, rejectCallbackAt, cancelAfterReports;
static unsigned cancelCalls, cancelledReads, waitTimeouts, cancelAfterTimeouts, eventCount;
static unsigned firstReadBytes, pendingControlCalls, controlCalls, pendingCompletes, immediateReads;
static BOOL single, mixImmediate, failImmediately, pendingControls, stallReads, cancelRace, drainedRace;
static BOOL cancelAtStart, stallPostReadControl;
static BOOL fixtureVerifies;
static BOOL fixtureElevated = TRUE;
static DWORD elevationError;

DWORD __cdecl DmGetProcessElevation(BOOL *elevated)
{
    *elevated = fixtureElevated;
    return elevationError;
}

static unsigned outstanding_reads(void)
{
    unsigned i, count = 0;
    for (i = 0; i < ARRAYSIZE(requests); i++)
        if (requests[i].ov && requests[i].sequence && !requests[i].finished) count++;
    return count;
}

static Request *find_request(OVERLAPPED *ov)
{
    unsigned i;
    for (i = 0; i < ARRAYSIZE(requests); i++)
        if (requests[i].ov == ov) return &requests[i];
    return NULL;
}

static void submit(OVERLAPPED *ov, void *buffer, DWORD bytes, DWORD error, unsigned sequence)
{
    Request *slot = NULL;
    unsigned i, depth;
    assert(ov && ov->hEvent);
    for (i = 0; i < ARRAYSIZE(requests); i++) {
        Request *other = &requests[i];
        if (!other->ov) { if (!slot) slot = other; continue; }
        assert(other->ov != ov && other->ov->hEvent != ov->hEvent);
        if (buffer && other->buffer) assert(buffer != other->buffer);
    }
    assert(slot);
    slot->ov = ov; slot->buffer = buffer; slot->bytes = bytes;
    slot->error = error; slot->sequence = sequence;
    if (fixtureVerifies && sequence) slot->extentAtSubmission = *(VERIFY_INFORMATION *)buffer;
    ResetEvent(ov->hEvent);
    depth = outstanding_reads();
    assert(depth <= MAX_TEST_DEPTH);
    if (depth > peakReads) peakReads = depth;
    SetLastError(ERROR_IO_PENDING);
}

static void complete(Request *r)
{
    if (r->finished) return;
    if (fixtureVerifies && r->sequence) {
        const VERIFY_INFORMATION *extent = r->buffer;
        assert(extent->StartingOffset.QuadPart == r->extentAtSubmission.StartingOffset.QuadPart);
        assert(extent->Length == r->extentAtSubmission.Length);
    }
    if (r->cancelled) {
        r->error = ERROR_OPERATION_ABORTED; r->bytes = 0;
        if (r->sequence) cancelledReads++;
    }
    if (r->sequence) {
        if (r->sequence < completedHigh) outOfOrder++;
        else completedHigh = r->sequence;
    }
    r->finished = TRUE;
    SetEvent(r->ov->hEvent);
}

static HDEVINFO mock_create_set(const GUID *g, HWND window)
{
    (void)g; (void)window;
    return FIXTURE_SET;
}

static BOOL mock_interface(HDEVINFO set, LPCWSTR path, DWORD flags, PSP_DEVICE_INTERFACE_DATA data)
{
    (void)flags;
    assert(set == FIXTURE_SET && !wcscmp(path, L"synthetic-disk"));
    data->InterfaceClassGuid = GUID_DEVINTERFACE_DISK; data->Flags = SPINT_ACTIVE;
    return TRUE;
}

static BOOL mock_destroy_set(HDEVINFO set) { assert(set == FIXTURE_SET); return TRUE; }

static HANDLE mock_open(LPCWSTR path, DWORD access, DWORD share, LPSECURITY_ATTRIBUTES attr,
    DWORD disposition, DWORD flags, HANDLE file)
{
    (void)attr; (void)file;
    ++opens;
    assert(!wcscmp(path, L"synthetic-disk") && access == (fixtureVerifies ? FILE_READ_ATTRIBUTES : GENERIC_READ));
    assert(share == (FILE_SHARE_READ | FILE_SHARE_WRITE) && disposition == OPEN_EXISTING);
    assert(flags == ((fixtureVerifies ? 0u : FILE_FLAG_NO_BUFFERING) | (single ? 0u : (DWORD)FILE_FLAG_OVERLAPPED)));
    if (openError) { SetLastError(openError); return INVALID_HANDLE_VALUE; }
    return FIXTURE_HANDLE;
}

static HANDLE mock_event(LPSECURITY_ATTRIBUTES attr, BOOL manual, BOOL set, LPCWSTR name)
{
    HANDLE event;
    assert(manual);
    event = CreateEventW(attr, manual, set, name);
    assert(event); eventCount++;
    return event;
}

static BOOL mock_close(HANDLE h)
{
    unsigned i;
    for (i = 0; i < ARRAYSIZE(requests); i++)
        assert(!requests[i].ov || (h != FIXTURE_HANDLE && h != requests[i].ov->hEvent));
    if (h == FIXTURE_HANDLE) { closes++; return TRUE; }
    assert(eventCount); eventCount--;
    return CloseHandle(h);
}

static BOOL mock_free(void *base, SIZE_T bytes, DWORD mode)
{
    unsigned i;
    assert(!fixtureVerifies);
    for (i = 0; i < ARRAYSIZE(requests); i++) {
        MEMORY_BASIC_INFORMATION info;
        if (!requests[i].buffer) continue;
        assert(VirtualQuery(requests[i].buffer, &info, sizeof(info)) && info.AllocationBase != base);
    }
    return VirtualFree(base, bytes, mode);
}

static BOOL mock_result(HANDLE file, OVERLAPPED *ov, DWORD *used, BOOL wait)
{
    Request *r = find_request(ov);
    DWORD error;
    assert(file == FIXTURE_HANDLE && used && ov);
    if (!r) {
        /* Synchronous completion of an overlapped submission. */
        *used = (DWORD)ov->InternalHigh;
        return TRUE;
    }
    if (!r->finished && !wait) { SetLastError(ERROR_IO_INCOMPLETE); return FALSE; }
    if (wait) complete(r);
    *used = r->bytes; error = r->error;
    pendingCompletes++;
    ZeroMemory(r, sizeof(*r));
    if (error) { SetLastError(error); return FALSE; }
    return TRUE;
}

static DWORD mock_wait(HANDLE h, DWORD timeout)
{
    Request *wanted = NULL, *newer = NULL;
    unsigned i;
    for (i = 0; i < ARRAYSIZE(requests); i++) {
        Request *r = &requests[i];
        if (!r->ov) continue;
        if (r->ov->hEvent == h) wanted = r;
        if (r->sequence && !r->finished && (!newer || newer->sequence < r->sequence)) newer = r;
    }
    if (!wanted) return WaitForSingleObject(h, 0);
    if (!wanted->finished && !wanted->cancelled &&
            (wanted->sequence ? stallReads : (reads && stallPostReadControl))) {
        assert(timeout != INFINITE && waitTimeouts < 100);
        waitTimeouts++; return WAIT_TIMEOUT;
    }
    /* Finish a later offset while the consumer is waiting for the oldest one. */
    if (wanted->sequence && newer && newer->sequence > wanted->sequence) complete(newer);
    complete(wanted);
    return WAIT_OBJECT_0;
}

static BOOL mock_cancel(HANDLE h, OVERLAPPED *ov)
{
    BOOL found = FALSE;
    unsigned i;
    assert(h == FIXTURE_HANDLE); ++cancelCalls;
    for (i = 0; i < ARRAYSIZE(requests); i++) {
        Request *r = &requests[i];
        if (!r->ov || (ov && ov != r->ov) || r->finished) continue;
        if (cancelRace) {
            complete(r); drainedRace = TRUE;
        } else {
            /* Cancellation itself doesn't release the buffer or OVERLAPPED. */
            r->cancelled = TRUE; found = TRUE;
        }
    }
    if (!found) SetLastError(ERROR_NOT_FOUND);
    return found;
}

static BOOL mock_extent(LONGLONG offset, void *buffer, DWORD bytes, LPDWORD used, LPOVERLAPPED ov);

static BOOL mock_control(HANDLE file, DWORD code, LPVOID in, DWORD inBytes, LPVOID out,
    DWORD outBytes, LPDWORD used, LPOVERLAPPED ov)
{
    DWORD size, error = 0;
    assert(file == FIXTURE_HANDLE && (single ? ov == NULL : ov != NULL));
    switch (code) {
    case IOCTL_DISK_VERIFY: {
        VERIFY_INFORMATION *extent = in;
        assert(fixtureVerifies && extent && inBytes == sizeof(*extent) && !out && !outBytes);
        ++verifies;
        return mock_extent(extent->StartingOffset.QuadPart, extent, extent->Length, used, ov);
    }
    case IOCTL_DISK_GET_DRIVE_GEOMETRY_EX:
        assert(outBytes >= sizeof(DISK_GEOMETRY_EX)); size = sizeof(DISK_GEOMETRY_EX);
        ((DISK_GEOMETRY_EX *)out)->Geometry.BytesPerSector = logicalBytes;
        ((DISK_GEOMETRY_EX *)out)->Geometry.MediaType = RemovableMedia;
        ((DISK_GEOMETRY_EX *)out)->DiskSize.QuadPart = fixtureLength;
        break;
    case IOCTL_STORAGE_GET_DEVICE_NUMBER:
        assert(outBytes >= sizeof(STORAGE_DEVICE_NUMBER)); size = sizeof(STORAGE_DEVICE_NUMBER);
        ((STORAGE_DEVICE_NUMBER *)out)->DeviceNumber = 2;
        break;
    default:
        assert(code == IOCTL_STORAGE_CHECK_VERIFY2 && outBytes == sizeof(DWORD));
        size = sizeof(DWORD);
        if (postReadError && (reads || verifies)) error = postReadError;
        *(DWORD *)out = swapAfterReports && reports >= swapAfterReports ? 8 : 7;
    }
    controlCalls++;
    if (ov && pendingControls && (controlCalls % 2 || (reads && stallPostReadControl))) {
        if (used) *used = 0;
        pendingControlCalls++;
        submit(ov, NULL, size, error, 0); return FALSE;
    }
    if (used) *used = size;
    if (ov) { ov->InternalHigh = size; SetEvent(ov->hEvent); }
    if (error) { SetLastError(error); return FALSE; }
    return TRUE;
}

static BOOL mock_seek(HANDLE file, LARGE_INTEGER offset, PLARGE_INTEGER result, DWORD method)
{
    (void)result;
    assert(!fixtureVerifies && single && file == FIXTURE_HANDLE && method == FILE_BEGIN && offset.QuadPart % logicalBytes == 0);
    filePointer = offset.QuadPart;
    return TRUE;
}

static BOOL mock_extent(LONGLONG offset, void *buffer, DWORD bytes, LPDWORD used, LPOVERLAPPED ov)
{
    LONGLONG first = offset / logicalBytes;
    DWORD sectors = bytes / logicalBytes, delivered = fixtureVerifies ? 0 : bytes, error = 0;
    unsigned sequence = reads + verifies;
    assert(offset >= 0 && offset % logicalBytes == 0 && bytes && bytes <= MIB && bytes % logicalBytes == 0);
    assert(first >= firstRequested && sectors <= lastRequested - first + 1);
    if (bad[0] < 0 && bad[1] < 0) {
        assert(first == nextSubmit);
        nextSubmit += sectors;
    }
    if (sequence == 1) firstReadBytes = bytes;
    if (readError && (!failAt || sequence == failAt)) { error = readError; faultLba = first; }
    if ((bad[0] >= first && bad[0] < first + sectors) || (bad[1] >= first && bad[1] < first + sectors))
        error = ERROR_CRC;
    if (sequence == shortAt) { delivered = fixtureVerifies ? 1 : bytes - logicalBytes / 2; shortBytes = delivered; faultLba = first; }
    if (ov && !(mixImmediate && sequence % 3 == 0) && !(error && failImmediately)) {
        if (used) *used = 0;
        submit(ov, buffer, error ? 0 : delivered, error, sequence);
        return FALSE;
    }
    immediateReads++;
    if (error) { SetLastError(error); return FALSE; }
    if (used) *used = delivered;
    if (ov) { ov->InternalHigh = delivered; SetEvent(ov->hEvent); }
    return TRUE;
}

static BOOL mock_read(HANDLE file, LPVOID buffer, DWORD bytes, LPDWORD used, LPOVERLAPPED ov)
{
    LONGLONG offset = ov ? (LONGLONG)(((ULONGLONG)ov->OffsetHigh << 32) | ov->Offset) : filePointer;
    assert(!fixtureVerifies && file == FIXTURE_HANDLE && (single ? ov == NULL : ov != NULL));
    assert(((ULONG_PTR)buffer % logicalBytes) == 0);
    ++reads;
    return mock_extent(offset, buffer, bytes, used, ov);
}

#define SetupDiCreateDeviceInfoList mock_create_set
#define SetupDiOpenDeviceInterfaceW mock_interface
#define SetupDiDestroyDeviceInfoList mock_destroy_set
#define CreateEventW mock_event
#define CreateFileW mock_open
#define CloseHandle mock_close
#define DeviceIoControl mock_control
#define SetFilePointerEx mock_seek
#define ReadFile mock_read
#define GetOverlappedResult mock_result
#define WaitForSingleObject mock_wait
#define CancelIoEx mock_cancel
#define VirtualFree mock_free
#include "../../src/native/disk/sector_io.c"

static int __cdecl check_cancel(void)
{
    return cancelAtStart || (cancelAfterReports && reports >= cancelAfterReports) ||
        (cancelAfterTimeouts && waitTimeouts >= cancelAfterTimeouts);
}

static int __cdecl collect(LONGLONG first, LONGLONG count, DWORD error)
{
    assert(count > 0 && first == nextReported && count <= lastRequested + 1 - first);
    if (error) {
        assert(error == ERROR_CRC && (first == bad[0] || first == bad[1]));
        assert(count == 1 || (count == 2 && bad[0] + 1 == bad[1]));
        unreadable += count;
    } else {
        assert(bad[0] < first || bad[0] >= first + count);
        assert(bad[1] < first || bad[1] >= first + count);
        readable += count;
    }
    ++reports;
    nextReported = first + count;
    return reports != rejectCallbackAt;
}

static void reset(DWORD logicalSector)
{
    unsigned i;
    for (i = 0; i < ARRAYSIZE(requests); i++) assert(!requests[i].ov);
    assert(!eventCount);
    logicalBytes = logicalSector; fixtureLength = DRIVE_BYTES;
    opens = closes = reads = verifies = reports = peakReads = completedHigh = outOfOrder = 0;
    shortAt = failAt = swapAfterReports = rejectCallbackAt = cancelAfterReports = 0;
    cancelCalls = cancelledReads = waitTimeouts = cancelAfterTimeouts = 0;
    firstReadBytes = pendingControlCalls = controlCalls = pendingCompletes = immediateReads = 0;
    single = mixImmediate = failImmediately = stallReads = cancelRace = drainedRace = FALSE;
    fixtureVerifies = cancelAtStart = stallPostReadControl = FALSE;
    pendingControls = TRUE;
    openError = readError = postReadError = shortBytes = 0;
    bad[0] = bad[1] = faultLba = -1;
    firstRequested = FIRST_LBA; filePointer = -1;
    readable = unreadable = 0;
}

static void run_check(LONGLONG count, DWORD expectedError, int expectedAttempted, const DWORD *selectedDepth)
{
    int attempted = -1;
    DWORD error;
    unsigned i;
    lastRequested = firstRequested + (count - 1);
    nextReported = nextSubmit = firstRequested;
    if (fixtureVerifies && single)
        error = DmVerifySector(L"synthetic-disk", 2, fixtureLength, logicalBytes, firstRequested, 7, &attempted);
    else if (fixtureVerifies && selectedDepth)
        error = DmVerifyRangeWithDepth(L"synthetic-disk", 2, fixtureLength, logicalBytes, firstRequested,
            count, 7, *selectedDepth, check_cancel, collect, &attempted);
    else if (fixtureVerifies)
        error = DmVerifyRange(L"synthetic-disk", 2, fixtureLength, logicalBytes, firstRequested,
            count, 7, check_cancel, collect, &attempted);
    else if (single)
        error = DmProbeSector(L"synthetic-disk", 2, fixtureLength, logicalBytes, firstRequested, 7, &attempted);
    else if (selectedDepth)
        error = DmProbeRangeWithDepth(L"synthetic-disk", 2, fixtureLength, logicalBytes, firstRequested,
            count, 7, *selectedDepth, check_cancel, collect, &attempted);
    else
        error = DmProbeRange(L"synthetic-disk", 2, fixtureLength, logicalBytes, firstRequested, count,
            7, check_cancel, collect, &attempted);
    if (error != expectedError || attempted != expectedAttempted)
        fprintf(stderr, "Unexpected result: error %lu/%lu, attempted %d/%d, reads %u, reports %u\n",
            error, expectedError, attempted, expectedAttempted, reads, reports);
    assert(error == expectedError && attempted == expectedAttempted);
    assert(closes == (unsigned)(opens != 0 && !openError) && !eventCount);
    for (i = 0; i < ARRAYSIZE(requests); i++) assert(!requests[i].ov);
}

static void check(LONGLONG count, DWORD expectedError, int expectedAttempted)
{
    const DWORD depth = DEPTH;
    run_check(count, expectedError, expectedAttempted, &depth);
}

static void check_configured_depth(void)
{
    static const DWORD sectorSizes[] = {512, 4096};
    static const DWORD smallRangeDepths[] = {1, 3, 8, 16, MAX_TEST_DEPTH};
    static const DWORD invalidDepths[] = {0, MAX_TEST_DEPTH + 1, MAXDWORD};
    DWORD depth, i, j;
    for (depth = 1; depth <= MAX_TEST_DEPTH; ++depth) {
        /* At every setting, run a range long enough to refill the queue. */
        reset(512);
        run_check(64LL * MIB / logicalBytes, ERROR_SUCCESS, 1, &depth);
        assert(peakReads == depth && reads == 64 && readable == 64LL * MIB / logicalBytes);
        assert(depth == 1 ? !outOfOrder : outOfOrder);
    }
    for (i = 0; i < ARRAYSIZE(sectorSizes); ++i) {
        for (j = 0; j < ARRAYSIZE(smallRangeDepths); ++j) {
            depth = smallRangeDepths[j];
            reset(sectorSizes[i]);
            run_check(MIB / logicalBytes, ERROR_SUCCESS, 1, &depth);
            assert(peakReads == depth && reads == depth && readable == MIB / logicalBytes);
        }
    }
    depth = MAX_TEST_DEPTH;
    reset(4096);
    run_check(1, ERROR_SUCCESS, 1, &depth);
    assert(peakReads == 1 && reads == 1 && readable == 1);
    reset(512); stallReads = TRUE; cancelAfterTimeouts = 1;
    run_check(64LL * MIB / logicalBytes, ERROR_OPERATION_ABORTED, 1, &depth);
    assert(!reports && reads == depth && cancelledReads == depth);
    for (i = 0; i < ARRAYSIZE(invalidDepths); ++i) {
        reset(512);
        run_check(2048, ERROR_INVALID_PARAMETER, 0, &invalidDepths[i]);
        assert(!opens && !reads && !reports);
    }
    puts("PASS  Every depth from 1 to 32 limits outstanding reads. Small ranges, cancellation at depth 32 and invalid depths are covered.");
}

static void check_device_verification(void)
{
    DWORD depth = 5;
    reset(4096); single = fixtureVerifies = TRUE;
    firstRequested = fixtureLength / logicalBytes - 1;
    check(1, ERROR_SUCCESS, 1);
    assert(opens == 1 && verifies == 1 && !reads && filePointer == -1);
    reset(512); single = fixtureVerifies = TRUE; openError = ERROR_ACCESS_DENIED;
    check(1, openError, 0);
    assert(opens == 1 && !verifies && !reads);
    reset(512); single = fixtureVerifies = TRUE; readError = ERROR_NOT_SUPPORTED;
    check(1, readError, 1);
    assert(opens == 1 && verifies == 1 && !reads);
    reset(512); single = fixtureVerifies = TRUE; shortAt = 1;
    check(1, ERROR_INVALID_DATA, 1);
    puts("PASS  Single-sector verification opens an attribute-only handle and checks the exact extent without reading, seeking or returning contents.");

    reset(4096); fixtureVerifies = TRUE; mixImmediate = TRUE;
    fixtureLength = LLONG_MAX - LLONG_MAX % logicalBytes;
    firstRequested = fixtureLength / logicalBytes - 8193;
    run_check(8193, ERROR_SUCCESS, 1, &depth);
    assert(!reads && verifies == 33 && readable == 8193 && outOfOrder && immediateReads && peakReads <= depth);
    reset(512); fixtureVerifies = TRUE; bad[0] = FIRST_LBA + 14;
    check(2048, ERROR_SUCCESS, 1);
    assert(readable == 2047 && unreadable == 1 && peakReads == DEPTH && !reads);
    reset(512); fixtureVerifies = TRUE; readError = ERROR_NOT_SUPPORTED; failImmediately = TRUE;
    check(65536, readError, 1);
    assert(verifies == 1 && opens == 1 && !reads && !reports);
    reset(512); fixtureVerifies = TRUE; readError = ERROR_ACCESS_DENIED;
    check(65536, readError, 1);
    assert(verifies == DEPTH && !reads && !reports);
    reset(512); fixtureVerifies = TRUE; stallReads = TRUE; cancelAfterTimeouts = 2;
    check(65536, ERROR_OPERATION_ABORTED, 1);
    assert(!reports && !reads && verifies == DEPTH && cancelledReads == DEPTH);
    reset(4096); fixtureVerifies = TRUE; postReadError = ERROR_MEDIA_CHANGED;
    check(256, ERROR_MEDIA_CHANGED, 2);
    assert(verifies && !reports && !reads);
    reset(512); fixtureVerifies = TRUE; firstRequested = fixtureLength / logicalBytes;
    check(1, ERROR_INVALID_PARAMETER, 0);
    assert(!opens && !verifies && !reads);
    puts("PASS  Queued device checks cover exact 64-bit ranges, isolate media errors, preserve order and drain on denial, cancellation or media change.");
}

int main(void)
{
    LONGLONG total;
    for (BOOL verify = FALSE; verify <= TRUE; ++verify) {
        reset(512);
        fixtureVerifies = verify;
        run_check(2048, ERROR_SUCCESS, 1, NULL);
        assert(peakReads == 2 && reads + verifies == 2 && firstReadBytes == MIB / 2 && readable == 2048);
    }
    puts("PASS  Both app range entry points issue at most two concurrent requests and cover the full range.");
    reset(512);
    check(MIB / logicalBytes, 0, 1);
    assert(peakReads == DEPTH && reads == DEPTH && firstReadBytes == MIB / DEPTH);
    assert(outOfOrder && pendingControlCalls && readable == MIB / logicalBytes);
    reset(4096);
    check(MIB / logicalBytes, 0, 1);
    assert(peakReads == DEPTH && reports == DEPTH && readable == 256);
    puts("PASS  Small 1-MiB ranges queue eight independent 128-KiB reads on both sector sizes and publish out-of-order completions in LBA order.");

    check_configured_depth();

    reset(512);
    check(2LL * MIB / logicalBytes, 0, 1);
    assert(peakReads == DEPTH && reads == DEPTH && firstReadBytes == 256 * 1024 && readable == 4096);
    reset(512);
    total = (512LL * MIB) / logicalBytes;
    check(total, 0, 1);
    assert(peakReads == DEPTH && opens == 1 && reads == 512 && firstReadBytes == MIB);
    assert(reports == reads && readable == total && !unreadable && outOfOrder);
    reset(512);
    mixImmediate = TRUE;
    check(32LL * MIB / logicalBytes, 0, 1);
    assert(immediateReads && outOfOrder && pendingCompletes && readable == 65536);
    puts("PASS  Large ranges reach eight concurrent 1-MiB transfers, handle mixed immediate/pending completions and overlap metadata correctly.");

    reset(4096);
    bad[0] = FIRST_LBA + 7; bad[1] = FIRST_LBA + 8;
    check(256, 0, 1);
    assert(readable == 254 && unreadable == 2 && reads < 64);
    reset(512); shortAt = 2;
    check(32LL * MIB / logicalBytes, ERROR_HANDLE_EOF, 1);
    assert(reads > shortAt && nextReported == faultLba + shortBytes / logicalBytes && cancelledReads);
    reset(512); readError = ERROR_IO_DEVICE; failAt = 2;
    check(32LL * MIB / logicalBytes, ERROR_IO_DEVICE, 1);
    assert(nextReported == faultLba && reads > failAt && cancelledReads);
    reset(512); readError = ERROR_ACCESS_DENIED; failAt = 2; failImmediately = TRUE;
    check(32LL * MIB / logicalBytes, readError, 1);
    assert(nextReported == faultLba && readable > 0 && reads == failAt);
    reset(512); openError = ERROR_ACCESS_DENIED;
    check(2048, openError, 0);
    assert(opens == 1 && !reads && !reports);
    reset(512); postReadError = ERROR_NOT_READY;
    check(2048, postReadError, 2);
    assert(reads && !reports && cancelledReads);
    reset(512); swapAfterReports = 1;
    check(4096, ERROR_MEDIA_CHANGED, 2);
    assert(reports == 1 && readable > 0 && cancelledReads);
    puts("PASS  CRC isolation, short transfers, immediate/queued failures, denial and stale media stop at the verified prefix.");

    reset(512); cancelAtStart = TRUE;
    check(65536, ERROR_OPERATION_ABORTED, 0);
    assert(!opens && !reads && !reports);
    reset(512); cancelAfterReports = 3;
    check(65536, ERROR_OPERATION_ABORTED, 1);
    assert(reports == 3 && readable == 3 * 2048 && cancelledReads && cancelCalls);
    reset(512); stallReads = TRUE; cancelAfterTimeouts = 2;
    check(65536, ERROR_OPERATION_ABORTED, 1);
    assert(!reports && waitTimeouts == 2 && cancelledReads == DEPTH);
    reset(512); stallPostReadControl = TRUE; cancelAfterTimeouts = 2;
    check(65536, ERROR_OPERATION_ABORTED, 1);
    assert(!reports && waitTimeouts == 2 && cancelledReads && pendingControlCalls);
    reset(512); rejectCallbackAt = 2;
    check(65536, ERROR_OPERATION_ABORTED, 1);
    assert(reports == 2 && cancelledReads);
    reset(512); rejectCallbackAt = 1; cancelRace = TRUE;
    check(65536, ERROR_OPERATION_ABORTED, 1);
    assert(reports == 1 && drainedRace && !cancelledReads);
    puts("PASS  Cancellation while waiting, callback aborts and the completion/cancel race drain every request before memory/events/handle release.");

    reset(512); firstRequested = 0;
    total = fixtureLength / logicalBytes;
    check(total, 0, 1);
    assert(reads == 8192 && reports == reads && readable == total);
    reset(4096); fixtureLength = LLONG_MAX - LLONG_MAX % logicalBytes;
    total = (5LL * 1024 * MIB) / logicalBytes + 3;
    firstRequested = fixtureLength / logicalBytes - total;
    check(total, 0, 1);
    assert(reads == 5121 && readable == total && nextReported == fixtureLength / logicalBytes);
    reset(512); total = (1LL << 32) + 1;
    fixtureLength = total * logicalBytes; firstRequested = 0; cancelAfterReports = 3;
    check(total, ERROR_OPERATION_ABORTED, 1);
    assert(reports == 3 && readable == 3 * 2048);
    reset(4096); firstRequested = DRIVE_BYTES / logicalBytes - 3;
    check(3, 0, 1);
    assert(readable == 3 && reads == 1);
    reset(4096); firstRequested = DRIVE_BYTES / logicalBytes - 1;
    check(2, ERROR_INVALID_PARAMETER, 0);
    assert(!opens && !reads);
    puts("PASS  Whole disks, clipped tails and 64-bit byte/sector boundaries stay inside the requested interval.");

    reset(4096); single = TRUE; check(1, 0, 1);
    assert(reads == 1 && !reports && immediateReads == 1);
    reset(512); single = TRUE; readError = ERROR_CRC; check(1, readError, 1);
    reset(512); single = TRUE; shortAt = 1; check(1, ERROR_HANDLE_EOF, 1);
    reset(512); single = TRUE; postReadError = ERROR_NOT_READY; check(1, postReadError, 2);
    reset(512); single = TRUE; openError = ERROR_ACCESS_DENIED; check(1, openError, 0);
    puts("PASS  Explicit single-sector reads retain their synchronous, one-read semantics.");
    reset(512); fixtureElevated = FALSE; single = TRUE;
    check(1, ERROR_ACCESS_DENIED, 0);
    assert(!opens && !reads && !reports);
    single = FALSE;
    check(256, ERROR_ACCESS_DENIED, 0);
    assert(!opens && !reads && !reports);
    elevationError = ERROR_INVALID_HANDLE;
    check(256, ERROR_INVALID_HANDLE, 0);
    assert(!opens && !reads && !reports);
    puts("PASS  Standard or indeterminate access stops single and range raw reads before opening a disk.");
    check_device_verification();
    return 0;
}
