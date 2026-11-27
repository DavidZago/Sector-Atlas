#pragma once

#include <windows.h>
#include <stdint.h>
#include <limits.h>
#include <wchar.h>
#include <stdlib.h>
#include <string.h>

#define FS_API __declspec(dllexport)
#define FS_SHARE (FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE)
#define FS_MAX_OWNERS 2048

/* Coordinates of a single verified, contiguous filesystem on one Windows disk. */
typedef struct {
    WCHAR root[128];
    WCHAR format[32];
    LONGLONG first_lba, clusters, serial, mft_start;
    INT sectors_per_cluster;
} FS_VOLUME;

typedef struct { LONGLONG start, count; } FS_RUN;
typedef enum { FS_FILE, FS_FREE, FS_ALLOCATED, FS_UNKNOWN, FS_RESTRICTED, FS_UNSUPPORTED } FS_OWNER_KIND;
typedef struct {
    INT kind, is_mft, name_count;
    WCHAR **names;
} FS_OWNER;
typedef struct { INT count; FS_OWNER *rows; } FS_OWNERS;
typedef INT (__cdecl *FS_VOLUME_CALLBACK)(const FS_VOLUME *, const WCHAR *);

typedef struct {
    INT disk_number, volume_count;
    LONGLONG disk_bytes, total_bytes, free_bytes;
} FS_DISK_SPACE;
FS_API DWORD __cdecl FsQueryDiskSpace(FS_DISK_SPACE *disks, INT count);
FS_API DWORD __cdecl FsEnumerateVolumes(INT disk, LONGLONG disk_bytes, DWORD sector_bytes, FS_VOLUME_CALLBACK add);
FS_API BOOL __cdecl FsVolumeCurrent(INT disk, LONGLONG disk_bytes, DWORD sector_bytes, const FS_VOLUME *expected);
FS_API LONGLONG __cdecl FsLastLba(LONGLONG first, LONGLONG clusters, INT sectors_per_cluster);
FS_API LONGLONG __cdecl FsLbaAt(LONGLONG first, LONGLONG clusters, INT sectors_per_cluster, LONGLONG lcn);
FS_API LONGLONG __cdecl FsClusterAt(LONGLONG first, LONGLONG clusters, INT sectors_per_cluster, LONGLONG lba);
BOOL fs_device_path(const WCHAR *root, WCHAR *target, size_t capacity);
DWORD fs_resolve_volume(const WCHAR *root, FS_VOLUME *volume, INT *disk, LONGLONG *disk_bytes, DWORD *sector_bytes);
DWORD fs_control(HANDLE file, DWORD code, const void *input, DWORD input_size,
    void *output, DWORD output_size, DWORD *used, HANDLE cancel);

FS_OWNERS *fs_owners_new(INT count);
DWORD fs_owner_add(FS_OWNERS *table, INT index, const WCHAR *name);
FS_API void __cdecl FsFreeOwners(FS_OWNERS *owners);
FS_API const FS_OWNER *__cdecl FsOwnerAt(const FS_OWNERS *owners, INT index);
FS_API INT __cdecl FsClassifyOwner(INT allocation, DWORD lookup_error, BOOL named);
FS_API DWORD __cdecl FsParseOwners(const WCHAR *volume_name, LONGLONG first, INT count,
    const BYTE *reply, DWORD used, FS_OWNERS **out);
FS_API void __cdecl FsParseBitmap(const BYTE *reply, DWORD used, LONGLONG first, BYTE *states, INT count);
FS_API DWORD __cdecl FsReadOwners(INT disk, LONGLONG disk_bytes, DWORD sector_bytes, const FS_VOLUME *volume,
    const WCHAR *display_name, LONGLONG first, INT count, HANDLE cancel, FS_OWNERS **out);
/* A set byte confirms every real cluster in that group was free. Errors clear the whole result. */
FS_API DWORD __cdecl FsReadFreeGroups(INT disk, LONGLONG disk_bytes, DWORD sector_bytes, const FS_VOLUME *volume,
    LONGLONG first_lcn, LONGLONG clusters_per_group, INT count, BYTE *all_free, HANDLE cancel);
FS_API DWORD __cdecl FsCountFreeClusters(INT disk, LONGLONG disk_bytes, DWORD sector_bytes, const FS_VOLUME *volume,
    LONGLONG first_lcn, LONGLONG clusters_per_group, INT count, LONGLONG *free_counts, HANDLE cancel);

typedef struct { FS_RUN *runs; DWORD count, capacity; } FS_RUN_LIST;
DWORD fs_append_run(FS_RUN_LIST *list, LONGLONG first, LONGLONG count);
FS_API void __cdecl FsFreeRuns(FS_RUN_LIST *layout);
FS_API DWORD __cdecl FsReadMft(INT disk, LONGLONG disk_bytes, DWORD sector_bytes, const FS_VOLUME *volume,
    HANDLE cancel, FS_RUN_LIST *out, DWORD *partial_error);
FS_API DWORD __cdecl FsParseMft(const FS_VOLUME *volume, const BYTE *reply, DWORD used, LONGLONG cluster_bytes,
    BOOL by_cluster, LONGLONG *file_id, FS_RUN_LIST *out);
FS_API DWORD __cdecl FsSortMftRuns(FS_RUN *runs, INT count);
FS_API BOOL __cdecl FsMftIntersects(const FS_RUN *runs, INT count, LONGLONG first, LONGLONG last);

/* Variable-length FSCTL records need not be aligned on an eight-byte boundary. */
static inline DWORD fs_u32(const BYTE *p) { DWORD v; memcpy(&v, p, sizeof v); return v; }
static inline LONGLONG fs_i64(const BYTE *p) { LONGLONG v; memcpy(&v, p, sizeof v); return v; }
static inline BOOL fs_cancelled(HANDLE event) { return event && WaitForSingleObject(event, 0) == WAIT_OBJECT_0; }
static inline BOOL fs_supports_bitmap(const WCHAR *format)
{
    return !_wcsnicmp(format, L"NTFS", 5) || !_wcsnicmp(format, L"FAT", 4) ||
        !_wcsnicmp(format, L"FAT32", 6) || !_wcsnicmp(format, L"exFAT", 6);
}
