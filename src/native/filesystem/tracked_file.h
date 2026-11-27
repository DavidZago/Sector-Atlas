#pragma once
#include "filesystem.h"

#define FS_TRACK_COMPRESSED 1u
#define FS_TRACK_SPARSE     2u
#define FS_TRACK_ENCRYPTED  4u

typedef struct {
    FS_VOLUME volume;
    INT disk_number;
    DWORD sector_bytes;
    LONGLONG disk_bytes, file_bytes;
    FS_RUN_LIST clusters; /* Absolute LCNs on volume, sorted by physical position. */
    FS_RUN_LIST sectors;  /* Absolute disk LBAs containing at least one valid file byte. */
    DWORD sector_status;  /* Nonzero Windows error: cluster allocation only. */
    DWORD flags;
} FS_TRACKED_FILE;

/* Capture the unnamed data stream's placement without opening it for data access.
   The caller owns a successful snapshot and releases it with FsFreeTrackedFile. */
FS_API DWORD __cdecl FsTrackFile(const WCHAR *path, HANDLE cancel, FS_TRACKED_FILE *result);
FS_API void __cdecl FsFreeTrackedFile(FS_TRACKED_FILE *result);

/* For a folder scan, the caller opens each regular file relative to a verified
   NTFS directory and supplies its already-established disk geometry. */
DWORD fs_capture_file(HANDLE file, HANDLE cancel, const FS_TRACKED_FILE *folder, FS_TRACKED_FILE *result);

typedef INT (__cdecl *FS_FOLDER_VISITOR)(const WCHAR *relative_path, const FS_TRACKED_FILE *file,
    DWORD error, DWORD attributes);
FS_API DWORD __cdecl FsScanInstallFolder(const WCHAR *path, HANDLE cancel, FS_FOLDER_VISITOR visit,
    FS_TRACKED_FILE *folder);

/* Length of the unnamed stream in bytes; -1 when no file length is available. */
typedef INT (__cdecl *FS_FOLDER_SIZE_VISITOR)(const WCHAR *relative_path, const FS_TRACKED_FILE *file,
    DWORD error, DWORD attributes, LONGLONG file_bytes);
FS_API DWORD __cdecl FsScanInstallFolderWithSizes(const WCHAR *path, HANDLE cancel,
    FS_FOLDER_SIZE_VISITOR visit, FS_TRACKED_FILE *folder);
