#include "disk_map.h"
#include <limits.h>

static int64_t ceil_div(int64_t n, int64_t d) { return 1 + (n - 1) / d; }

static int64_t next_power_of_two(int64_t n)
{
    int64_t result = 1;
    while (result < n) result *= 2;
    return result;
}

int64_t __cdecl DmDiskSectorCount(int64_t bytes, unsigned sector_bytes)
{
    if (sector_bytes == 0 || bytes < sector_bytes || bytes % sector_bytes != 0) return 0;
    return bytes / sector_bytes;
}

int __cdecl DmPageMake(int64_t first, int64_t count, int64_t span, int64_t stride,
                       int rows, int columns, DmPage *page)
{
    int64_t cells;
    if (!page || first < 0 || count <= 0 || count > INT64_MAX - first ||
        span < count || stride < 0 || rows < 0 || columns < 0) return 0;
    if (!stride) stride = ceil_div(span, DM_MAX_CELLS);
    cells = ceil_div(count, stride);
    if (cells > INT_MAX) return 0;
    page->first = first;
    page->count = count;
    page->stride = stride;
    page->span = span;
    page->cells = (int)cells;
    page->rows = rows;
    page->columns = columns;
    return 1;
}

int __cdecl DmPageCell(const DmPage *page, int index, int64_t *first, int64_t *count)
{
    int64_t offset;
    if (!page || !first || !count || index < 0 || index >= page->cells) return 0;
    offset = (int64_t)index * page->stride;
    *first = page->first + offset;
    *count = min(page->stride, page->count - offset);
    return 1;
}

int __cdecl DmPageIndex(const DmPage *page, int64_t lba)
{
    if (!page || lba < page->first || lba - page->first >= page->count) return -1;
    return (int)((lba - page->first) / page->stride);
}

int __cdecl DmFixedPage(int64_t total, int64_t lba, unsigned bytes, int view, DmPage *page)
{
    const int64_t mib = 1024 * 1024;
    int rows = 32, columns = 64;
    int64_t fine, middle, stride, span, start;
    if (!bytes || lba < 0 || lba >= total) return 0;
    fine = max(1, mib / bytes);
    middle = bytes <= mib ? fine * 512 : max(1, (512 * mib) / bytes);
    switch (view) {
    case DM_ONE_MIB:
        span = fine;
        stride = ceil_div(span, rows * columns);
        break;
    case DM_HALF_GIB:
        rows = 16;
        columns = 32;
        span = middle;
        stride = fine;
        break;
    case DM_WHOLE_DRIVE:
        /* Align every overview cell to a group of complete 512 MiB windows. */
        span = total;
        stride = ceil_div(ceil_div(total, middle), rows * columns) * middle;
        break;
    default: return 0;
    }
    start = lba - (lba % span);
    return DmPageMake(start, min(span, total - start), span, stride, rows, columns, page);
}

int __cdecl DmClusterPage(int64_t total, int64_t origin, int64_t clusters, int64_t sectors,
                          int64_t lba, int view, DmPage *page)
{
    const int per_page = 32 * 64, per_group = 32 * 64 * 16 * 32;
    int rows = 32, columns = 64;
    int64_t relative, cluster, start, span, stride, count;
    if (sectors <= 0 || origin < 0 || origin >= total || clusters <= 0 || clusters > (total - origin) / sectors ||
        lba < origin || lba - origin >= clusters * sectors) return 0;
    relative = lba - origin;
    cluster = relative / sectors;
    switch (view) {
    case DM_WHOLE_DRIVE:
        span = clusters;
        stride = ceil_div(ceil_div(span, per_group), rows * columns) * per_group;
        stride = min(stride, span);
        break;
    case DM_HALF_GIB:
        rows = 16;
        columns = 32;
        span = per_group;
        stride = min(clusters, per_page);
        break;
    case DM_ONE_MIB:
        span = per_page;
        stride = 1;
        break;
    case DM_CLUSTER_SECTORS: {
        int64_t part = (relative % sectors) / per_page * per_page;
        count = min(per_page, sectors - part);
        columns = 1;
        while (columns * columns < 2 * count) columns *= 2;
        columns = min(columns, (int)count);
        rows = (int)ceil_div(count, columns);
        return DmPageMake(origin + cluster * sectors + part, count, count, 1, rows, columns, page);
    }
    default: return 0;
    }
    start = cluster - (cluster % span);
    count = min(span, clusters - start) * sectors;
    return DmPageMake(origin + start * sectors, count, min(span, clusters) * sectors, stride * sectors,
                      rows, columns, page);
}

int __cdecl DmScaledPage(int64_t total, int64_t lba, int64_t stride, int64_t span, DmPage *page)
{
    int64_t start;
    if (lba < 0 || lba >= total || stride < 0 || span < 0) return 0;
    if (!stride && !span) return DmPageMake(0, total, total, next_power_of_two(ceil_div(total, 32)), 0, 0, page);
    if (!stride) return 0;
    if (!span) span = stride > INT64_MAX / DM_MAX_CELLS ? INT64_MAX : stride * DM_MAX_CELLS;
    if (ceil_div(span, stride) > DM_MAX_CELLS) return 0;
    start = lba - (lba % span);
    return DmPageMake(start, min(span, total - start), span, stride, 0, 0, page);
}

int __cdecl DmNeighborPage(int64_t total, const DmPage *old, int direction, DmPage *page)
{
    int64_t first, count;
    if (!old || !page || old->first < 0 || old->count < 1 || old->first > total - old->count) return 0;
    if (direction < 0) {
        if (!old->first) { *page = *old; return 1; }
        count = min(old->first, old->span);
        first = old->first - count;
    } else {
        first = old->first + old->count;
        if (first == total) { *page = *old; return 1; }
        count = min(total - first, old->span);
    }
    return DmPageMake(first, count, old->span, old->stride, old->rows, old->columns, page);
}

int __cdecl DmZoomLevels(int64_t total, unsigned bytes, int64_t *out, int capacity)
{
    int i, n = 0;
    int64_t whole, target = 1024, stride, levels[20];
    if (total <= 0 || bytes == 0 || !out) return 0;
    whole = next_power_of_two(ceil_div(total, 32));
    levels[n++] = 1;
    while (target <= bytes) target *= 32;
    stride = next_power_of_two(ceil_div(target, bytes));
    while (stride < whole) {
        levels[n++] = stride;
        if (stride > whole / 32) break;
        stride *= 32;
    }
    if (whole > 1) levels[n++] = 0;
    if (capacity < n) return 0;
    for (i = 0; i < n; ++i) out[i] = levels[n - 1 - i];
    return n;
}

int __cdecl DmParseLba(const WCHAR *text, int64_t total, int64_t *value)
{
    unsigned base = 10;
    uint64_t n = 0;
    const WCHAR *p = text;
    if (!value) return 0;
    *value = -1;
    if (!p || total < 1 || !*p) return 0;
    if (p[0] == L'0' && (p[1] == L'x' || p[1] == L'X')) { base = 16; p += 2; }
    if (!*p) return 0;
    for (; *p; ++p) {
        unsigned digit;
        if (*p >= L'0' && *p <= L'9') digit = *p - L'0';
        else if (*p >= L'a' && *p <= L'f') digit = *p - L'a' + 10U;
        else if (*p >= L'A' && *p <= L'F') digit = *p - L'A' + 10U;
        else return 0;
        if (digit >= base || n > ((uint64_t)INT64_MAX - digit) / base) return 0;
        n = n * base + digit;
    }
    if (n >= (uint64_t)total) return 0;
    *value = (int64_t)n;
    return 1;
}
