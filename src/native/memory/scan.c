#include "scan_internal.h"
#include <stdlib.h>
#include <string.h>

/* One byte per inspected frame. Each subtree also keeps category totals so arbitrary
   PFN intervals can reuse complete subtrees and inspect only their two boundaries. */
typedef struct Counts {
    int64_t kind[RAM_KIND_COUNT];
} Counts;
typedef struct Branch {
    Counts total;
    void *child[256];
} Branch;
typedef struct Leaf {
    Counts total;
    BYTE page[256];
} Leaf;
struct RamCache {
    SRWLOCK lock;
    Branch root;
};

RamCache *__cdecl DmRamCacheCreate(void)
{
    RamCache *cache = calloc(1, sizeof(*cache));
    if (cache)
        InitializeSRWLock(&cache->lock);
    return cache;
}

static void clear_children(Branch *node, int shift)
{
    int i;
    for (i = 0; i < 256; ++i) {
        if (!node->child[i])
            continue;
        if (shift > 8)
            clear_children(node->child[i], shift - 8);
        free(node->child[i]);
    }
}

void __cdecl DmRamCacheFree(RamCache *cache)
{
    if (cache) {
        clear_children(&cache->root, 56);
        free(cache);
    }
}

static Leaf *leaf_for(Branch *node, uint64_t pfn, Counts **path, int create)
{
    int shift;
    path[0] = &node->total;
    for (shift = 56; shift >= 8; shift -= 8) {
        int index = (int)((pfn >> shift) & 255);
        void *child = node->child[index];
        if (!child && create) {
            child = calloc(1, shift == 8 ? sizeof(Leaf) : sizeof(Branch));
            node->child[index] = child;
        }
        if (!child)
            return NULL;
        path[8 - shift / 8] = child; /* Counts is the first member in leaves and branches. */
        if (shift == 8)
            return child;
        node = child;
    }
    return NULL;
}

DWORD __cdecl DmRamRecord(RamCache *cache, int64_t first, int count, const int *kinds)
{
    Counts *path[8];
    int i, pos, j;
    if (!cache || !kinds || first < 0 || count < 1 || first > INT64_MAX - count)
        return ERROR_INVALID_PARAMETER;
    for (i = 0; i < count; ++i)
        if ((unsigned)kinds[i] >= RAM_KIND_COUNT)
            return ERROR_INVALID_DATA;
    AcquireSRWLockExclusive(&cache->lock);
    /* Reserve the entire batch before updating counters so a failed allocation
       cannot leave a partial batch classified. Empty reserved branches are harmless. */
    for (pos = 0; pos < count;) {
        uint64_t pfn = (uint64_t)first + pos;
        if (!leaf_for(&cache->root, pfn, path, 1)) {
            ReleaseSRWLockExclusive(&cache->lock);
            return ERROR_NOT_ENOUGH_MEMORY;
        }
        pos += min(count - pos, 256 - (int)(pfn & 255));
    }
    for (pos = 0; pos < count;) {
        uint64_t pfn = (uint64_t)first + pos;
        int offset = (int)(pfn & 255), n = min(count - pos, 256 - offset);
        int delta[RAM_KIND_COUNT] = {0};
        Leaf *leaf = leaf_for(&cache->root, pfn, path, 0);
        for (i = 0; i < n; ++i) {
            int old = leaf->page[offset + i], code = kinds[pos + i] + 1;
            if (old == code)
                continue;
            if (old)
                --delta[old - 1];
            ++delta[code - 1];
            leaf->page[offset + i] = (BYTE)code;
        }
        for (i = 0; i < 8; ++i)
            for (j = 0; j < RAM_KIND_COUNT; ++j)
                path[i]->kind[j] += delta[j];
        pos += n;
    }
    ReleaseSRWLockExclusive(&cache->lock);
    return 0;
}

/* first and end are offsets from the start of this branch. */
static void summarize_range(const Branch *node, int shift, uint64_t first, uint64_t end, int64_t *result)
{
    uint64_t span = UINT64_C(1) << shift;
    int first_child = (int)(first >> shift);
    int last_child = (int)((end - 1) >> shift);
    for (int i = first_child; i <= last_child; ++i) {
        const void *child = node->child[i];
        if (!child)
            continue;
        uint64_t base = (uint64_t)i << shift;
        uint64_t from = max(base, first) - base;
        uint64_t to = min(base + span, end) - base;
        if (from == 0 && to == span) {
            const Counts *total = child;
            for (int k = 0; k < RAM_KIND_COUNT; ++k)
                result[k] += total->kind[k];
        } else if (shift == 8) {
            const Leaf *leaf = child;
            for (int j = (int)from; j < (int)to; ++j) {
                int code = leaf->page[j];
                if (code)
                    result[code - 1]++;
            }
        } else {
            summarize_range(child, shift - 8, from, to, result);
        }
    }
}

DWORD __cdecl DmRamSummary(RamCache *cache, int64_t first, int64_t count, int64_t *result)
{
    if (!cache || !result || first < 0 || count <= 0 || first > INT64_MAX - count)
        return ERROR_INVALID_PARAMETER;
    memset(result, 0, RAM_KIND_COUNT * sizeof(*result));
    AcquireSRWLockShared(&cache->lock);
    summarize_range(&cache->root, 56, (uint64_t)first, (uint64_t)(first + count), result);
    ReleaseSRWLockShared(&cache->lock);
    return 0;
}

DWORD ram_scan_with_reader(RamCache *cache, const RamRange *ranges, int count, RamReader reader,
                           RamCancelled cancelled, RamProgress progress, ULONG *query_status)
{
    int kinds[RAM_BATCH], i;
    int64_t completed = 0;
    if (!cache || !query_status || count < 0 || (count && !ranges))
        return ERROR_INVALID_PARAMETER;
    *query_status = 0;
    for (i = 0; i < count; ++i) {
        RamRange range = ranges[i];
        int64_t offset = 0;
        if (range.first < 0 || range.count < 1 || range.first > INT64_MAX - range.count ||
            range.count > INT64_MAX - completed)
            return ERROR_INVALID_PARAMETER;
        while (offset < range.count) {
            int n = (int)min(RAM_BATCH, range.count - offset);
            int64_t first = range.first + offset;
            DWORD error;
            if (cancelled && cancelled())
                return ERROR_CANCELLED;
            if (reader) {
                if (!reader(i, first, n, kinds))
                    return ERROR_OPERATION_ABORTED;
            } else {
                *query_status = DmRamPages(range, first, n, NULL, kinds);
                if (*query_status)
                    return ERROR_READ_FAULT;
            }
            if (cancelled && cancelled())
                return ERROR_CANCELLED;
            error = DmRamRecord(cache, first, n, kinds);
            if (error)
                return error;
            offset += n;
            completed += n;
            if (progress)
                progress(completed);
        }
    }
    return 0;
}

DWORD __cdecl DmRamScan(RamCache *cache, const RamRange *ranges, int count, RamCancelled cancelled,
                        RamProgress progress, ULONG *query_status)
{
    return ram_scan_with_reader(cache, ranges, count, NULL, cancelled, progress, query_status);
}
