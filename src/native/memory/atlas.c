#include "memory.h"
#include <stdlib.h>

typedef struct AtlasRange {
    RamRange span;
    int original;
    int64_t prefix;
} AtlasRange;
struct RamAtlas {
    AtlasRange *ranges;
    int count, levels;
    int64_t pages, end, widths[9];
};

static int compare_first(const void *a, const void *b)
{
    const AtlasRange *left = a, *right = b;
    return left->span.first < right->span.first ? -1 : left->span.first > right->span.first;
}

DWORD __cdecl DmRamAtlasCreate(const RamRange *ranges, int count, RamAtlas **out, int64_t *installed,
                               int64_t *end, int64_t *root_width)
{
    RamAtlas *atlas;
    int i, bits = 0, steps;
    if (!out || !installed || !end || !root_width || count < 0 || (count && !ranges))
        return ERROR_INVALID_PARAMETER;
    *out = NULL;
    atlas = calloc(1, sizeof(*atlas));
    if (!atlas)
        return ERROR_NOT_ENOUGH_MEMORY;
    if (count) {
        atlas->ranges = calloc((size_t)count, sizeof(*atlas->ranges));
        if (!atlas->ranges) {
            free(atlas);
            return ERROR_NOT_ENOUGH_MEMORY;
        }
        for (i = 0; i < count; ++i) {
            atlas->ranges[i].span = ranges[i];
            atlas->ranges[i].original = i;
        }
        qsort(atlas->ranges, (size_t)count, sizeof(*atlas->ranges), compare_first);
    }
    atlas->count = count;
    for (i = 0; i < count; ++i) {
        AtlasRange *r = &atlas->ranges[i];
        if (r->span.first < atlas->end || r->span.count <= 0 || r->span.first > INT64_MAX - r->span.count) {
            DmRamAtlasFree(atlas);
            return ERROR_INVALID_PARAMETER;
        }
        r->prefix = atlas->pages;
        atlas->pages += r->span.count;
        atlas->end = r->span.first + r->span.count;
    }
    /* Choose the finest power-of-two root width which fits the screen, then
       divide its address bits evenly. Every child window fits exactly inside its parent. */
    if (atlas->end)
        while (((atlas->end - 1) >> bits) >= RAM_TILES)
            ++bits;
    steps = (bits + 7) / 8;
    atlas->levels = steps + 1;
    atlas->widths[0] = INT64_C(1) << bits;
    for (i = 0; i < steps; ++i) {
        int remaining = steps - i;
        bits -= (bits + remaining - 1) / remaining;
        atlas->widths[i + 1] = INT64_C(1) << bits;
    }
    *installed = atlas->pages;
    *end = atlas->end;
    *root_width = atlas->widths[0];
    *out = atlas;
    return 0;
}

void __cdecl DmRamAtlasFree(RamAtlas *atlas)
{
    if (atlas) {
        free(atlas->ranges);
        free(atlas);
    }
}

static int first_range_after(const RamAtlas *atlas, int64_t pfn)
{
    int low = 0, high = atlas->count;
    while (low < high) {
        int mid = low + (high - low) / 2;
        RamRange r = atlas->ranges[mid].span;
        if (r.first + r.count <= pfn)
            low = mid + 1;
        else
            high = mid;
    }
    return low;
}

static int64_t pages_before(const RamAtlas *atlas, int64_t pfn)
{
    int idx = first_range_after(atlas, pfn);
    if (idx == atlas->count)
        return atlas->pages;
    return atlas->ranges[idx].prefix + max(INT64_C(0), pfn - atlas->ranges[idx].span.first);
}

static void fill_window(const RamAtlas *atlas, int64_t pfn, int64_t width, int64_t window_pages,
                        RamTile *tiles, int *count)
{
    int64_t first = pfn - pfn % window_pages;
    int64_t end = first + min(window_pages, atlas->end - first);
    int64_t installed = pages_before(atlas, first);
    *count = (int)(1 + (end - first - 1) / width);
    for (int i = 0; i < *count; ++i) {
        int64_t span = min(width, end - first);
        int64_t next_installed = pages_before(atlas, first + span);
        tiles[i].first = first;
        tiles[i].span = span;
        tiles[i].installed = next_installed - installed;
        installed = next_installed;
        first += span;
    }
}

DWORD __cdecl DmRamAtlasGrid(const RamAtlas *atlas, int64_t pfn, int64_t tile_pages, int capacity,
                             RamTile *tiles, int *count)
{
    if (!atlas || !tiles || !count || pfn < 0 || pfn >= atlas->end || capacity < 1 || tile_pages < 1 ||
        tile_pages > INT64_MAX / capacity)
        return ERROR_INVALID_PARAMETER;
    fill_window(atlas, pfn, tile_pages, tile_pages * capacity, tiles, count);
    return 0;
}

/* Legacy callers use the original automatically sized hierarchy. */
DWORD __cdecl DmRamAtlasView(const RamAtlas *atlas, int64_t pfn, int64_t width, RamTile *tiles, int *count,
                             int64_t *child_width)
{
    if (!atlas || !tiles || !count || !child_width || pfn < 0 || pfn >= atlas->end)
        return ERROR_INVALID_PARAMETER;
    for (int level = 0; level < atlas->levels; ++level) {
        if (atlas->widths[level] != width)
            continue;
        int64_t parent = level ? atlas->widths[level - 1] : atlas->end;
        fill_window(atlas, pfn, width, parent, tiles, count);
        *child_width = level + 1 < atlas->levels ? atlas->widths[level + 1] : 0;
        return 0;
    }
    return ERROR_INVALID_PARAMETER;
}

DWORD __cdecl DmRamAtlasSlices(const RamAtlas *atlas, int64_t first, int64_t count, RamSliceCallback emit)
{
    int64_t end;
    int i;
    if (!atlas || !emit || first < 0 || first > atlas->end || count < 0 || count > atlas->end - first)
        return ERROR_INVALID_PARAMETER;
    end = first + count;
    for (i = first_range_after(atlas, first); i < atlas->count && atlas->ranges[i].span.first < end; ++i) {
        const AtlasRange *r = &atlas->ranges[i];
        int64_t begin = max(first, r->span.first), finish = min(end, r->span.first + r->span.count);
        if (begin < finish)
            emit(r->original, begin, finish - begin);
    }
    return 0;
}

int __cdecl DmRamTileIndex(int64_t first, int64_t end, int64_t width, int64_t pfn)
{
    return pfn < first || pfn >= end || width <= 0 ? -1 : (int)((pfn - first) / width);
}
