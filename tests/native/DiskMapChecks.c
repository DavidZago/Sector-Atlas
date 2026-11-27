#include <assert.h>
#include <stdio.h>
#include <string.h>
#include "../../src/native/disk/disk_map.h"

static void check_geometry(void)
{
    const int64_t large = (INT64_C(1) << 42) + 19;
    const int64_t origin = 91, sectors = 8192, count = 8;
    int64_t first, length, levels[20];
    DmPage page, next;
    int n;
    assert(DmDiskSectorCount(8192, 4096) == 2);
    assert(!DmDiskSectorCount(8193, 4096) && !DmDiskSectorCount(1, 0));
    assert(DmFixedPage(large, large - 1, 512, DM_WHOLE_DRIVE, &page));
    assert(page.first == 0 && page.count == large && page.cells <= 32 * 64);
    assert(page.stride % (512 * 1024 * 1024 / 512) == 0);
    assert(DmPageCell(&page, page.cells - 1, &first, &length) && first + length == large);
    assert(DmPageIndex(&page, large - 1) == page.cells - 1 && DmPageIndex(&page, large) == -1);
    assert(!DmPageCell(&page, page.cells, &first, &length));

    assert(DmFixedPage(large, 2048, 512, DM_ONE_MIB, &page));
    assert(page.first == 2048 && page.count == 2048 && page.stride == 1 && page.rows == 32 && page.columns == 64);
    assert(DmFixedPage(large, 131082, 4096, DM_HALF_GIB, &page));
    assert(page.first == 131072 && page.count == 131072 && page.stride == 256 && page.rows == 16 && page.columns == 32);
    assert(DmNeighborPage(large, &page, -1, &next) && next.first == 0);
    assert(DmNeighborPage(large, &next, 1, &page) && page.first == 131072);
    assert(DmClusterPage(large, origin, count, sectors, origin + sectors - 1, DM_CLUSTER_SECTORS, &page));
    assert(page.first == origin + 6144 && page.count == 2048 && page.stride == 1);
    assert(DmClusterPage(large, origin, count, sectors, origin + sectors, DM_ONE_MIB, &page));
    assert(page.first == origin && page.cells == count && page.stride == sectors);
    assert(!DmClusterPage(large, origin, count, sectors, origin - 1, DM_ONE_MIB, &page));
    assert(!DmClusterPage(large, origin, INT64_MAX, sectors, origin, DM_ONE_MIB, &page));

    assert(DmScaledPage(INT64_MAX, INT64_MAX - 1, INT64_MAX, 0, &page));
    assert(page.first == 0 && page.cells == 1 && page.count == INT64_MAX);
    assert(DmPageCell(&page, 0, &first, &length) && length == INT64_MAX);
    assert(DmParseLba(L"0x40000000012", large, &first) && first == large - 1);
    assert(!DmParseLba(L"-1", large, &first) && first == -1);
    assert(!DmParseLba(L"0xFFFFFFFFFFFFFFFF", INT64_MAX, &first));
    n = DmZoomLevels(INT64_MAX, 4096, levels, _countof(levels));
    assert(n > 2 && levels[0] == 0 && levels[n - 1] == 1);
    for (int i = 1; i + 1 < n; ++i) assert(levels[i] > levels[i + 1]);
    puts("PASS  Native disk geometry clips fixed and cluster-relative windows, covers 4Kn and 64-bit LBAs, and preserves aligned navigation.");
}

static uint32_t seed = 0xb16b00b5;
static unsigned bounded(unsigned limit)
{
    seed = 1664525U * seed + 1013904223U;
    return (seed >> 8) % limit;
}

static unsigned char display_state(int status)
{
    if (status == DM_UNKNOWN) return DM_CELL_UNKNOWN;
    if (status == DM_READABLE) return DM_CELL_READABLE;
    if (status == DM_READ_ERROR) return DM_CELL_UNREADABLE;
    if (status == DM_DENIED) return DM_CELL_RESTRICTED;
    if (status == DM_VERIFIED) return DM_CELL_VERIFIED;
    if (status == DM_VERIFY_ERROR) return DM_CELL_VERIFY_ERROR;
    if (status == DM_VERIFY_UNSUPPORTED) return DM_CELL_VERIFY_UNSUPPORTED;
    return DM_CELL_ERROR;
}

static void check_results(void)
{
    enum { sectors = 137 };
    const int codes[] = { 0, 23, 87, 5, 1110, 995, 1117, 1314, 21, ERROR_NOT_SUPPORTED };
    DmProbeValue expected[sectors] = {0};
    DmResultMap *map = DmCreateResultMap(sectors);
    assert(map && DmCachedCount(map) == 0);
    assert(DmClassifyProbe(ERROR_CRC, FALSE) == DM_FAILED);
    assert(DmClassifyProbe(ERROR_CRC, TRUE) == DM_READ_ERROR);
    assert(DmClassifyProbe(ERROR_ACCESS_DENIED, FALSE) == DM_DENIED);
    assert(DmClassifyProbe(ERROR_SUCCESS, 2) == DM_CHANGED);
    DmProbeValue verified;
    DmDescribeCheck(ERROR_SUCCESS, 1, DM_CHECK_VERIFY, &verified);
    assert(verified.status == DM_VERIFIED && verified.flags == (DM_OPERATION_ATTEMPTED | DM_OPERATION_VERIFY));
    DmDescribeCheck(ERROR_CRC, 1, DM_CHECK_VERIFY, &verified);
    assert(verified.status == DM_VERIFY_ERROR);
    DmDescribeCheck(ERROR_ACCESS_DENIED, 0, DM_CHECK_VERIFY, &verified);
    assert(verified.status == DM_DENIED && verified.flags == DM_OPERATION_VERIFY);
    DmDescribeCheck(ERROR_NOT_SUPPORTED, 1, DM_CHECK_VERIFY, &verified);
    assert(verified.status == DM_VERIFY_UNSUPPORTED);
    DmDescribeCheck(ERROR_NOT_SUPPORTED, 2, DM_CHECK_VERIFY, &verified);
    assert(verified.status == DM_CHANGED);
    for (int iteration = 0; iteration < 3000; ++iteration) {
        int first = (int)bounded(sectors);
        int count = 1 + (int)bounded(sectors - first);
        int tracked = 0;
        DmProbeValue value;
        DmPage page;
        unsigned char states[sectors];
        DmCellCheckCounts breakdown[sectors];
        int error = codes[bounded(_countof(codes))], attempted = (int)bounded(2);
        DmDescribeCheck(error, attempted, iteration % 2 ? DM_CHECK_VERIFY : DM_CHECK_READ, &value);
        assert(DmRecordResult(map, first, count, value) == ERROR_SUCCESS);
        if (value.status != DM_CANCELLED && value.status != DM_CHANGED) {
            for (int i = first; i < first + count; ++i) expected[i] = value;
        }
        for (int i = 0; i < sectors; ++i) {
            DmProbeValue actual;
            assert(DmGetResult(map, i, &actual) == ERROR_SUCCESS);
            assert(actual.status == expected[i].status && actual.error == expected[i].error &&
                   actual.flags == expected[i].flags);
            if (actual.status != DM_UNKNOWN) ++tracked;
        }
        assert(DmCachedCount(map) == tracked);
        int origin = (int)bounded(sectors);
        assert(DmPageMake(origin, sectors - origin, sectors, 1 + bounded(32), 0, 0, &page));
        assert(DmCellStates(map, &page, states, _countof(states)) == ERROR_SUCCESS);
        unsigned char snapshot[sectors];
        assert(DmSummarizeCells(map, &page, snapshot, breakdown, _countof(snapshot)) == ERROR_SUCCESS);
        assert(!memcmp(states, snapshot, (size_t)page.cells));
        for (int i = 0; i < page.cells; ++i) {
            int64_t start, length;
            unsigned char summary;
            assert(DmPageCell(&page, i, &start, &length));
            DmCellCheckCounts reference = {0};
            for (int64_t lba = start; lba < start + length; ++lba)
                ++reference.sectors[display_state(expected[lba].status)];
            assert(!memcmp(&reference, &breakdown[i], sizeof reference));
            summary = display_state(expected[start].status);
            for (int64_t lba = start + 1; lba < start + length; ++lba) {
                if (display_state(expected[lba].status) != summary) {
                    summary = DM_CELL_PARTIAL;
                    break;
                }
            }
            assert(states[i] == summary);
        }
    }
    DmFreeResultMap(map);
    /* A tile on a large disk can contain more than 2^32 verified sectors. */
    int64_t width = INT64_C(1) << 35;
    map = DmCreateResultMap(width + 3);
    DmDescribeCheck(ERROR_SUCCESS, 1, DM_CHECK_VERIFY, &verified);
    assert(DmRecordResult(map, 1, width + 1, verified) == ERROR_SUCCESS);
    DmPage clipped;
    unsigned char states[2];
    DmCellCheckCounts breakdown[2];
    assert(DmPageMake(1, width + 2, width + 2, width, 0, 0, &clipped));
    assert(DmSummarizeCells(map, &clipped, states, breakdown, 2) == ERROR_SUCCESS);
    assert(states[0] == DM_CELL_VERIFIED && breakdown[0].sectors[DM_CELL_VERIFIED] == width);
    assert(states[1] == DM_CELL_PARTIAL && breakdown[1].sectors[DM_CELL_VERIFIED] == 1 &&
        breakdown[1].sectors[DM_CELL_UNKNOWN] == 1);
    DmFreeResultMap(map);
    puts("PASS  Native sparse result runs match a dense reference after 3,000 overlapping reads, retries, cancellations and grouped summaries.");
}

int main(void)
{
    check_geometry();
    check_results();
    return 0;
}
