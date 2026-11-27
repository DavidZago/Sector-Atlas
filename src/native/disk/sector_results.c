#include "disk_map.h"
#include <stdlib.h>
#include <string.h>

typedef struct {
    int64_t start, end; /* Exclusive end. */
    DmProbeValue probe;
} ResultRun;

struct DmResultMap {
    SRWLOCK lock;
    int64_t sectors, cached;
    ResultRun *runs;
    size_t used, capacity;
};

int __cdecl DmClassifyProbe(int error, int attempted)
{
    if (attempted == 2) return DM_CHANGED; /* Device identity could not be verified after I/O. */
    switch (error) {
    case ERROR_SUCCESS: return attempted ? DM_READABLE : DM_FAILED;
    case ERROR_CRC: case ERROR_SECTOR_NOT_FOUND: case ERROR_READ_FAULT:
        return attempted ? DM_READ_ERROR : DM_FAILED;
    case ERROR_ACCESS_DENIED: case ERROR_SHARING_VIOLATION: case ERROR_LOCK_VIOLATION:
    case ERROR_PRIVILEGE_NOT_HELD: return DM_DENIED;
    case ERROR_WRONG_DISK: case ERROR_FILE_INVALID: case ERROR_MEDIA_CHANGED: return DM_CHANGED;
    case ERROR_FILE_NOT_FOUND: case ERROR_PATH_NOT_FOUND: case ERROR_INVALID_DRIVE:
    case ERROR_BAD_UNIT: case ERROR_NOT_READY: case ERROR_NO_MEDIA_IN_DRIVE:
    case ERROR_DEVICE_NOT_CONNECTED: return DM_UNAVAILABLE;
    case ERROR_INVALID_DATA: case ERROR_BAD_LENGTH: case ERROR_HANDLE_EOF:
    case ERROR_INVALID_PARAMETER: case ERROR_ARITHMETIC_OVERFLOW: return DM_INVALID;
    case ERROR_OPERATION_ABORTED: case ERROR_CANCELLED: return DM_CANCELLED;
    default: return DM_FAILED;
    }
}

void __cdecl DmDescribeCheck(int error, int attempted, DmCheckMode mode, DmProbeValue *out)
{
    if (!out) return;
    out->error = error;
    out->flags = attempted ? DM_OPERATION_ATTEMPTED : 0;
    out->status = DmClassifyProbe(error, attempted);
    if (mode == DM_CHECK_VERIFY) {
        out->flags |= DM_OPERATION_VERIFY;
        if (out->status == DM_READABLE) out->status = DM_VERIFIED;
        else if (out->status == DM_READ_ERROR) out->status = DM_VERIFY_ERROR;
        else if (attempted == 1 && (error == ERROR_INVALID_FUNCTION || error == ERROR_NOT_SUPPORTED ||
                 error == ERROR_CALL_NOT_IMPLEMENTED || error == ERROR_BAD_COMMAND))
            out->status = DM_VERIFY_UNSUPPORTED;
    }
}

static unsigned char cell_state(int status)
{
    switch (status) {
    case DM_UNKNOWN: return DM_CELL_UNKNOWN;
    case DM_READABLE: return DM_CELL_READABLE;
    case DM_READ_ERROR: return DM_CELL_UNREADABLE;
    case DM_DENIED: return DM_CELL_RESTRICTED;
    case DM_VERIFIED: return DM_CELL_VERIFIED;
    case DM_VERIFY_ERROR: return DM_CELL_VERIFY_ERROR;
    case DM_VERIFY_UNSUPPORTED: return DM_CELL_VERIFY_UNSUPPORTED;
    default: return DM_CELL_ERROR;
    }
}

DmResultMap *__cdecl DmCreateResultMap(int64_t count)
{
    DmResultMap *map;
    if (count <= 0) return NULL;
    map = (DmResultMap *)calloc(1, sizeof(*map));
    if (map) {
        InitializeSRWLock(&map->lock);
        map->sectors = count;
    }
    return map;
}

void __cdecl DmFreeResultMap(DmResultMap *map)
{
    if (!map) return;
    free(map->runs);
    free(map);
}

int64_t __cdecl DmCachedCount(DmResultMap *map)
{
    int64_t cached;
    if (!map) return 0;
    AcquireSRWLockShared(&map->lock);
    cached = map->cached;
    ReleaseSRWLockShared(&map->lock);
    return cached;
}

static size_t first_ending_after(const DmResultMap *map, int64_t lba)
{
    size_t left = 0, right = map->used;
    while (left < right) {
        size_t mid = left + (right - left) / 2;
        if (map->runs[mid].end <= lba) left = mid + 1;
        else right = mid;
    }
    return left;
}

DWORD __cdecl DmGetResult(DmResultMap *map, int64_t lba, DmProbeValue *out)
{
    size_t i;
    if (!map || lba < 0 || lba >= map->sectors || !out) return ERROR_INVALID_PARAMETER;
    AcquireSRWLockShared(&map->lock);
    i = first_ending_after(map, lba);
    if (i < map->used && map->runs[i].start <= lba) *out = map->runs[i].probe;
    else memset(out, 0, sizeof(*out));
    ReleaseSRWLockShared(&map->lock);
    return ERROR_SUCCESS;
}

static int same_probe(DmProbeValue a, DmProbeValue b)
{
    return a.status == b.status && a.error == b.error && a.flags == b.flags;
}

static int reserve_runs(DmResultMap *map, size_t needed)
{
    size_t capacity;
    ResultRun *runs;
    if (needed <= map->capacity) return 1;
    if (needed > SIZE_MAX / sizeof(*runs)) return 0;
    capacity = max(16, needed);
    if (map->capacity <= SIZE_MAX / sizeof(*runs) / 2)
        capacity = max(capacity, 2 * map->capacity);
    runs = (ResultRun *)realloc(map->runs, capacity * sizeof(*runs));
    if (!runs) return 0;
    map->runs = runs;
    map->capacity = capacity;
    return 1;
}

DWORD __cdecl DmRecordResult(DmResultMap *map, int64_t first, int64_t count, DmProbeValue value)
{
    ResultRun replacement[3], inserted;
    size_t a, b, n = 0, needed;
    int64_t end, overlap = 0;
    if (!map || first < 0 || first >= map->sectors || count <= 0 || count > map->sectors - first)
        return ERROR_INVALID_PARAMETER;
    if (value.status == DM_UNKNOWN || value.status == DM_CANCELLED || value.status == DM_CHANGED)
        return ERROR_SUCCESS;
    end = first + count;
    inserted.start = first;
    inserted.end = end;
    inserted.probe = value;
    AcquireSRWLockExclusive(&map->lock);
    a = first_ending_after(map, first);
    for (b = a; b < map->used && map->runs[b].start < end; ++b)
        overlap += min(map->runs[b].end, end) - max(map->runs[b].start, first);

    /* Save unaffected left/right fragments. Merge an identical neighbor on either side. */
    if (a < b && map->runs[a].start < first) {
        if (same_probe(map->runs[a].probe, value)) inserted.start = map->runs[a].start;
        else {
            replacement[n] = map->runs[a];
            replacement[n++].end = first;
        }
    } else if (a && map->runs[a - 1].end == first && same_probe(map->runs[a - 1].probe, value)) {
        inserted.start = map->runs[--a].start;
    }
    if (b && map->runs[b - 1].end > end) {
        if (same_probe(map->runs[b - 1].probe, value)) inserted.end = map->runs[b - 1].end;
        replacement[n++] = inserted;
        if (inserted.end == end) {
            replacement[n] = map->runs[b - 1];
            replacement[n++].start = end;
        }
    } else {
        if (b < map->used && map->runs[b].start == end && same_probe(map->runs[b].probe, value))
            inserted.end = map->runs[b++].end;
        replacement[n++] = inserted;
    }
    needed = map->used - (b - a) + n;
    if (!reserve_runs(map, needed)) {
        ReleaseSRWLockExclusive(&map->lock);
        return ERROR_NOT_ENOUGH_MEMORY;
    }
    memmove(map->runs + a + n, map->runs + b, (map->used - b) * sizeof(*map->runs));
    memcpy(map->runs + a, replacement, n * sizeof(*replacement));
    map->used = needed;
    map->cached += count - overlap;
    ReleaseSRWLockExclusive(&map->lock);
    return ERROR_SUCCESS;
}

DWORD __cdecl DmSummarizeCells(DmResultMap *map, const DmPage *page, unsigned char *states,
    DmCellCheckCounts *counts, int capacity)
{
    int i;
    size_t run;
    if (!map || !page || !states || page->first < 0 || page->count <= 0 || page->count > map->sectors - page->first ||
        capacity < page->cells || page->stride <= 0 || page->cells != 1 + (page->count - 1) / page->stride)
        return ERROR_INVALID_PARAMETER;
    AcquireSRWLockShared(&map->lock);
    run = first_ending_after(map, page->first);
    for (i = 0; i < page->cells; ++i) {
        int64_t first, count;
        DmCellCheckCounts totals = {0};
        DmPageCell(page, i, &first, &count);
        int64_t end = first + count;
        totals.sectors[DM_CELL_UNKNOWN] = count;
        while (run < map->used && map->runs[run].start < end) {
            const ResultRun *cached = &map->runs[run];
            int64_t overlap = min(end, cached->end) - max(first, cached->start);
            totals.sectors[DM_CELL_UNKNOWN] -= overlap;
            totals.sectors[cell_state(cached->probe.status)] += overlap;
            if (cached->end > end) break;
            ++run;
        }
        states[i] = DM_CELL_PARTIAL;
        for (unsigned char state = 0; state < _countof(totals.sectors); ++state) {
            if (totals.sectors[state] == count) { states[i] = state; break; }
        }
        if (counts) counts[i] = totals;
    }
    ReleaseSRWLockShared(&map->lock);
    return ERROR_SUCCESS;
}

DWORD __cdecl DmCellStates(DmResultMap *map, const DmPage *page, unsigned char *out, int capacity)
{
    return DmSummarizeCells(map, page, out, NULL, capacity);
}
