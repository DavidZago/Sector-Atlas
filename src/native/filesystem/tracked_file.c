#include "tracked_file.h"
#include "file_data_ranges.h"
#include <winioctl.h>

void __cdecl FsFreeTrackedFile(FS_TRACKED_FILE *result)
{
    if (!result) return;
    FsFreeRuns(&result->clusters);
    FsFreeRuns(&result->sectors);
    ZeroMemory(result, sizeof *result);
}

static DWORD file_volume(HANDLE file, DWORD file_serial, FS_TRACKED_FILE *result)
{
    DWORD flags = FILE_NAME_OPENED | VOLUME_NAME_GUID;
    DWORD capacity = GetFinalPathNameByHandleW(file, NULL, 0, flags);
    if (!capacity) return GetLastError();
    if (capacity > 32768) return ERROR_INVALID_NAME;
    WCHAR *name = calloc(capacity, sizeof *name);
    if (!name) return ERROR_OUTOFMEMORY;
    DWORD length = GetFinalPathNameByHandleW(file, name, capacity, flags);
    DWORD error = 0;
    if (!length) error = GetLastError();
    else if (length >= capacity) error = ERROR_MORE_DATA;
    else {
        WCHAR *delimiter = wcsstr(name, L"}\\");
        if (_wcsnicmp(name, L"\\\\?\\Volume{", 11) || !delimiter) error = ERROR_NOT_SUPPORTED;
        else if (wcschr(delimiter + 2, L':')) error = ERROR_NOT_SUPPORTED; /* named stream */
        else {
            DWORD root_serial;
            delimiter[2] = L'\0';
            if (!GetVolumeInformationW(name, NULL, 0, &root_serial, NULL, NULL, NULL, 0)) error = GetLastError();
            else if (root_serial != file_serial) error = ERROR_MEDIA_CHANGED;
            else error = fs_resolve_volume(name, &result->volume, &result->disk_number, &result->disk_bytes, &result->sector_bytes);
        }
    }
    free(name);
    return error;
}

/* Keep allocated clusters even for preallocation past the file's valid bytes.
   Only direct, initialized file bytes can contribute a sector to the second list. */
static DWORD append_extent(FS_TRACKED_FILE *result, LONGLONG vcn, LONGLONG next, LONGLONG lcn, LONGLONG valid_sectors)
{
    if (vcn < 0 || next <= vcn || lcn < -1) return ERROR_INVALID_DATA;
    if (lcn == -1) return 0;
    LONGLONG count = next - vcn;
    FS_VOLUME *volume = &result->volume;
    if (lcn >= volume->clusters || count > volume->clusters - lcn) return ERROR_INVALID_DATA;
    DWORD error = fs_append_run(&result->clusters, lcn, count);
    if (error || valid_sectors <= 0 || vcn > (valid_sectors - 1) / volume->sectors_per_cluster) return error;

    LONGLONG first = FsLbaAt(volume->first_lba, volume->clusters, volume->sectors_per_cluster, lcn);
    if (first < 0) return ERROR_INVALID_DATA;
    LONGLONG remaining = valid_sectors - vcn * volume->sectors_per_cluster;
    LONGLONG span = count * volume->sectors_per_cluster;
    return fs_append_run(&result->sectors, first, min(remaining, span));
}

static DWORD append_reply(FS_TRACKED_FILE *result, const BYTE *reply, DWORD used, LONGLONG *vcn, LONGLONG valid_sectors)
{
    if (used < 16 || fs_i64(reply + 8) != *vcn) return ERROR_INVALID_DATA;
    DWORD entries = fs_u32(reply);
    if (!entries || entries > (used - 16) / 16) return ERROR_INVALID_DATA;
    for (DWORD i = 0; i < entries; ++i) {
        const BYTE *extent = reply + 16 + 16 * i;
        LONGLONG next = fs_i64(extent);
        DWORD error = append_extent(result, *vcn, next, fs_i64(extent + 8), valid_sectors);
        if (error) return error;
        *vcn = next;
    }
    return 0;
}

static DWORD file_extents(HANDLE file, HANDLE cancel, FS_TRACKED_FILE *result, LONGLONG valid_bytes)
{
    BYTE reply[16384];
    LONGLONG vcn = 0;
    LONGLONG valid_sectors = valid_bytes > 0 ? 1 + (valid_bytes - 1) / result->sector_bytes : 0;
    for (;;) {
        DWORD used;
        DWORD status = fs_control(file, FSCTL_GET_RETRIEVAL_POINTERS, &vcn, sizeof vcn, reply, sizeof reply, &used, cancel);
        if (status == ERROR_HANDLE_EOF) break; /* Includes resident/empty streams. */
        if (status && status != ERROR_MORE_DATA) return status;
        DWORD error = append_reply(result, reply, used, &vcn, valid_sectors);
        if (error) return error;
        if (!status) break;
    }
    LONGLONG cluster_bytes = (LONGLONG)result->volume.sectors_per_cluster * result->sector_bytes;
    if (vcn && result->file_bytes && vcn < 1 + (result->file_bytes - 1) / cluster_bytes) return ERROR_INVALID_DATA;
    DWORD error = FsSortMftRuns(result->clusters.runs, (INT)result->clusters.count);
    return error ? error : FsSortMftRuns(result->sectors.runs, (INT)result->sectors.count);
}

DWORD fs_capture_file(HANDLE file, HANDLE cancel, const FS_TRACKED_FILE *folder, FS_TRACKED_FILE *result)
{
    BY_HANDLE_FILE_INFORMATION info;
    FILE_BASIC_INFO before, after;
    if (GetFileType(file) != FILE_TYPE_DISK) return ERROR_NOT_SUPPORTED;
    if (!GetFileInformationByHandle(file, &info)) return GetLastError();
    if (!GetFileInformationByHandleEx(file, FileBasicInfo, &before, sizeof before)) return GetLastError();
    DWORD attr = info.dwFileAttributes;
    if (attr & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_OFFLINE |
                FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS | FILE_ATTRIBUTE_RECALL_ON_OPEN)) return ERROR_NOT_SUPPORTED;
    if (info.nFileSizeHigh > LONG_MAX) return ERROR_FILE_TOO_LARGE;
    result->file_bytes = ((LONGLONG)info.nFileSizeHigh << 32) | info.nFileSizeLow;
    if (attr & FILE_ATTRIBUTE_COMPRESSED) result->flags |= FS_TRACK_COMPRESSED;
    if (attr & FILE_ATTRIBUTE_ENCRYPTED)  result->flags |= FS_TRACK_ENCRYPTED;
    if (attr & FILE_ATTRIBUTE_SPARSE_FILE) result->flags |= FS_TRACK_SPARSE;
    DWORD error = ERROR_SUCCESS;
    if (folder) {
        result->volume = folder->volume;
        result->disk_number = folder->disk_number;
        result->disk_bytes = folder->disk_bytes;
        result->sector_bytes = folder->sector_bytes;
    } else error = file_volume(file, info.dwVolumeSerialNumber, result);
    if (error) return error;
    LONGLONG valid_bytes = 0;
    if (result->flags & (FS_TRACK_COMPRESSED | FS_TRACK_ENCRYPTED)) result->sector_status = ERROR_NOT_SUPPORTED;
    else result->sector_status = fs_file_valid_length(file, result->file_bytes, cancel, &valid_bytes);
    if (result->sector_status == ERROR_CANCELLED) return ERROR_CANCELLED;
    if (result->sector_status) valid_bytes = 0;
    if (valid_bytes < 0 || valid_bytes > result->file_bytes) return ERROR_INVALID_DATA;
    error = file_extents(file, cancel, result, valid_bytes);
    if (error) return error;
    if (fs_cancelled(cancel)) return ERROR_CANCELLED;
    LARGE_INTEGER final_size;
    if (!GetFileSizeEx(file, &final_size) || !GetFileInformationByHandleEx(file, FileBasicInfo, &after, sizeof after))
        return GetLastError();
    if (final_size.QuadPart != result->file_bytes || before.ChangeTime.QuadPart != after.ChangeTime.QuadPart ||
        before.LastWriteTime.QuadPart != after.LastWriteTime.QuadPart || before.FileAttributes != after.FileAttributes)
        return ERROR_RETRY;
    if (!result->sector_status) {
        LONGLONG final_valid;
        error = fs_file_valid_length(file, result->file_bytes, cancel, &final_valid);
        if (error) return error;
        if (final_valid != valid_bytes) return ERROR_RETRY;
    }
    if (!folder && !FsVolumeCurrent(result->disk_number, result->disk_bytes, result->sector_bytes, &result->volume))
        return ERROR_MEDIA_CHANGED;
    return 0;
}

DWORD __cdecl FsTrackFile(const WCHAR *path, HANDLE cancel, FS_TRACKED_FILE *result)
{
    if (!result) return ERROR_INVALID_PARAMETER;
    ZeroMemory(result, sizeof *result);
    if (!path || !*path) return ERROR_INVALID_NAME;
    if (fs_cancelled(cancel)) return ERROR_CANCELLED;
    HANDLE file = CreateFileW(path, FILE_READ_ATTRIBUTES, FILE_SHARE_READ, NULL, OPEN_EXISTING,
        FILE_FLAG_OVERLAPPED | FILE_FLAG_OPEN_NO_RECALL, NULL);
    if (file == INVALID_HANDLE_VALUE) return GetLastError();
    DWORD error = fs_capture_file(file, cancel, NULL, result);
    CloseHandle(file);
    if (!error && fs_cancelled(cancel)) error = ERROR_CANCELLED;
    if (error) FsFreeTrackedFile(result);
    return error;
}
