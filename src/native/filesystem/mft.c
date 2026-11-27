#include "filesystem.h"
#include <winioctl.h>

void __cdecl FsFreeRuns(FS_RUN_LIST *layout)
{
    if (layout) { free(layout->runs); ZeroMemory(layout, sizeof *layout); }
}

static int __cdecl compare_run(const void *a, const void *b)
{
    LONGLONG left = ((const FS_RUN *)a)->start, right = ((const FS_RUN *)b)->start;
    return (left > right) - (left < right);
}

DWORD __cdecl FsSortMftRuns(FS_RUN *runs, INT count)
{
    LONGLONG end = 0;
    if (count < 0 || (count && !runs)) return ERROR_INVALID_PARAMETER;
    if (count > 1) qsort(runs, (size_t)count, sizeof *runs, compare_run);
    for (INT i = 0; i < count; i++) {
        if (runs[i].start < end || runs[i].count <= 0 || runs[i].start > LLONG_MAX - runs[i].count)
            return ERROR_INVALID_DATA;
        end = runs[i].start + runs[i].count;
    }
    return 0;
}

BOOL __cdecl FsMftIntersects(const FS_RUN *runs, INT count, LONGLONG first, LONGLONG last)
{
    INT low = 0, high = count;
    if (first > last || !runs) return FALSE;
    while (low < high) {
        INT mid = low + (high - low) / 2;
        if (runs[mid].start + runs[mid].count <= first) low = mid + 1;
        else high = mid;
    }
    return low < count && runs[low].start <= last;
}

DWORD fs_append_run(FS_RUN_LIST *list, LONGLONG first, LONGLONG count)
{
    if (list->count == list->capacity) {
        if (list->capacity > INT_MAX / (2 * sizeof(FS_RUN))) return ERROR_OUTOFMEMORY;
        DWORD capacity = list->capacity ? list->capacity * 2 : 16;
        FS_RUN *runs = realloc(list->runs, (size_t)capacity * sizeof *runs);
        if (!runs) return ERROR_OUTOFMEMORY;
        list->capacity = capacity;
        list->runs = runs;
    }
    list->runs[list->count].start = first;
    list->runs[list->count++].count = count;
    return 0;
}

static DWORD append_pointers(const BYTE *data, DWORD size, const FS_VOLUME *volume, LONGLONG *vcn, FS_RUN_LIST *out)
{
    if (size < 16 || fs_i64(data + 8) != *vcn) return ERROR_INVALID_DATA;
    DWORD count = fs_u32(data);
    if (!count || count > (size - 16) / 16) return ERROR_INVALID_DATA;
    for (DWORD i = 0; i < count; ++i) {
        LONGLONG next = fs_i64(data + 16 + i * 16), lcn = fs_i64(data + 24 + i * 16);
        if (next <= *vcn || lcn < -1 || (*vcn == 0 && (lcn < 0 ||
            (volume->mft_start >= 0 && lcn != volume->mft_start)))) return ERROR_INVALID_DATA;
        if (lcn >= 0) {
            if (next - *vcn > volume->clusters - lcn) return ERROR_INVALID_DATA;
            DWORD error = fs_append_run(out, lcn, next - *vcn);
            if (error) return error;
        }
        *vcn = next;
    }
    return 0;
}

/* ERROR_MORE_DATA means the allocation cannot be proven complete with this reply. */
static DWORD parse_layout(const FS_VOLUME *volume, const BYTE *data, DWORD used, LONGLONG cluster_bytes,
    BOOL by_cluster, LONGLONG *file_id, FS_RUN_LIST *out)
{
    if (used < 16 || fs_u32(data) != 1) return ERROR_INVALID_DATA;
    DWORD file = fs_u32(data + 4);
    if (file < 16 || file > used || used - file < 40 || fs_u32(data + file) != 1) return ERROR_INVALID_DATA;
    *file_id = fs_i64(data + file + 16);
    if (((ULONGLONG)*file_id & 0x0000ffffffffffffULL) != 0) return ERROR_INVALID_DATA;
    DWORD rel = fs_u32(data + file + 28);
    if (!rel && by_cluster) return ERROR_MORE_DATA;
    if (rel < 40 || rel > used - file || used - file - rel < 48) return ERROR_INVALID_DATA;
    for (DWORD stream = file + rel;;) {
        DWORD next = fs_u32(data + stream + 4), size = next ? next : used - stream;
        if (next && (next < 48 || next > used - stream - 48)) return ERROR_INVALID_DATA;
        DWORD name_size = fs_u32(data + stream + 44);
        if ((name_size & 1) || name_size > size - 48) return ERROR_INVALID_DATA;
        const BYTE *name = data + stream + 48;
        DWORD trimmed = name_size;
        while (trimmed && !name[trimmed - 1] && !name[trimmed - 2]) trimmed -= 2;
        if (fs_u32(data + stream + 36) == 0x80 &&
            (!trimmed || (trimmed == 14 && !memcmp(name, L"::$DATA", trimmed)))) {
            DWORD offset = fs_u32(data + stream + 12);
            if (!offset && by_cluster) return ERROR_MORE_DATA;
            if (offset < 48 + name_size || offset > size - 24) return ERROR_INVALID_DATA;
            const BYTE *extent = data + stream + offset;
            DWORD flags = fs_u32(extent);
            if (!(flags & 1)) return ERROR_INVALID_DATA;
            LONGLONG vcn = 0, total = 0, bytes = fs_i64(data + stream + 16);
            DWORD error = append_pointers(extent + 8, size - offset - 8, volume, &vcn, out);
            if (error) return error;
            for (DWORD i = 0; i < out->count; ++i) {
                if (out->runs[i].count > volume->clusters - total) return ERROR_INVALID_DATA;
                total += out->runs[i].count;
            }
            BOOL entire = cluster_bytes > 0 && bytes > 0 && !(bytes % cluster_bytes) && total == bytes / cluster_bytes;
            if (!(flags & 2) && !entire) return ERROR_MORE_DATA;
            if (cluster_bytes > 0 && !entire) return ERROR_INVALID_DATA;
            return FsSortMftRuns(out->runs, (INT)out->count);
        }
        if (!next) break;
        stream += next;
    }
    return by_cluster ? ERROR_MORE_DATA : ERROR_INVALID_DATA;
}

DWORD __cdecl FsParseMft(const FS_VOLUME *volume, const BYTE *data, DWORD used, LONGLONG bytes,
    BOOL by_cluster, LONGLONG *file_id, FS_RUN_LIST *out)
{
    if (!out) return ERROR_INVALID_PARAMETER;
    ZeroMemory(out, sizeof *out);
    if (!data || !volume || volume->clusters <= 0 || !file_id) return ERROR_INVALID_PARAMETER;
    DWORD error = parse_layout(volume, data, used, bytes, by_cluster, file_id, out);
    if (error) FsFreeRuns(out);
    return error;
}

static DWORD file_extents(HANDLE file, const FS_VOLUME *volume, HANDLE cancel, FS_RUN_LIST *out)
{
    const DWORD size = 16 * 1024;
    BYTE *buffer = malloc(size);
    DWORD error = 0;
    LONGLONG vcn = 0;
    if (!buffer) return ERROR_OUTOFMEMORY;
    for (;;) {
        DWORD used, status = fs_control(file, FSCTL_GET_RETRIEVAL_POINTERS, &vcn, sizeof vcn, buffer, size, &used, cancel);
        if (status == ERROR_HANDLE_EOF && out->count) break;
        if (status && status != ERROR_MORE_DATA) { error = status; break; }
        error = append_pointers(buffer, used, volume, &vcn, out);
        if (error || !status) break;
    }
    free(buffer);
    return error ? error : FsSortMftRuns(out->runs, (INT)out->count);
}

static DWORD query_layout(HANDLE device, const FS_VOLUME *volume, LONGLONG cluster_bytes, BOOL by_cluster,
    LONGLONG key, HANDLE cancel, LONGLONG *file_id, FS_RUN_LIST *out)
{
    struct { DWORD count, flags, type, pad; LONGLONG key, last; } input =
        { 1, 1 | 4 | 8, by_cluster ? 1u : 2u, 0, key, by_cluster ? 1 : key };
    for (DWORD size = 65536; size <= 32 * 1024 * 1024; size *= 2) {
        BYTE *reply = malloc(size);
        if (!reply) return ERROR_OUTOFMEMORY;
        DWORD used, error = fs_control(device, FSCTL_QUERY_FILE_LAYOUT, &input, sizeof input, reply, size, &used, cancel);
        if (!error) {
            error = FsParseMft(volume, reply, used, cluster_bytes, by_cluster, file_id, out);
            free(reply);
            return error;
        }
        free(reply);
        if (error != ERROR_INSUFFICIENT_BUFFER && error != ERROR_MORE_DATA) return error;
    }
    return ERROR_INSUFFICIENT_BUFFER;
}

static DWORD read_mft(const FS_VOLUME *volume, HANDLE cancel, FS_RUN_LIST *out, DWORD *partial_error)
{
    if (!out || !volume || !partial_error) return ERROR_INVALID_PARAMETER;
    ZeroMemory(out, sizeof *out);
    *partial_error = 0;
    if (fs_cancelled(cancel)) return ERROR_CANCELLED;
    if (_wcsicmp(volume->format, L"NTFS")) { *partial_error = ERROR_NOT_SUPPORTED; return 0; }
    WCHAR device[128], mft[140];
    DWORD error = ERROR_PATH_NOT_FOUND;
    if (fs_device_path(volume->root, device, ARRAYSIZE(device))) {
        swprintf_s(mft, ARRAYSIZE(mft), L"%ls$MFT", volume->root);
        HANDLE file = CreateFileW(mft, FILE_READ_ATTRIBUTES, FS_SHARE, NULL, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, NULL);
        if (file != INVALID_HANDLE_VALUE) {
            error = file_extents(file, volume, cancel, out);
            CloseHandle(file);
            if (!error) return 0;
            FsFreeRuns(out);
            if (error == ERROR_CANCELLED || error == ERROR_OUTOFMEMORY) return error;
        }
        file = CreateFileW(device, GENERIC_READ, FS_SHARE, NULL, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, NULL);
        error = file == INVALID_HANDLE_VALUE ? GetLastError() : 0;
        if (!error) {
            DWORD sectors, bytes, avail, total;
            LONGLONG cluster_bytes = GetDiskFreeSpaceW(volume->root, &sectors, &bytes, &avail, &total) &&
                sectors == (DWORD)volume->sectors_per_cluster ? (LONGLONG)bytes * sectors : 0;
            LONGLONG id = 0;
            error = ERROR_MORE_DATA;
            if (volume->mft_start >= 0)
                error = query_layout(file, volume, cluster_bytes, TRUE, volume->mft_start, cancel, &id, out);
            if (error == ERROR_MORE_DATA) error = query_layout(file, volume, cluster_bytes, FALSE, id, cancel, &id, out);
            CloseHandle(file);
            if (!error) return 0;
            if (error == ERROR_CANCELLED || error == ERROR_OUTOFMEMORY) return error;
        }
    }
    *partial_error = error;
    return volume->mft_start >= 0 && volume->mft_start < volume->clusters ? fs_append_run(out, volume->mft_start, 1) : 0;
}

DWORD __cdecl FsReadMft(INT disk, LONGLONG disk_bytes, DWORD sector_bytes, const FS_VOLUME *volume,
    HANDLE cancel, FS_RUN_LIST *out, DWORD *partial_error)
{
    if (!out || !volume || !partial_error) return ERROR_INVALID_PARAMETER;
    ZeroMemory(out, sizeof *out);
    if (fs_cancelled(cancel)) return ERROR_CANCELLED;
    if (!FsVolumeCurrent(disk, disk_bytes, sector_bytes, volume)) return ERROR_MEDIA_CHANGED;
    DWORD error = read_mft(volume, cancel, out, partial_error);
    if (!error && fs_cancelled(cancel)) error = ERROR_CANCELLED;
    if (!error && !FsVolumeCurrent(disk, disk_bytes, sector_bytes, volume)) error = ERROR_MEDIA_CHANGED;
    if (error) FsFreeRuns(out);
    return error;
}
