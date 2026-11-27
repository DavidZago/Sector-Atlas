#include "filesystem.h"
#include <winioctl.h>
#include <stddef.h>

enum { bitmap_header = offsetof(VOLUME_BITMAP_BUFFER, Buffer), bitmap_bytes = 256 * 1024 };

/* Only the bits within the half-open interval participate, including both partial edge bytes. */
static LONGLONG allocated_bits(const BYTE *bits, size_t first, size_t end)
{
    static const BYTE popcount[] = {0, 1, 1, 2, 1, 2, 2, 3, 1, 2, 2, 3, 2, 3, 3, 4};
    LONGLONG total = 0;
    while (first < end && (first & 7)) {
        total += (bits[first / 8] >> (first & 7)) & 1u;
        ++first;
    }
    while (end - first >= 8) {
        BYTE value = bits[first / 8];
        total += popcount[value & 15] + popcount[value >> 4];
        first += 8;
    }
    while (first < end) {
        total += (bits[first / 8] >> (first & 7)) & 1u;
        ++first;
    }
    return total;
}

static DWORD bitmap_window(HANDLE file, HANDLE cancel, BYTE *reply, LONGLONG cursor, LONGLONG limit,
    LONGLONG *start, LONGLONG *end)
{
    /* NTFS may round the requested LCN down. Size for the prefix, and trust the returned LCN. */
    LONGLONG requested = cursor & ~32767LL;
    LONGLONG span = limit - requested;
    DWORD size = bitmap_header + (DWORD)min((LONGLONG)bitmap_bytes, span / 8 + (span % 8 != 0));
    DWORD used;
    DWORD error = fs_control(file, FSCTL_GET_VOLUME_BITMAP, &requested, sizeof requested, reply, size, &used, cancel);
    if (error && error != ERROR_MORE_DATA) return error;
    if (used <= bitmap_header || used > size) return ERROR_INVALID_DATA;
    *start = fs_i64(reply);
    LONGLONG total = fs_i64(reply + sizeof(LONGLONG));
    if (*start < 0 || *start > cursor || total < limit - *start) return ERROR_INVALID_DATA;
    LONGLONG returned = (LONGLONG)(used - bitmap_header) * 8;
    if (!error && returned < limit - *start) return ERROR_INVALID_DATA;
    *end = *start + min(returned, limit - *start);
    return *end > cursor ? ERROR_SUCCESS : ERROR_INVALID_DATA;
}

static DWORD scan_groups(HANDLE file, HANDLE cancel, BYTE *reply, LONGLONG first, LONGLONG limit,
    LONGLONG width, BYTE *all_free, LONGLONG *free_counts)
{
    LONGLONG start = 0, end = 0;
    for (INT i = 0; first < limit; ++i) {
        if (fs_cancelled(cancel)) return ERROR_CANCELLED;
        LONGLONG group_end = first + min(width, limit - first);
        LONGLONG cursor = first;
        LONGLONG allocated = 0;
        while (cursor < group_end) {
            if (cursor >= end) {
                DWORD error = bitmap_window(file, cancel, reply, cursor, limit, &start, &end);
                if (error) return error;
            }
            LONGLONG stop = min(group_end, end);
            allocated += allocated_bits(reply + bitmap_header, (size_t)(cursor - start), (size_t)(stop - start));
            if (!free_counts && allocated) break;
            cursor = stop;
        }
        if (all_free) all_free[i] = allocated == 0;
        if (free_counts) free_counts[i] = group_end - first - allocated;
        first = group_end;
    }
    return ERROR_SUCCESS;
}

static DWORD read_groups(INT disk, LONGLONG disk_bytes, DWORD sector_bytes, const FS_VOLUME *v,
    LONGLONG first, LONGLONG width, INT count, BYTE *all_free, LONGLONG *free_counts, HANDLE cancel)
{
    WCHAR path[128];
    if ((!all_free && !free_counts) || count <= 0 || (free_counts && (size_t)count > SIZE_MAX / sizeof(*free_counts)))
        return ERROR_INVALID_PARAMETER;
    if (all_free) memset(all_free, 0, (size_t)count);
    if (free_counts) memset(free_counts, 0, (size_t)count * sizeof(*free_counts));
    if (!v || first < 0 || width < 1 || v->clusters <= 0) return ERROR_INVALID_PARAMETER;
    if (fs_cancelled(cancel)) return ERROR_CANCELLED;
    if (!fs_supports_bitmap(v->format)) return ERROR_NOT_SUPPORTED;
    if (!FsVolumeCurrent(disk, disk_bytes, sector_bytes, v) || !fs_device_path(v->root, path, ARRAYSIZE(path)))
        return ERROR_MEDIA_CHANGED;
    if (first >= v->clusters) return ERROR_SUCCESS;
    LONGLONG remaining = v->clusters - first;
    LONGLONG limit = width > remaining / count ? v->clusters : first + width * count;
    DWORD open_error = ERROR_SUCCESS;
    HANDLE file = CreateFileW(path, GENERIC_READ, FS_SHARE, NULL, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, NULL);
    if (file == INVALID_HANDLE_VALUE) {
        open_error = GetLastError();
        if (open_error != ERROR_ACCESS_DENIED) return open_error;
        file = CreateFileW(path, 0, FS_SHARE, NULL, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, NULL);
        if (file == INVALID_HANDLE_VALUE) return open_error;
    }
    BYTE *reply = VirtualAlloc(NULL, bitmap_header + bitmap_bytes, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    DWORD error = reply ? scan_groups(file, cancel, reply, first, limit, width, all_free, free_counts) : GetLastError();
    if (reply) VirtualFree(reply, 0, MEM_RELEASE);
    CloseHandle(file);
    if (open_error && (error == ERROR_INVALID_FUNCTION || error == ERROR_NOT_SUPPORTED || error == ERROR_ACCESS_DENIED))
        error = open_error;
    if (fs_cancelled(cancel)) error = ERROR_CANCELLED;
    else if (!error && !FsVolumeCurrent(disk, disk_bytes, sector_bytes, v)) error = ERROR_MEDIA_CHANGED;
    if (error && all_free) memset(all_free, 0, (size_t)count);
    if (error && free_counts) memset(free_counts, 0, (size_t)count * sizeof(*free_counts));
    return error;
}

DWORD __cdecl FsReadFreeGroups(INT disk, LONGLONG disk_bytes, DWORD sector_bytes, const FS_VOLUME *v,
    LONGLONG first, LONGLONG width, INT count, BYTE *all_free, HANDLE cancel)
{
    return read_groups(disk, disk_bytes, sector_bytes, v, first, width, count, all_free, NULL, cancel);
}

DWORD __cdecl FsCountFreeClusters(INT disk, LONGLONG disk_bytes, DWORD sector_bytes, const FS_VOLUME *v,
    LONGLONG first, LONGLONG width, INT count, LONGLONG *free_counts, HANDLE cancel)
{
    return read_groups(disk, disk_bytes, sector_bytes, v, first, width, count, NULL, free_counts, cancel);
}
