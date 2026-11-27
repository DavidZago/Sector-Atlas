#ifndef SECTOR_ATLAS_SECTOR_IO_H
#define SECTOR_ATLAS_SECTOR_IO_H

#include <windows.h>

typedef void (__cdecl *DiskFound)(LPCWSTR path, LPCWSTR name, int disk_number,
    LONGLONG length, DWORD sector_size, DWORD geometry_error, LONGLONG media_change_count);
typedef int (__cdecl *CancelRequested)(void);
typedef int (__cdecl *ReportSectors)(LONGLONG first_lba, LONGLONG sector_count, DWORD error);

/* Functions return Windows error codes. For sector operations, attempted is 0
   before submission, 1 after submission, or 2 when the post-operation identity
   check fails. Range callbacks run during the call, in ascending LBA order. */
DWORD __cdecl DmEnumerateDisks(DiskFound callback);
/* MSFT_PhysicalDisk.MediaType for each disk interface path. Unknown or
   ambiguous matches return 0, including when the storage provider is unavailable. */
void __cdecl DmQueryDiskMediaTypes(DWORD count, LPCWSTR const *paths, DWORD *types);
DWORD __cdecl DmProbeSector(LPCWSTR path, int number, LONGLONG length, DWORD sector_bytes,
    LONGLONG lba, LONGLONG media_count, int *attempted);
DWORD __cdecl DmProbeRange(LPCWSTR path, int number, LONGLONG length, DWORD sector_bytes,
    LONGLONG first, LONGLONG count, LONGLONG media_count, CancelRequested cancelled,
    ReportSectors report, int *attempted);
DWORD __cdecl DmProbeRangeWithDepth(LPCWSTR path, int number, LONGLONG length, DWORD sector_bytes,
    LONGLONG first, LONGLONG count, LONGLONG media_count, DWORD queue_depth,
    CancelRequested cancelled, ReportSectors report, int *attempted);

/* Device verification uses an attribute-only handle. A successful check reports
   a device status and never transfers sector contents. */
DWORD __cdecl DmVerifySector(LPCWSTR path, int number, LONGLONG length, DWORD sector_bytes,
    LONGLONG lba, LONGLONG media_count, int *attempted);
DWORD __cdecl DmVerifyRange(LPCWSTR path, int number, LONGLONG length, DWORD sector_bytes,
    LONGLONG first, LONGLONG count, LONGLONG media_count, CancelRequested cancelled,
    ReportSectors report, int *attempted);
DWORD __cdecl DmVerifyRangeWithDepth(LPCWSTR path, int number, LONGLONG length, DWORD sector_bytes,
    LONGLONG first, LONGLONG count, LONGLONG media_count, DWORD queue_depth,
    CancelRequested cancelled, ReportSectors report, int *attempted);

#endif
