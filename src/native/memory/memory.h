#ifndef SA_MEMORY_H
#define SA_MEMORY_H

#include <windows.h>
#include <stdint.h>
#include <limits.h>

#define RAM_API __declspec(dllexport)
#define RAM_BATCH 4096
#define RAM_TILES 256

typedef struct RamRange {
    int64_t first, count;
} RamRange;
typedef enum RamKind {
    RAM_PROCESS,
    RAM_KERNEL,
    RAM_FILE,
    RAM_AVAILABLE,
    RAM_OTHER,
    RAM_UNKNOWN,
    RAM_KIND_COUNT
} RamKind;
typedef struct RamPageInfo {
    int kind, use, state, pid;
    wchar_t name[17];
} RamPageInfo;

/* Physical query functions return NTSTATUS. Page identities expose only classification
   and corroborated process names; the kernel's address union never crosses the ABI. */
typedef void(__cdecl *RamRangeCallback)(int64_t first, int64_t count);
RAM_API ULONG __cdecl DmRamRanges(RamRangeCallback emit);
RAM_API ULONG __cdecl DmRamPages(RamRange range, int64_t first, int count, RamPageInfo *pages, int *kinds);

/* Geometry and statistics functions use Win32 errors. All PFN intervals are half-open. */
typedef struct RamAtlas RamAtlas;
typedef struct RamTile {
    int64_t first, span, installed;
} RamTile;
typedef void(__cdecl *RamSliceCallback)(int range_index, int64_t first, int64_t count);
RAM_API DWORD __cdecl DmRamAtlasCreate(const RamRange *ranges, int count, RamAtlas **out, int64_t *installed,
                                       int64_t *end, int64_t *root_width);
RAM_API void __cdecl DmRamAtlasFree(RamAtlas *atlas);
RAM_API DWORD __cdecl DmRamAtlasView(const RamAtlas *atlas, int64_t pfn, int64_t width, RamTile *tiles,
                                     int *count, int64_t *child_width);
/* Fill the configured rectangular window containing pfn. Only addressable tiles are emitted. */
RAM_API DWORD __cdecl DmRamAtlasGrid(const RamAtlas *atlas, int64_t pfn, int64_t tile_pages, int capacity,
                                     RamTile *tiles, int *count);
RAM_API DWORD __cdecl DmRamAtlasSlices(const RamAtlas *atlas, int64_t first, int64_t count,
                                       RamSliceCallback emit);
RAM_API int __cdecl DmRamTileIndex(int64_t first, int64_t end, int64_t width, int64_t pfn);

typedef struct RamCache RamCache;
typedef int(__cdecl *RamCancelled)(void);
typedef void(__cdecl *RamProgress)(int64_t completed);
RAM_API RamCache *__cdecl DmRamCacheCreate(void);
RAM_API void __cdecl DmRamCacheFree(RamCache *cache);
RAM_API DWORD __cdecl DmRamRecord(RamCache *cache, int64_t first, int count, const int *kinds);
RAM_API DWORD __cdecl DmRamSummary(RamCache *cache, int64_t first, int64_t count, int64_t *result);
RAM_API DWORD __cdecl DmRamScan(RamCache *cache, const RamRange *ranges, int count, RamCancelled cancelled,
                                RamProgress progress, ULONG *query_status);

typedef struct RamStats {
    int64_t captured_filetime, page_bytes, total_bytes, available_bytes, paged_pool, nonpaged_pool;
    DWORD process_error;
} RamStats;
typedef void(__cdecl *RamProcessCallback)(int pid, const wchar_t *name, int64_t working_set);
RAM_API DWORD __cdecl DmRamStats(RamStats *stats, RamProcessCallback emit);

#endif
