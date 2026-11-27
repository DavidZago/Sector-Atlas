#include "page_decode.h"
#include <stdlib.h>
#include <string.h>

typedef ULONG(NTAPI *NtQueryFn)(ULONG, void *, ULONG, ULONG *);
typedef ULONG(NTAPI *AcquireFn)(ULONG *, ULONG, ULONG, void **);
typedef void(NTAPI *ReleaseFn)(void *);
typedef struct QueryFunctions {
    NtQueryFn query;
    AcquireFn acquire;
    ReleaseFn release;
} QueryFunctions;
typedef struct QueryEnvelope {
    ULONG version, magic, operation;
    void *data;
    ULONG size;
} QueryEnvelope;
typedef struct Buffer {
    BYTE *bytes;
    int length, capacity;
} Buffer;
static INIT_ONCE load_once = INIT_ONCE_STATIC_INIT;
static QueryFunctions api;
enum {
    PAGE_OP = 6,
    SOURCE_OP = 8,
    RANGE_OP = 17,
    HEADER = 192,
    STRIDE = 24
};
#define TOO_SMALL 0xc0000023u
#define LENGTH_MISMATCH 0xc0000004u
#define UNSUPPORTED 0xc00000bbu
#define BAD_REPLY 0xc000003eu
#define BAD_REQUEST 0xc00000efu
#define NO_MEMORY_STATUS 0xc0000017u

static BOOL CALLBACK load_api(PINIT_ONCE once, void *param, void **context)
{
    HMODULE ntdll = GetModuleHandleW(L"ntdll.dll");
    FARPROC addr;
    (void)once;
    (void)param;
    (void)context;
    if (!ntdll)
        return FALSE;
    addr = GetProcAddress(ntdll, "NtQuerySystemInformation");
    memcpy(&api.query, &addr, sizeof(addr));
    addr = GetProcAddress(ntdll, "RtlAcquirePrivilege");
    memcpy(&api.acquire, &addr, sizeof(addr));
    addr = GetProcAddress(ntdll, "RtlReleasePrivilege");
    memcpy(&api.release, &addr, sizeof(addr));
    return api.query && api.acquire && api.release;
}

/* The privilege stays scoped to one synchronous query on this thread. */
static ULONG begin_query(void **privilege)
{
    SYSTEM_INFO system, process;
    ULONG profile_single_process = 13;
    GetNativeSystemInfo(&system);
    GetSystemInfo(&process);
    if (system.wProcessorArchitecture != PROCESSOR_ARCHITECTURE_AMD64 ||
        process.wProcessorArchitecture != PROCESSOR_ARCHITECTURE_AMD64 || system.dwPageSize != 4096 ||
        !InitOnceExecuteOnce(&load_once, load_api, NULL, NULL))
        return UNSUPPORTED;
    return api.acquire(&profile_single_process, 1, 1, privilege);
}

static ULONG query(ULONG operation, BYTE *data, ULONG size, ULONG *returned)
{
    QueryEnvelope envelope = {45, 0x6b756843u, operation, data, size};
    *returned = 0;
    return api.query(79, &envelope, sizeof(envelope), returned);
}

static void destroy_buffer(Buffer *buffer)
{
    if (buffer->bytes) {
        SecureZeroMemory(buffer->bytes, (size_t)buffer->capacity);
        free(buffer->bytes);
    }
    memset(buffer, 0, sizeof(*buffer));
}

static ULONG query_variable(int operation, int version, Buffer *out)
{
    int i, capacity = operation == SOURCE_OP ? 65536 : 4096;
    const ULONG limit = 16 * 1024 * 1024;
    for (i = 0; i < 5; ++i) {
        ULONG status, returned;
        out->bytes = calloc(1, (size_t)capacity);
        if (!out->bytes)
            return NO_MEMORY_STATUS;
        out->capacity = capacity;
        out->bytes[0] = (BYTE)version;
        status = query((ULONG)operation, out->bytes, (ULONG)capacity, &returned);
        if (!status && returned <= (ULONG)capacity) {
            out->length = returned ? (int)returned : capacity;
            return 0;
        }
        destroy_buffer(out);
        if (!status)
            return BAD_REPLY;
        if ((status != TOO_SMALL && status != LENGTH_MISMATCH) || returned <= (ULONG)capacity)
            return status;
        if (returned > limit)
            return TOO_SMALL;
        capacity = max((int)returned, min(capacity * 2, (int)limit));
    }
    return TOO_SMALL;
}

ULONG __cdecl DmRamRanges(RamRangeCallback emit)
{
    void *privilege = NULL;
    Buffer buffer = {0};
    int version = 2;
    ULONG status;
    if (!emit)
        return BAD_REQUEST;
    status = begin_query(&privilege);
    if (status)
        return status;
    status = query_variable(RANGE_OP, version, &buffer);
    if (status == 0xc000000du || status == 0xc0000059u || status == UNSUPPORTED) {
        version = 1;
        status = query_variable(RANGE_OP, version, &buffer);
    }
    if (!status)
        status = DmRamDecodeRanges(buffer.bytes, buffer.length, version, emit);
    destroy_buffer(&buffer);
    api.release(privilege);
    return status;
}

static RamSources *read_sources(void)
{
    Buffer buffer = {0};
    RamSources *sources = NULL;
    if (!query_variable(SOURCE_OP, 8, &buffer))
        sources = DmRamDecodeSources(buffer.bytes, buffer.length);
    destroy_buffer(&buffer);
    return sources;
}

ULONG __cdecl DmRamPages(RamRange range, int64_t first, int count, RamPageInfo *pages, int *kinds)
{
    void *privilege = NULL;
    RamSources *before = NULL, *after = NULL;
    int i, size;
    int64_t wire_count = count;
    BYTE *data;
    ULONG status, returned;
    if (range.first < 0 || range.count < 1 || range.first > INT64_MAX - range.count || first < range.first ||
        count < 1 || count > RAM_BATCH || first > range.first + range.count - count || (!pages && !kinds))
        return BAD_REQUEST;
    status = begin_query(&privilege);
    if (status)
        return status;
    size = HEADER + count * STRIDE;
    data = calloc(1, (size_t)size);
    if (!data) {
        api.release(privilege);
        return NO_MEMORY_STATUS;
    }
    data[0] = 1;
    memcpy(data + 8, &wire_count, sizeof(wire_count));
    for (i = 0; i < count; ++i) {
        int64_t pfn = first + i;
        memcpy(data + HEADER + STRIDE * i + 8, &pfn, sizeof(pfn));
    }
    /* The whole-RAM scan only needs categories. Query owners around a detail read so
       a process which exits during the page query cannot donate its PID to a new owner. */
    if (pages)
        before = read_sources();
    status = query(PAGE_OP, data, (ULONG)size, &returned);
    if (!status && returned && returned != (ULONG)size)
        status = BAD_REPLY;
    if (!status) {
        if (before)
            after = read_sources();
        status = DmRamDecodePages(data, size, first, count, before, after, pages, kinds);
    }
    DmRamFreeSources(after);
    DmRamFreeSources(before);
    SecureZeroMemory(data, (size_t)size);
    free(data);
    api.release(privilege);
    return status;
}
