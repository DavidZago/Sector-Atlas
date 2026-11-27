#include "filesystem.h"
#include <winioctl.h>
#include <stddef.h>
#include <stdio.h>

BOOL fs_device_path(const WCHAR *root, WCHAR *target, size_t capacity)
{
    size_t length;
    if (!root || !(length = wcsnlen_s(root, capacity)) || length >= capacity) return FALSE;
    while (length && root[length - 1] == L'\\') --length;
    memcpy(target, root, length * sizeof(WCHAR));
    target[length] = L'\0';
    return length > 0;
}

static BOOL ntfs_info(const WCHAR *root, NTFS_VOLUME_DATA_BUFFER *data, DWORD *used)
{
    HANDLE directory = CreateFileW(root, 0, FS_SHARE, NULL, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, NULL);
    if (directory == INVALID_HANDLE_VALUE) return FALSE;
    BOOL ok = DeviceIoControl(directory, FSCTL_GET_NTFS_VOLUME_DATA, NULL, 0, data, sizeof *data, used, NULL);
    CloseHandle(directory);
    return ok && *used >= 48;
}

static BOOL ntfs_geometry(const WCHAR *root, FS_VOLUME *result, DWORD *bytes)
{
    DWORD used = 0;
    NTFS_VOLUME_DATA_BUFFER data = {0};
    if (!ntfs_info(root, &data, &used) || !data.BytesPerSector || data.BytesPerCluster % data.BytesPerSector ||
        data.BytesPerCluster / data.BytesPerSector > INT_MAX) return FALSE;
    result->serial = data.VolumeSerialNumber.QuadPart;
    result->clusters = data.TotalClusters.QuadPart;
    result->sectors_per_cluster = (INT)(data.BytesPerCluster / data.BytesPerSector);
    if (used >= 72 && data.MftStartLcn.QuadPart >= 0 && data.MftStartLcn.QuadPart < result->clusters)
        result->mft_start = data.MftStartLcn.QuadPart;
    *bytes = data.BytesPerSector;
    return TRUE;
}

static BOOL volume_space_info(const WCHAR *root, DISK_SPACE_INFORMATION *info)
{
    typedef HRESULT (WINAPI *SpaceInfo)(LPCWSTR, DISK_SPACE_INFORMATION *);
    HMODULE kernel = GetModuleHandleW(L"kernel32.dll");
    SpaceInfo get_space = NULL;
    FARPROC address = kernel ? GetProcAddress(kernel, "GetDiskSpaceInformationW") : NULL;
    memcpy(&get_space, &address, sizeof get_space);
    return get_space && get_space(root, info) == S_OK;
}

static BOOL fat_geometry(HANDLE volume, const WCHAR *device, FS_VOLUME *result, DWORD *bytes, LONGLONG *base)
{
    DISK_SPACE_INFORMATION info;
    DWORD used;
    BOOL ok;
    if (!volume_space_info(result->root, &info) ||
        info.ActualTotalAllocationUnits > LLONG_MAX || info.SectorsPerAllocationUnit > INT_MAX) return FALSE;
    ok = DeviceIoControl(volume, FSCTL_GET_RETRIEVAL_POINTER_BASE, NULL, 0, base, sizeof *base, &used, NULL);
    if (!ok || used != sizeof *base) {
        HANDLE read = CreateFileW(device, GENERIC_READ, FS_SHARE, NULL, OPEN_EXISTING, 0, NULL);
        if (read == INVALID_HANDLE_VALUE) return FALSE;
        ok = DeviceIoControl(read, FSCTL_GET_RETRIEVAL_POINTER_BASE, NULL, 0, base, sizeof *base, &used, NULL);
        CloseHandle(read);
        if (!ok || used != sizeof *base) return FALSE;
    }
    result->clusters = (LONGLONG)info.ActualTotalAllocationUnits;
    result->sectors_per_cluster = (INT)info.SectorsPerAllocationUnit;
    *bytes = info.BytesPerSector;
    return TRUE;
}

static DWORD single_extent(HANDLE volume, DISK_EXTENT *part)
{
    VOLUME_DISK_EXTENTS extents;
    DWORD used;
    if (!DeviceIoControl(volume, IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, NULL, 0, &extents, sizeof extents, &used, NULL)) {
        DWORD error = GetLastError();
        return error == ERROR_MORE_DATA ? ERROR_NOT_SUPPORTED : error;
    }
    if (used < sizeof extents || extents.NumberOfDiskExtents != 1) return ERROR_NOT_SUPPORTED;
    *part = extents.Extents[0];
    return 0;
}

typedef struct MEASURED_VOLUME {
    DISK_EXTENT part;
    struct MEASURED_VOLUME *next;
} MEASURED_VOLUME;

static DWORD add_measured_volume(FS_DISK_SPACE *disk, const DISK_EXTENT *part, ULONGLONG total,
    ULONGLONG available, ULONGLONG unit_bytes, MEASURED_VOLUME **seen)
{
    LONGLONG start = part->StartingOffset.QuadPart, length = part->ExtentLength.QuadPart;
    if (disk->disk_number < 0 || (DWORD)disk->disk_number != part->DiskNumber ||
        start < 0 || length <= 0 || length > disk->disk_bytes || start > disk->disk_bytes - length ||
        !unit_bytes || !total || available > total || total > (ULONGLONG)length / unit_bytes) return 0;
    for (const MEASURED_VOLUME *item = *seen; item; item = item->next) {
        if (item->part.DiskNumber != part->DiskNumber) continue;
        LONGLONG other = item->part.StartingOffset.QuadPart;
        if (start < other + item->part.ExtentLength.QuadPart && other < start + length) return 0;
    }
    MEASURED_VOLUME *item = malloc(sizeof *item);
    if (!item) return ERROR_OUTOFMEMORY;
    item->part = *part;
    item->next = *seen;
    *seen = item;
    disk->total_bytes += (LONGLONG)(total * unit_bytes);
    disk->free_bytes += (LONGLONG)(available * unit_bytes);
    ++disk->volume_count;
    return 0;
}

static DWORD measure_volume(const WCHAR *root, FS_DISK_SPACE *disks, INT count, MEASURED_VOLUME **seen)
{
    WCHAR device[128];
    if (!fs_device_path(root, device, ARRAYSIZE(device))) return 0;
    HANDLE handle = CreateFileW(device, 0, FS_SHARE, NULL, OPEN_EXISTING, 0, NULL);
    if (handle == INVALID_HANDLE_VALUE) return 0;
    DISK_EXTENT part;
    DWORD error = 0;
    if (!single_extent(handle, &part)) {
        for (INT i = 0; i < count; ++i) {
            FS_DISK_SPACE *disk = disks + i;
            if (disk->disk_number < 0 || (DWORD)disk->disk_number != part.DiskNumber || disk->disk_bytes <= 0) continue;
            DISK_SPACE_INFORMATION info;
            if (volume_space_info(root, &info)) {
                error = add_measured_volume(disk, &part, info.ActualTotalAllocationUnits, info.ActualAvailableAllocationUnits,
                    (ULONGLONG)info.SectorsPerAllocationUnit * info.BytesPerSector, seen);
            } else {
                NTFS_VOLUME_DATA_BUFFER data = {0};
                DWORD used;
                if (ntfs_info(root, &data, &used) && data.TotalClusters.QuadPart > 0 && data.FreeClusters.QuadPart >= 0)
                    error = add_measured_volume(disk, &part, (ULONGLONG)data.TotalClusters.QuadPart,
                        (ULONGLONG)data.FreeClusters.QuadPart, data.BytesPerCluster, seen);
            }
            break;
        }
    }
    CloseHandle(handle);
    return error;
}

/* Filesystem counters for volumes with one verifiable physical extent. Both
   APIs return underlying volume capacity and free space independent of user quotas. */
DWORD __cdecl FsQueryDiskSpace(FS_DISK_SPACE *disks, INT count)
{
    if (!disks || count <= 0) return ERROR_INVALID_PARAMETER;
    for (INT i = 0; i < count; ++i) {
        disks[i].volume_count = 0;
        disks[i].total_bytes = disks[i].free_bytes = 0;
    }
    WCHAR root[128];
    HANDLE search = FindFirstVolumeW(root, ARRAYSIZE(root));
    if (search == INVALID_HANDLE_VALUE) return GetLastError();
    MEASURED_VOLUME *seen = NULL;
    DWORD error = 0;
    do {
        error = measure_volume(root, disks, count, &seen);
        if (error) break;
    } while (FindNextVolumeW(search, root, ARRAYSIZE(root)));
    if (!error) { error = GetLastError(); if (error == ERROR_NO_MORE_FILES) error = 0; }
    FindVolumeClose(search);
    while (seen) {
        MEASURED_VOLUME *next = seen->next;
        free(seen);
        seen = next;
    }
    return error;
}

static BOOL read_volume(INT disk, LONGLONG length, DWORD sector_bytes, const WCHAR *root, FS_VOLUME *out)
{
    WCHAR device[128];
    DISK_EXTENT part;
    DWORD serial, bytes = 0;
    LONGLONG base = 0;
    BOOL ok = FALSE;
    if (disk < 0 || length < 1 || !sector_bytes || !fs_device_path(root, device, ARRAYSIZE(device))) return FALSE;
    HANDLE volume = CreateFileW(device, 0, FS_SHARE, NULL, OPEN_EXISTING, 0, NULL);
    if (volume == INVALID_HANDLE_VALUE) return FALSE;
    ZeroMemory(out, sizeof *out);
    wcscpy_s(out->root, ARRAYSIZE(out->root), root);
    out->mft_start = -1;
    if (single_extent(volume, &part)) goto done;
    if (part.DiskNumber != (DWORD)disk || part.StartingOffset.QuadPart < 0 || part.ExtentLength.QuadPart <= 0 ||
        part.StartingOffset.QuadPart > length - part.ExtentLength.QuadPart || part.StartingOffset.QuadPart % sector_bytes) goto done;
    if (!GetVolumeInformationW(root, NULL, 0, &serial, NULL, NULL, out->format, ARRAYSIZE(out->format))) goto done;
    out->serial = serial;
    if (!wcscmp(out->format, L"NTFS")) {
        if (!ntfs_geometry(root, out, &bytes)) goto done;
    } else if (!wcscmp(out->format, L"FAT") || !wcscmp(out->format, L"FAT32") || !wcscmp(out->format, L"exFAT")) {
        if (!fat_geometry(volume, device, out, &bytes, &base)) goto done;
    } else goto done;
    if (bytes != sector_bytes || out->sectors_per_cluster < 1 || out->clusters <= 0 || base < 0 ||
        base > part.ExtentLength.QuadPart / bytes || out->clusters > (part.ExtentLength.QuadPart / bytes - base) / out->sectors_per_cluster)
        goto done;
    out->first_lba = part.StartingOffset.QuadPart / bytes + base;
    ok = TRUE;
done:
    CloseHandle(volume);
    return ok;
}

/* Resolve a file's volume GUID back to the same geometry used by the map. */
DWORD fs_resolve_volume(const WCHAR *root, FS_VOLUME *volume, INT *disk, LONGLONG *disk_bytes, DWORD *sector_bytes)
{
    WCHAR device[128], physical[48];
    DISK_EXTENT part;
    DISK_GEOMETRY_EX geometry;
    DWORD used;
    if (!fs_device_path(root, device, ARRAYSIZE(device))) return ERROR_INVALID_NAME;
    HANDLE handle = CreateFileW(device, 0, FS_SHARE, NULL, OPEN_EXISTING, 0, NULL);
    if (handle == INVALID_HANDLE_VALUE) return GetLastError();
    DWORD error = single_extent(handle, &part);
    CloseHandle(handle);
    if (error) return error;
    if (part.DiskNumber > INT_MAX) return ERROR_INVALID_DATA;
    swprintf_s(physical, ARRAYSIZE(physical), L"\\\\.\\PhysicalDrive%lu", part.DiskNumber);
    handle = CreateFileW(physical, FILE_READ_ATTRIBUTES, FS_SHARE, NULL, OPEN_EXISTING, 0, NULL);
    if (handle == INVALID_HANDLE_VALUE) return GetLastError();
    if (!DeviceIoControl(handle, IOCTL_DISK_GET_DRIVE_GEOMETRY_EX, NULL, 0, &geometry, sizeof geometry, &used, NULL))
        error = GetLastError();
    CloseHandle(handle);
    if (error) return error;
    if (used < offsetof(DISK_GEOMETRY_EX, Data) || !geometry.Geometry.BytesPerSector ||
        geometry.DiskSize.QuadPart <= 0 || geometry.DiskSize.QuadPart % geometry.Geometry.BytesPerSector) return ERROR_INVALID_DATA;
    *disk = (INT)part.DiskNumber;
    *disk_bytes = geometry.DiskSize.QuadPart;
    *sector_bytes = geometry.Geometry.BytesPerSector;
    return read_volume(*disk, *disk_bytes, *sector_bytes, root, volume) ? 0 : ERROR_NOT_SUPPORTED;
}

/* Prefer a drive letter to a mounted directory; the GUID still identifies the device. */
static DWORD report_volume(const FS_VOLUME *volume, FS_VOLUME_CALLBACK add)
{
    WCHAR device[128], local[256];
    WCHAR *paths = local, *p, *display = device;
    DWORD need;
    BOOL ok = GetVolumePathNamesForVolumeNameW(volume->root, local, ARRAYSIZE(local), &need);
    DWORD error = ok ? ERROR_SUCCESS : GetLastError();
    fs_device_path(volume->root, device, ARRAYSIZE(device));
    if (error == ERROR_MORE_DATA && need > ARRAYSIZE(local)) {
        paths = calloc(need, sizeof(WCHAR));
        if (!paths) return ERROR_OUTOFMEMORY;
        ok = GetVolumePathNamesForVolumeNameW(volume->root, paths, need, &need);
    }
    if (ok && *paths) {
        size_t n;
        display = paths;
        for (p = paths; *p; p += wcslen(p) + 1)
            if (wcslen(p) == 3 && p[1] == L':') { display = p; break; }
        n = wcslen(display);
        while (n && display[n - 1] == L'\\') display[--n] = L'\0';
    }
    ok = add(volume, display);
    if (paths != local) free(paths);
    return ok ? ERROR_SUCCESS : ERROR_CANCELLED;
}

DWORD __cdecl FsEnumerateVolumes(INT disk, LONGLONG disk_bytes, DWORD sector_bytes, FS_VOLUME_CALLBACK add)
{
    WCHAR path[128];
    FS_VOLUME volume;
    DWORD error = 0;
    if (!add || !sector_bytes || disk_bytes <= 0) return ERROR_INVALID_PARAMETER;
    HANDLE search = FindFirstVolumeW(path, ARRAYSIZE(path));
    if (search == INVALID_HANDLE_VALUE) return GetLastError();
    do {
        if (read_volume(disk, disk_bytes, sector_bytes, path, &volume)) {
            error = report_volume(&volume, add);
            if (error) break;
        }
    } while (FindNextVolumeW(search, path, ARRAYSIZE(path)));
    if (!error) { error = GetLastError(); if (error == ERROR_NO_MORE_FILES) error = 0; }
    FindVolumeClose(search);
    return error;
}

BOOL __cdecl FsVolumeCurrent(INT disk, LONGLONG disk_bytes, DWORD sector_bytes, const FS_VOLUME *expected)
{
    FS_VOLUME now;
    return expected && read_volume(disk, disk_bytes, sector_bytes, expected->root, &now) &&
        now.serial == expected->serial && now.first_lba == expected->first_lba && now.clusters == expected->clusters &&
        now.sectors_per_cluster == expected->sectors_per_cluster && now.mft_start == expected->mft_start &&
        !wcscmp(now.format, expected->format);
}
