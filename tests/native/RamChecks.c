#include "../../src/native/memory/page_decode.h"
#include "../../src/native/memory/scan_internal.h"
#ifdef NDEBUG
#undef NDEBUG
#endif
#include <assert.h>
#include <stdio.h>
#include <string.h>
#include <wchar.h>

static void put32(BYTE *p, int32_t value)
{
    memcpy(p, &value, sizeof(value));
}
static void put64(BYTE *p, int64_t value)
{
    memcpy(p, &value, sizeof(value));
}

static int saw_self, last_pid;
static int64_t last_working_set = INT64_MAX;

static void __cdecl check_process(int pid, const wchar_t *name, int64_t bytes)
{
    assert(name && name[0] && bytes >= 0);
    assert(bytes < last_working_set || (bytes == last_working_set && pid >= last_pid));
    last_pid = pid;
    last_working_set = bytes;
    if ((DWORD)pid == GetCurrentProcessId()) {
        assert(bytes > 0);
        saw_self = 1;
    }
}

static void test_statistics(void)
{
    RamStats stats;
    SYSTEM_INFO system;
    GetSystemInfo(&system);
    assert(DmRamStats(&stats, NULL) == 0 && stats.process_error == 0);
    assert(stats.total_bytes > 0 && stats.available_bytes >= 0 && stats.available_bytes <= stats.total_bytes);
    assert(DmRamStats(&stats, check_process) == 0);
    assert(!stats.process_error && saw_self && stats.captured_filetime > 0);
    assert(stats.page_bytes == system.dwPageSize && stats.total_bytes > 0 && stats.available_bytes >= 0);
    assert(stats.available_bytes <= stats.total_bytes && stats.paged_pool >= 0 && stats.nonpaged_pool >= 0);
    puts("PASS  Standard-user RAM statistics, process working sets, ordering and current-process "
         "attribution.");
}

static RamRange emitted[8];
static int emitted_count;
static void __cdecl collect_range(int64_t first, int64_t count)
{
    assert(emitted_count < (int)ARRAYSIZE(emitted));
    emitted[emitted_count].first = first;
    emitted[emitted_count++].count = count;
}

static void test_range_wire(void)
{
    const int64_t high = INT64_C(1) << 33;
    const RamRange span = {10, 8192};
    int kinds[2], version;
    for (version = 1; version <= 2; ++version) {
        BYTE bytes[48] = {0};
        int head = version == 1 ? 8 : 16;
        put32(bytes, version);
        put32(bytes + (version == 1 ? 4 : 8), 2);
        put64(bytes + head, high);
        put64(bytes + head + 8, 2);
        put64(bytes + head + 16, 3);
        put64(bytes + head + 24, 17);
        emitted_count = 0;
        assert(!DmRamDecodeRanges(bytes, head + 32, version, collect_range));
        assert(emitted_count == 2 && emitted[0].first == 3 && emitted[0].count == 17 &&
               emitted[1].first == high && emitted[1].count == 2);
        emitted_count = 0;
        put64(bytes + head, 19);
        assert(DmRamDecodeRanges(bytes, head + 32, version, collect_range));
        put64(bytes + head, INT64_MAX);
        assert(DmRamDecodeRanges(bytes, head + 32, version, collect_range));
        assert(DmRamDecodeRanges(bytes, head, version, collect_range) && emitted_count == 0);
    }
    /* Bounds fail before privilege acquisition and before any output is touched. */
    assert(DmRamPages(span, 9, 1, NULL, kinds) == 0xc00000efu);
    assert(DmRamPages(span, 8201, 2, NULL, kinds) == 0xc00000efu);
    assert(DmRamPages(span, 10, RAM_BATCH + 1, NULL, kinds) == 0xc00000efu);
}

static RamSources *process_sources(int count, int instance)
{
    BYTE data[16 + 96 * 2] = {0};
    int i;
    put32(data, 8);
    put32(data + 8, count);
    for (i = 0; i < count; ++i) {
        BYTE *p = data + 16 + 96 * i;
        put32(p, 2);
        put32(p + 4, 4321 + i);
        put64(p + 16, instance + i);
        put64(p + 24, 53);
        memcpy(p + 52, "fixture.exe", 11);
    }
    return DmRamDecodeSources(data, 16 + 96 * count);
}

static void test_page_wire(void)
{
    enum {
        N = 7,
        HEAD = 192,
        STRIDE = 24
    };
    const int64_t first = (INT64_C(1) << 32) + 31;
    BYTE data[HEAD + STRIDE * N] = {0};
    const int uses[N] = {0, 5, 1, 0, 12, 2, 0}, lists[N] = {6, 6, 2, 1, 6, 3, 5};
    RamSources *before = process_sources(1, 17), *matching = process_sources(1, 17);
    RamSources *changed[] = {process_sources(1, 18), process_sources(2, 17), NULL};
    RamPageInfo pages[N];
    int kinds[N], i;
    assert(before && matching && changed[0] && changed[1]);
    put32(data, 1);
    put64(data + 8, N);
    for (i = 0; i < N; ++i) {
        BYTE *p = data + HEAD + STRIDE * i;
        put64(p, uses[i] | (lists[i] << 4) | (INT64_C(53) << 9));
        put64(p + 8, first + i);
    }
    assert(!DmRamDecodePages(data, sizeof(data), first, N, before, matching, pages, NULL));
    assert(!DmRamDecodePages(data, sizeof(data), first, N, NULL, NULL, NULL, kinds));
    for (i = 0; i < N; ++i)
        assert(pages[i].kind == kinds[i] && (i == 0 || pages[i].pid == 0));
    assert(pages[0].kind == RAM_PROCESS && pages[0].pid == 4321 && !wcscmp(pages[0].name, L"fixture.exe"));
    assert(pages[1].kind == RAM_KERNEL && pages[2].kind == RAM_FILE && pages[2].state == 2 &&
           pages[3].kind == RAM_AVAILABLE && pages[4].kind == RAM_UNKNOWN && pages[5].kind == RAM_OTHER &&
           pages[6].state == 5);
    for (i = 0; i < (int)ARRAYSIZE(changed); ++i) {
        assert(!DmRamDecodePages(data, sizeof(data), first, N, before, changed[i], pages, NULL));
        assert(pages[0].pid == 0 && pages[0].kind == RAM_PROCESS);
        DmRamFreeSources(changed[i]);
    }
    assert(DmRamDecodePages(data, HEAD, first, N, NULL, NULL, NULL, kinds));
    put64(data + 8, N + 1);
    assert(DmRamDecodePages(data, sizeof(data), first, N, NULL, NULL, NULL, kinds));
    put64(data + 8, N);
    put64(data + HEAD + 8, first + 2);
    assert(DmRamDecodePages(data, sizeof(data), first, N, NULL, NULL, NULL, kinds));
    DmRamFreeSources(before);
    DmRamFreeSources(matching);
    puts("PASS  Versioned range and page decoding, malformed responses, same-PID reuse and ambiguous process "
         "keys.");
}

static int slices;
static const int64_t high_pfn = (INT64_C(1) << 33) + 250;
static void __cdecl check_slice(int id, int64_t first, int64_t count)
{
    const int64_t starts[] = {9, 22, high_pfn};
    const int64_t counts[] = {7, 4, 7};
    assert(slices < 3 && id == slices && first == starts[slices] && count == counts[slices]);
    ++slices;
}

static RamAtlas *new_atlas(const RamRange *ranges, int n, int64_t *installed, int64_t *end, int64_t *width)
{
    RamAtlas *atlas = NULL;
    assert(!DmRamAtlasCreate(ranges, n, &atlas, installed, end, width) && atlas);
    return atlas;
}

static void test_geometry(void)
{
    const RamRange sparse[] = {{5, 11}, {22, 4}, {(INT64_C(1) << 33) + 250, 9}};
    const int64_t pfns[] = {5, 22, high_pfn, high_pfn + 8};
    const RamRange ceiling = {INT64_MAX - 2, 2}, realistic[] = {{10, 319}, {INT64_C(1) << 24, 1}};
    RamTile tiles[RAM_TILES];
    RamAtlas *atlas;
    int64_t installed, end, root, child;
    int i, j, k, n;
    atlas = new_atlas(NULL, 0, &installed, &end, &root);
    assert(!end && !installed);
    DmRamAtlasFree(atlas);
    atlas = new_atlas(sparse, 3, &installed, &end, &root);
    assert(installed == 24 && end == high_pfn + 9);
    assert(!DmRamAtlasSlices(atlas, 9, high_pfn - 2, check_slice) && slices == 3);
    assert(!DmRamAtlasSlices(atlas, 30, 400, check_slice));
    for (i = 0; i < (int)ARRAYSIZE(pfns); ++i) {
        int64_t width = root, wanted_first = 0, wanted_end = end;
        for (;;) {
            int index;
            int64_t next = wanted_first;
            assert(!DmRamAtlasView(atlas, pfns[i], width, tiles, &n, &child));
            assert(n >= 1 && n <= RAM_TILES);
            for (j = 0; j < n; ++j) {
                int64_t expected = 0;
                assert(tiles[j].first == next && tiles[j].span > 0);
                next += tiles[j].span;
                for (k = 0; k < 3; ++k)
                    expected += max(INT64_C(0), min(next, sparse[k].first + sparse[k].count) -
                                                    max(tiles[j].first, sparse[k].first));
                assert(tiles[j].installed == expected);
            }
            assert(next == wanted_end && DmRamTileIndex(wanted_first, wanted_end, width, next) == -1);
            index = DmRamTileIndex(wanted_first, wanted_end, width, pfns[i]);
            assert(index >= 0 && index < n);
            if (width == 1) {
                assert(tiles[index].first == pfns[i] && tiles[index].installed == 1);
                break;
            }
            wanted_first = tiles[index].first;
            wanted_end = wanted_first + tiles[index].span;
            assert(child > 0 && child < width);
            width = child;
        }
    }
    DmRamAtlasFree(atlas);
    atlas = new_atlas(&ceiling, 1, &installed, &end, &root);
    assert(end == INT64_MAX && installed == 2 && !DmRamAtlasView(atlas, end - 1, 1, tiles, &n, &child));
    assert(tiles[n - 1].first == end - 1 && tiles[n - 1].installed == 1);
    DmRamAtlasFree(atlas);
    atlas = new_atlas(realistic, 2, &installed, &end, &root);
    assert(!DmRamAtlasView(atlas, 0, root, tiles, &n, &child) && n > 128 && n <= RAM_TILES);
    DmRamAtlasFree(atlas);
    puts("PASS  Whole-RAM hierarchy preserves gaps, balances zoom levels and clips the highest representable "
         "PFN.");
}

static const RamRange scan_ranges[] = {{7, 4107}, {(INT64_C(1) << 34) + 3, 4}};

static void test_configurable_grid(void)
{
    const RamRange ranges[] = {{4, 7}, {47, 113}, {5749, 400}, {11994, 7}};
    const int64_t anchors[] = {4, 90, 5700, 5749, 6148, 11994, 12000};
    /* Inner 3 x 5 with three pages per tile, middle 2 x 7, outer 3 x 3. */
    const int cells[] = {9, 14, 15};
    const int64_t widths[] = {630, 45, 3};
    RamTile grid[15];
    int count;
    int64_t installed, end, unused;
    RamAtlas *atlas = new_atlas(ranges, ARRAYSIZE(ranges), &installed, &end, &unused);
    assert(installed == 527 && end == 12001);
    for (int a = 0; a < (int)ARRAYSIZE(anchors); ++a) {
        int64_t anchor = anchors[a];
        int64_t start = anchor - anchor % (widths[0] * cells[0]);
        int64_t stop = min(end, start + widths[0] * cells[0]);
        for (int layer = 0; layer < 3; ++layer) {
            assert(!DmRamAtlasGrid(atlas, anchor, widths[layer], cells[layer], grid, &count));
            assert(count >= 1 && count <= cells[layer] && grid[0].first == start);
            int64_t next = start;
            for (int j = 0; j < count; ++j) {
                int64_t expected = 0;
                assert(grid[j].first == next && grid[j].span == min(widths[layer], stop - next));
                next += grid[j].span;
                for (int r = 0; r < (int)ARRAYSIZE(ranges); ++r)
                    expected += max(INT64_C(0), min(next, ranges[r].first + ranges[r].count) -
                                                   max(grid[j].first, ranges[r].first));
                assert(grid[j].installed == expected);
            }
            assert(next == stop);
            int index = DmRamTileIndex(start, stop, widths[layer], anchor);
            assert(index >= 0 && index < count);
            start = grid[index].first;
            stop = start + grid[index].span;
        }
    }
    assert(!DmRamAtlasGrid(atlas, end - 1, 1, 1, grid, &count));
    assert(count == 1 && grid[0].first == end - 1 && grid[0].installed == 1);
    assert(DmRamAtlasGrid(atlas, end, 1, 1, grid, &count) == ERROR_INVALID_PARAMETER);
    assert(DmRamAtlasGrid(atlas, 0, INT64_MAX, 2, grid, &count) == ERROR_INVALID_PARAMETER);
    assert(DmRamAtlasGrid(atlas, 0, 0, 10, grid, &count) == ERROR_INVALID_PARAMETER);
    assert(DmRamAtlasGrid(atlas, 0, 1, 0, grid, &count) == ERROR_INVALID_PARAMETER);
    DmRamAtlasFree(atlas);
    const RamRange ceiling = {INT64_MAX - 2, 2};
    atlas = new_atlas(&ceiling, 1, &installed, &end, &unused);
    assert(!DmRamAtlasGrid(atlas, end - 1, 3, 15, grid, &count));
    assert(grid[count - 1].first + grid[count - 1].span == end);
    DmRamAtlasFree(atlas);
    puts("PASS  Three non-square RAM layers align across multiple outer windows, gaps, and clipped final tiles.");
}
static int64_t observed, reported;
static int stop_requested, cancel_first, fail_second, reads;

static int __cdecl scan_fixture(int index, int64_t first, int n, int *kinds)
{
    RamRange r;
    int i;
    assert(index == 0 || index == 1);
    ++reads;
    if (fail_second && reads == 2)
        return 0;
    r = scan_ranges[index];
    assert(n > 0 && n <= RAM_BATCH && first >= r.first && first + n <= r.first + r.count);
    assert(first == r.first + observed - (index ? scan_ranges[0].count : 0));
    for (i = 0; i < n; ++i)
        kinds[i] = (first + i) % 2 ? RAM_PROCESS : RAM_KERNEL;
    observed += n;
    return 1;
}
static void __cdecl report(int64_t value)
{
    assert(value > reported && value == observed);
    reported = value;
    if (cancel_first)
        stop_requested = 1;
}
static int __cdecl cancelled(void)
{
    return stop_requested;
}

static void test_scan(void)
{
    int64_t all[RAM_KIND_COUNT], expected[RAM_KIND_COUNT], installed, width, first, pfn;
    int64_t starts[] = {0, 76, 3980, 4096, (INT64_C(1) << 34) + 6};
    int64_t widths[] = {1, 2, 3, 15, 32, 45, 128, 253, 256, 512, 630, 2048, 131071, 131072, INT64_C(1) << 40};
    int i, j, k, scenario, new_kind = RAM_FILE;
    ULONG ntstatus;
    DWORD result;
    RamCache *cache = DmRamCacheCreate();
    assert(cache &&
           !ram_scan_with_reader(cache, scan_ranges, 2, scan_fixture, cancelled, report, &ntstatus) &&
           !ntstatus);
    assert(reported == 4111);
    for (i = 0; i < (int)ARRAYSIZE(starts); ++i)
        for (j = 0; j < (int)ARRAYSIZE(widths); ++j) {
            width = widths[j];
            first = starts[i];
            ZeroMemory(expected, sizeof(expected));
            for (k = 0; k < 2; ++k)
                for (pfn = max(first, scan_ranges[k].first);
                     pfn < min(first + width, scan_ranges[k].first + scan_ranges[k].count); ++pfn)
                    ++expected[pfn % 2 ? RAM_PROCESS : RAM_KERNEL];
            assert(!DmRamSummary(cache, first, width, all) && !memcmp(expected, all, sizeof(all)));
        }
    assert(!DmRamRecord(cache, scan_ranges[1].first, 1, &new_kind));
    assert(!DmRamSummary(cache, scan_ranges[1].first, 1, all) && all[RAM_FILE] == 1 && all[RAM_PROCESS] == 0);
    assert(!DmRamSummary(cache, 0, INT64_C(1) << 40, all));
    installed = 0;
    for (i = 0; i < RAM_KIND_COUNT; ++i)
        installed += all[i];
    assert(installed == 4111);
    /* The last valid frame can be included without wrapping a tile's exclusive end. */
    assert(!DmRamRecord(cache, INT64_MAX - 1, 1, &new_kind));
    assert(!DmRamSummary(cache, INT64_MAX - 487, 487, all) && all[RAM_FILE] == 1);
    assert(!DmRamSummary(cache, 0, INT64_MAX, all) && all[RAM_FILE] == 2);
    assert(DmRamSummary(cache, INT64_MAX - 4, 5, all) == ERROR_INVALID_PARAMETER);
    DmRamCacheFree(cache);
    for (scenario = 0; scenario < 2; ++scenario) {
        cache = DmRamCacheCreate();
        assert(cache);
        cancel_first = scenario == 0;
        fail_second = scenario == 1;
        reads = 0;
        reported = observed = 0;
        stop_requested = 0;
        result = ram_scan_with_reader(cache, scan_ranges, 2, scan_fixture, cancelled, report, &ntstatus);
        assert(result == (DWORD)(cancel_first ? ERROR_CANCELLED : ERROR_OPERATION_ABORTED) && ntstatus == 0);
        assert(reported == RAM_BATCH && observed == RAM_BATCH && reads == (cancel_first ? 1 : 2));
        assert(!DmRamSummary(cache, 0, INT64_C(1) << 40, all) &&
               all[RAM_PROCESS] + all[RAM_KERNEL] == RAM_BATCH);
        DmRamCacheFree(cache);
    }
    puts("PASS  Sparse RAM scans batch installed pages, replace old categories, preserve committed results "
         "and honor cancellation.");
}

int main(void)
{
    test_statistics();
    test_range_wire();
    test_page_wire();
    test_geometry();
    test_configurable_grid();
    test_scan();
    return 0;
}
