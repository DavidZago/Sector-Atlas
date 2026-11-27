#ifndef SECTOR_ATLAS_DISK_MAP_H
#define SECTOR_ATLAS_DISK_MAP_H

#include <windows.h>
#include <stdint.h>

#define DM_DISK_API __declspec(dllexport)
#define DM_MAX_CELLS 1024

typedef struct {
    int64_t first, count, span, stride;
    int cells, rows, columns;
} DmPage;
typedef enum { DM_WHOLE_DRIVE, DM_HALF_GIB, DM_ONE_MIB, DM_CLUSTER_SECTORS } DmView;
typedef enum {
    DM_UNKNOWN, DM_READABLE, DM_READ_ERROR, DM_DENIED, DM_CHANGED, DM_UNAVAILABLE,
    DM_INVALID, DM_CANCELLED, DM_FAILED, DM_VERIFIED, DM_VERIFY_ERROR, DM_VERIFY_UNSUPPORTED
} DmProbeStatus;
typedef enum { DM_CHECK_VERIFY, DM_CHECK_READ } DmCheckMode;
/* A raw-read result retains its original 0/1 attempted flag and ABI layout. */
enum { DM_OPERATION_ATTEMPTED = 1, DM_OPERATION_VERIFY = 2 };
typedef struct { int status, error, flags; } DmProbeValue;
typedef enum { DM_CELL_UNKNOWN, DM_CELL_READABLE, DM_CELL_UNREADABLE, DM_CELL_RESTRICTED,
               DM_CELL_ERROR, DM_CELL_PARTIAL, DM_CELL_VERIFIED, DM_CELL_VERIFY_ERROR,
               DM_CELL_VERIFY_UNSUPPORTED } DmCellState;
/* Counts of individual sectors by display state. PARTIAL describes a tile, so its count is zero. */
typedef struct { int64_t sectors[DM_CELL_VERIFY_UNSUPPORTED + 1]; } DmCellCheckCounts;

DM_DISK_API int64_t __cdecl DmDiskSectorCount(int64_t bytes, unsigned sector_bytes);
DM_DISK_API int __cdecl DmPageMake(int64_t first, int64_t count, int64_t span, int64_t stride,
                                  int rows, int columns, DmPage *page);
DM_DISK_API int __cdecl DmFixedPage(int64_t total, int64_t lba, unsigned bytes, int view, DmPage *page);
DM_DISK_API int __cdecl DmClusterPage(int64_t total, int64_t origin, int64_t clusters, int64_t sectors,
                                     int64_t lba, int view, DmPage *page);
DM_DISK_API int __cdecl DmScaledPage(int64_t total, int64_t lba, int64_t stride, int64_t span, DmPage *page);
DM_DISK_API int __cdecl DmNeighborPage(int64_t total, const DmPage *old, int direction, DmPage *page);
DM_DISK_API int __cdecl DmPageCell(const DmPage *page, int index, int64_t *first, int64_t *count);
DM_DISK_API int __cdecl DmPageIndex(const DmPage *page, int64_t lba);
DM_DISK_API int __cdecl DmZoomLevels(int64_t total, unsigned sector_bytes, int64_t *out, int capacity);
DM_DISK_API int __cdecl DmParseLba(const WCHAR *text, int64_t total, int64_t *value);

typedef struct DmResultMap DmResultMap;
DM_DISK_API int __cdecl DmClassifyProbe(int error, int attempted);
DM_DISK_API void __cdecl DmDescribeCheck(int error, int attempted, DmCheckMode mode, DmProbeValue *out);
DM_DISK_API DmResultMap *__cdecl DmCreateResultMap(int64_t count);
DM_DISK_API void __cdecl DmFreeResultMap(DmResultMap *map);
DM_DISK_API int64_t __cdecl DmCachedCount(DmResultMap *map);
DM_DISK_API DWORD __cdecl DmGetResult(DmResultMap *map, int64_t lba, DmProbeValue *out);
DM_DISK_API DWORD __cdecl DmRecordResult(DmResultMap *map, int64_t first, int64_t count, DmProbeValue value);
DM_DISK_API DWORD __cdecl DmCellStates(DmResultMap *map, const DmPage *page, unsigned char *out, int capacity);
DM_DISK_API DWORD __cdecl DmSummarizeCells(DmResultMap *map, const DmPage *page, unsigned char *states,
                                         DmCellCheckCounts *counts, int capacity);

#endif
