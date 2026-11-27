#include "file_data_ranges.h"
#include <winioctl.h>
#include <stddef.h>

DWORD fs_file_valid_length(HANDLE file, LONGLONG file_size, HANDLE cancel, LONGLONG *valid_bytes)
{
    /* A whole-stream VDL query returns one valid prefix and/or one invalid suffix.
       Leaving the input empty selects the filesystem's supported VDL mode. */
    const size_t header_size = offsetof(FILE_REGION_OUTPUT, Region);
    BYTE reply[offsetof(FILE_REGION_OUTPUT, Region) + 2 * sizeof(FILE_REGION_INFO)];
    DWORD used = 0;
    LONGLONG cursor = 0, prefix = 0;
    if (!valid_bytes) return ERROR_INVALID_PARAMETER;
    *valid_bytes = 0;
    if (!file || file == INVALID_HANDLE_VALUE || file_size < 0) return ERROR_INVALID_PARAMETER;
    if (fs_cancelled(cancel)) return ERROR_CANCELLED;
    if (file_size == 0) return ERROR_SUCCESS;

    DWORD error = fs_control(file, FSCTL_QUERY_FILE_REGIONS, NULL, 0, reply, sizeof reply, &used, cancel);
    if (error) return error;
    if (used < header_size) return ERROR_INVALID_DATA;
    DWORD total = fs_u32(reply + offsetof(FILE_REGION_OUTPUT, TotalRegionEntryCount));
    DWORD count = fs_u32(reply + offsetof(FILE_REGION_OUTPUT, RegionEntryCount));
    if (count == 0 || count > 2 || total != count ||
        used < header_size + count * sizeof(FILE_REGION_INFO)) return ERROR_INVALID_DATA;

    for (DWORD i = 0; i < count; ++i) {
        FILE_REGION_INFO region;
        memcpy(&region, reply + header_size + i * sizeof region, sizeof region);
        if (region.FileOffset != cursor || region.Length <= 0 || region.Length > file_size - cursor)
            return ERROR_INVALID_DATA;
        cursor += region.Length;
        if (region.Usage == 0) continue;
        if (i != 0 || (region.Usage & ~(FILE_REGION_USAGE_VALID_CACHED_DATA | FILE_REGION_USAGE_VALID_NONCACHED_DATA)))
            return ERROR_INVALID_DATA;
        prefix = cursor;
    }
    if (cursor != file_size) return ERROR_INVALID_DATA;
    *valid_bytes = prefix;
    return ERROR_SUCCESS;
}
