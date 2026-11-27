#include "page_decode.h"
#include <stdlib.h>
#include <string.h>

/* Versioned native x64 record layouts from System Informer phnt's ntpfapi.h and
   ntmmapi.h. Use memcpy for fields because a fixture or wire buffer may be unaligned. */
#define INVALID_REPLY 0xc000003eu
#define NO_MEMORY_STATUS 0xc0000017u
#define SOURCE_KEY_MASK UINT64_C(0xffffffffffff)
enum {
    SOURCE_HEADER = 16,
    SOURCE_STRIDE = 96,
    PAGE_HEADER = 192,
    PAGE_STRIDE = 24
};

typedef struct SourceEntry {
    uint64_t key, instance;
    int pid;
    char image[17];
} SourceEntry;
struct RamSources {
    int count;
    SourceEntry entries[1];
};

static int32_t i32(const BYTE *p)
{
    int32_t v;
    memcpy(&v, p, sizeof(v));
    return v;
}
static int64_t i64(const BYTE *p)
{
    int64_t v;
    memcpy(&v, p, sizeof(v));
    return v;
}
static uint64_t u64(const BYTE *p)
{
    uint64_t v;
    memcpy(&v, p, sizeof(v));
    return v;
}

static int compare_range(const void *a, const void *b)
{
    const RamRange *left = a, *right = b;
    return left->first < right->first ? -1 : left->first > right->first;
}

ULONG __cdecl DmRamDecodeRanges(const BYTE *data, int size, int version, RamRangeCallback emit)
{
    int header = version == 2 ? 16 : 8, count, i;
    RamRange *ranges;
    ULONG status = 0;
    if (!data || !emit || size < header || (version != 1 && version != 2) || i32(data) != version)
        return INVALID_REPLY;
    count = i32(data + (version == 2 ? 8 : 4));
    if (count < 1 || count > (size - header) / 16)
        return INVALID_REPLY;
    ranges = calloc((size_t)count, sizeof(*ranges));
    if (!ranges)
        return NO_MEMORY_STATUS;
    for (i = 0; i < count; ++i) {
        const BYTE *p = data + header + i * 16;
        ranges[i].first = i64(p);
        ranges[i].count = i64(p + 8);
        if (ranges[i].first < 0 || ranges[i].count < 1 || ranges[i].first > INT64_MAX - ranges[i].count) {
            status = INVALID_REPLY;
            break;
        }
    }
    if (!status) {
        qsort(ranges, (size_t)count, sizeof(*ranges), compare_range);
        for (i = 1; i < count; ++i)
            if (ranges[i].first < ranges[i - 1].first + ranges[i - 1].count) {
                status = INVALID_REPLY;
                break;
            }
    }
    if (!status)
        for (i = 0; i < count; ++i)
            emit(ranges[i].first, ranges[i].count);
    free(ranges);
    return status;
}

static int compare_source(const void *a, const void *b)
{
    const SourceEntry *left = a, *right = b;
    return left->key < right->key ? -1 : left->key > right->key;
}

RamSources *__cdecl DmRamDecodeSources(const BYTE *data, int size)
{
    RamSources *sources;
    int i, count;
    if (!data || size < SOURCE_HEADER || i32(data) != 8)
        return NULL;
    count = i32(data + 8);
    if (count <= 0 || count > (size - SOURCE_HEADER) / SOURCE_STRIDE)
        return NULL;
    sources = calloc(1, offsetof(RamSources, entries) + sizeof(SourceEntry) * (size_t)count);
    if (!sources)
        return NULL;
    for (i = 0; i < count; ++i) {
        const BYTE *p = data + SOURCE_HEADER + i * SOURCE_STRIDE;
        SourceEntry *row = &sources->entries[sources->count];
        if (i32(p) != 2 || i32(p + 4) <= 0 || !(u64(p + 24) & SOURCE_KEY_MASK))
            continue;
        row->pid = i32(p + 4);
        row->key = u64(p + 24) & SOURCE_KEY_MASK;
        row->instance = u64(p + 16);
        memcpy(row->image, p + 52, 16);
        ++sources->count;
    }
    qsort(sources->entries, (size_t)sources->count, sizeof(SourceEntry), compare_source);
    return sources;
}

void __cdecl DmRamFreeSources(RamSources *sources)
{
    if (sources) {
        SecureZeroMemory(sources->entries, (size_t)sources->count * sizeof(SourceEntry));
        free(sources);
    }
}

static const SourceEntry *find_unique(const RamSources *sources, uint64_t key)
{
    int low = 0, high;
    if (!key || !sources)
        return NULL;
    high = sources->count;
    while (low < high) {
        int mid = low + (high - low) / 2;
        if (sources->entries[mid].key < key)
            low = mid + 1;
        else
            high = mid;
    }
    if (low == sources->count || sources->entries[low].key != key ||
        (low + 1 < sources->count && sources->entries[low + 1].key == key))
        return NULL;
    return &sources->entries[low];
}

static RamKind classify(int use, int state)
{
    static const RamKind uses[] = {RAM_PROCESS, RAM_FILE,  RAM_OTHER, RAM_KERNEL, RAM_KERNEL, RAM_KERNEL,
                                   RAM_KERNEL,  RAM_OTHER, RAM_FILE,  RAM_OTHER,  RAM_OTHER,  RAM_KERNEL};
    if (state <= 1)
        return RAM_AVAILABLE;
    if (state == 5)
        return RAM_OTHER;
    return (unsigned)use < ARRAYSIZE(uses) ? uses[use] : RAM_UNKNOWN;
}

ULONG __cdecl DmRamDecodePages(const BYTE *data, int size, int64_t first, int count, const RamSources *before,
                               const RamSources *after, RamPageInfo *pages, int *kinds)
{
    int i;
    if (!data || (!pages && !kinds) || first < 0 || count < 1 || count > RAM_BATCH ||
        first > INT64_MAX - (count - 1) || size != PAGE_HEADER + count * PAGE_STRIDE || i32(data) != 1 ||
        i64(data + 8) != count)
        return INVALID_REPLY;
    for (i = 0; i < count; ++i) {
        const BYTE *p = data + PAGE_HEADER + PAGE_STRIDE * i;
        uint64_t identity = u64(p);
        int use = (int)(identity & 15), state = (int)((identity >> 4) & 7);
        int kind = classify(use, state);
        if (i64(p + 8) != first + i)
            return INVALID_REPLY;
        if (kinds)
            kinds[i] = kind;
        if (pages) {
            RamPageInfo *out = &pages[i];
            memset(out, 0, sizeof(*out));
            out->kind = kind;
            out->use = use;
            out->state = state;
            if (kind == RAM_PROCESS) {
                uint64_t key = (identity >> 9) & SOURCE_KEY_MASK;
                const SourceEntry *a = find_unique(before, key), *b = find_unique(after, key);
                if (a && b && a->pid == b->pid && a->instance == b->instance && !strcmp(a->image, b->image)) {
                    out->pid = a->pid;
                    MultiByteToWideChar(CP_ACP, 0, a->image, -1, out->name, ARRAYSIZE(out->name));
                }
            }
        }
    }
    return 0;
}
