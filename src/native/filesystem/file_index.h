#pragma once
#include "filesystem.h"

/* Immutable snapshot of retrieval pointers obtained from accessible files.
   An index owns its paths. The caller owns each returned owner table. */
typedef struct FS_FILE_INDEX FS_FILE_INDEX;
FS_API DWORD __cdecl FsIndexBuild(INT disk, LONGLONG disk_bytes, DWORD sector_bytes,
    const FS_VOLUME *volume, const WCHAR *display_root, HANDLE cancel, FS_FILE_INDEX **out);
FS_API DWORD __cdecl FsIndexRead(const FS_FILE_INDEX *index, LONGLONG first, INT count,
    HANDLE cancel, FS_OWNERS **out);
FS_API void __cdecl FsIndexFree(FS_FILE_INDEX *index);
