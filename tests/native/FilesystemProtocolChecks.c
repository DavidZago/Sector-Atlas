/* Exercise the same filesystem record parsers that handle real DeviceIoControl replies. */
#include "../../src/native/filesystem/filesystem.h"
#include <assert.h>
#include <stdio.h>

static void put32(BYTE *p, DWORD offset, DWORD value) { memcpy(p + offset, &value, sizeof value); }
static void put64(BYTE *p, DWORD offset, LONGLONG value) { memcpy(p + offset, &value, sizeof value); }

typedef struct { const WCHAR *path; DWORD slot; } STREAM_ENTRY;

static DWORD stream_reply(BYTE *data, DWORD capacity, LONGLONG first, const STREAM_ENTRY *entries, DWORD count)
{
    DWORD pos = 16;
    memset(data, 0, capacity);
    put32(data, 0, count ? pos : 0);
    put32(data, 4, count);
    for (DWORD i = 0; i < count; ++i) {
        DWORD bytes = (DWORD)((wcslen(entries[i].path) + 1) * sizeof(WCHAR));
        DWORD size = (24u + bytes + 7u) & ~7u;
        assert(size <= capacity - pos);
        put32(data, pos, i == count - 1 ? 0 : size);
        put32(data, pos + 4, 0x01000000);
        put64(data, pos + 16, first + entries[i].slot);
        memcpy(data + pos + 24, entries[i].path, bytes);
        pos += size;
    }
    put32(data, 8, pos);
    return pos;
}

static void check_owner_protocol(void)
{
    const LONGLONG first = (1LL << 33) + 1;
    const STREAM_ENTRY entries[] = {
        {L"\\$Mft::$DATA", 0}, {L"\\$MFTMirr::$DATA", 1}, {L"\\dir\\a.txt::$DATA", 2},
        {L"\\dir\\a.txt:ads:$DATA", 2}, {L"\\dir\\a.txt::$DATA", 2}, {L"\\other\\$MFT::$DATA", 3}
    };
    BYTE data[1024];
    FS_OWNERS *owners;
    DWORD used = stream_reply(data, sizeof data, first, entries, ARRAYSIZE(entries));
    assert(FsParseOwners(L"C:", first, 4, data, used, &owners) == 0);
    assert(FsOwnerAt(owners, 0)->is_mft && !wcscmp(FsOwnerAt(owners, 0)->names[0], L"C:\\$Mft"));
    for (int i = 1; i < 4; ++i) assert(!FsOwnerAt(owners, i)->is_mft);
    assert(FsOwnerAt(owners, 2)->name_count == 2 &&
        !wcscmp(FsOwnerAt(owners, 2)->names[0], L"C:\\dir\\a.txt") &&
        !wcscmp(FsOwnerAt(owners, 2)->names[1], L"C:\\dir\\a.txt:ads"));
    FsFreeOwners(owners);
    BYTE odd_address[1025];
    memcpy(odd_address + 1, data, used);
    assert(FsParseOwners(L"C:", first, 4, odd_address + 1, used, &owners) == 0 &&
        FsOwnerAt(owners, 0)->is_mft && FsOwnerAt(owners, 2)->name_count == 2);
    FsFreeOwners(owners);
    assert(FsParseOwners(L"C:", first, 0, data, used, &owners) == ERROR_INVALID_PARAMETER && !owners);
    assert(FsParseOwners(L"C:", first, 4, data, 20, &owners) == ERROR_INVALID_DATA && !owners);
    put32(data, 16, INT_MAX);
    assert(FsParseOwners(L"C:", first, 4, data, used, &owners) == ERROR_INVALID_DATA);
    used = stream_reply(data, sizeof data, first, entries, ARRAYSIZE(entries));
    put64(data, 32, first - 1);
    assert(FsParseOwners(L"C:", first, 4, data, used, &owners) == ERROR_INVALID_DATA);
    const STREAM_ENTRY single = {L"abc", 0};
    used = stream_reply(data, sizeof data, first, &single, 1);
    data[used - 2] = 1;
    assert(FsParseOwners(L"C:", first, 4, data, used, &owners) == ERROR_INVALID_DATA);

    BYTE bitmap[18] = {0}, allocation[12];
    memset(allocation, 0xff, sizeof allocation);
    put64(bitmap, 0, first - 1);
    put64(bitmap, 8, 20);
    bitmap[16] = 0x80; bitmap[17] = 1;
    FsParseBitmap(bitmap, sizeof bitmap, first + 5, allocation, ARRAYSIZE(allocation));
    assert(allocation[0] == 0 && allocation[1] == 1 && allocation[2] == 1 &&
        allocation[3] == 0 && allocation[10] == 255);
    assert(FsClassifyOwner(0, ERROR_ACCESS_DENIED, FALSE) == FS_FREE &&
        FsClassifyOwner(1, ERROR_ACCESS_DENIED, FALSE) == FS_RESTRICTED &&
        FsClassifyOwner(1, 0, FALSE) == FS_ALLOCATED && FsClassifyOwner(-1, 0, FALSE) == FS_UNKNOWN);
    puts("PASS  Native cluster lookup preserves streams and root MFT identity, rejects malformed replies, and distinguishes free, allocated and restricted owners.");
}

static void check_mft_protocol(void)
{
    enum { file = 16, stream = 56, extent = 128, pointers = 136 };
    BYTE data[256] = {0};
    FS_VOLUME volume = {0};
    volume.clusters = 500;
    volume.mft_start = 55;
    FS_RUN_LIST runs;
    LONGLONG id;
    put32(data, 0, 1);
    put32(data, 4, file);
    put32(data, file, 1);
    put64(data, file + 16, 1LL << 48);
    put32(data, file + 28, stream - file);
    put32(data, stream, 2);
    put32(data, stream + 12, extent - stream);
    put64(data, stream + 16, 10 * 4096);
    put32(data, stream + 36, 0x80);
    put32(data, stream + 44, 14);
    memcpy(data + stream + 48, L"::$DATA", 14);
    put32(data, extent, 3);
    put32(data, pointers, 2);
    put64(data, pointers + 16, 6); put64(data, pointers + 24, 55);
    put64(data, pointers + 32, 10); put64(data, pointers + 40, 14);
    assert(FsParseMft(&volume, data, sizeof data, 4096, TRUE, &id, &runs) == 0);
    assert(runs.count == 2 && id == (1LL << 48) && FsMftIntersects(runs.runs, 2, 13, 14) &&
        FsMftIntersects(runs.runs, 2, 55, 60) && !FsMftIntersects(runs.runs, 2, 18, 54) &&
        !FsMftIntersects(runs.runs, 2, 61, 61));
    FsFreeRuns(&runs);
    put32(data, extent, 1);
    put32(data, pointers, 1);
    assert(FsParseMft(&volume, data, sizeof data, 4096, TRUE, &id, &runs) == ERROR_MORE_DATA);
    assert(FsParseMft(&volume, data, sizeof data, 4096, FALSE, &id, &runs) == ERROR_MORE_DATA);
    put32(data, pointers, 2);
    assert(FsParseMft(&volume, data, sizeof data, 4096, FALSE, &id, &runs) == 0);
    FsFreeRuns(&runs);
    put64(data, pointers + 40, -1);
    put64(data, stream + 16, 6 * 4096);
    assert(FsParseMft(&volume, data, sizeof data, 4096, FALSE, &id, &runs) == 0 && runs.count == 1);
    FsFreeRuns(&runs);
    put64(data, stream + 16, 10 * 4096);
    put64(data, pointers + 40, 497);
    assert(FsParseMft(&volume, data, sizeof data, 4096, FALSE, &id, &runs) == ERROR_INVALID_DATA);
    put64(data, pointers + 40, 14);
    put64(data, file + 16, 1);
    assert(FsParseMft(&volume, data, sizeof data, 4096, FALSE, &id, &runs) == ERROR_INVALID_DATA);
    put64(data, file + 16, 1LL << 48);
    put32(data, stream + 36, 0xb0);
    assert(FsParseMft(&volume, data, sizeof data, 4096, FALSE, &id, &runs) == ERROR_INVALID_DATA);
    puts("PASS  Native MFT layout recognizes fragmented and sparse runs, verifies completeness, and excludes invalid LCNs and other NTFS attributes.");
}

static void check_geometry(void)
{
    const LONGLONG origin = (1LL << 33) + 3;
    assert(FsLastLba(origin, 2077, 8) == origin + 2077 * 8 - 1);
    assert(FsLbaAt(origin, 2077, 8, 2076) == origin + 2076 * 8);
    assert(FsClusterAt(origin, 2077, 8, origin + 2077 * 8 - 1) == 2076);
    assert(FsClusterAt(origin, 2077, 8, origin - 1) == -1 && FsClusterAt(origin, 2077, 8, origin + 2077 * 8) == -1);
    assert(FsLbaAt(origin, 2077, 8, 2077) == -1 && FsLastLba(LLONG_MAX - 10, 2, 8) == -1);
}

int main(void)
{
    check_owner_protocol();
    check_mft_protocol();
    check_geometry();
    return 0;
}
