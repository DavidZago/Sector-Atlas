#include <assert.h>
#include <stdio.h>
#include "../../src/native/filesystem/tracked_file.h"
#include <winioctl.h>
#include <aclapi.h>
#pragma comment(lib, "advapi32.lib")

static unsigned exes, dlls, links, locked, empty_files, aliases, cancel_after;
static HANDLE stop_event;
static LONGLONG first_exe_cluster, first_link_cluster;
static unsigned files_with_sizes, offline_with_size, incomplete_dirs;
static LONGLONG logical_bytes;
static DWORD size_file_error;
static LONGLONG size_file_bytes;
static BOOL size_file_mapped;

static INT __cdecl check_size(const WCHAR *name, const FS_TRACKED_FILE *map, DWORD error,
    DWORD attributes, LONGLONG file_bytes)
{
    if (attributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) {
        assert(file_bytes == -1 && !map);
        if (!wcscmp(name, L"restricted")) {
            assert(error == ERROR_ACCESS_DENIED);
            ++incomplete_dirs;
        }
    } else {
        assert(file_bytes >= 0);
        if (!wcscmp(name, L"size-only.bin")) {
            size_file_mapped = map != NULL;
            size_file_error = error;
            size_file_bytes = file_bytes;
            ++offline_with_size;
        } else {
            assert(!error && map && map->file_bytes == file_bytes);
        }
        ++files_with_sizes;
        logical_bytes += file_bytes;
    }
    return 1;
}

static INT __cdecl check_file(const WCHAR *name, const FS_TRACKED_FILE *map, DWORD error, DWORD attr)
{
    assert(name && *name && !wcschr(name, L':'));
    if (!wcscmp(name, L"entry.exe") || !wcscmp(name, L"also.bin") || !wcscmp(name, L"bin\\core.dll")) {
        BOOL dll = !wcscmp(name, L"bin\\core.dll");
        assert(!error && map && map->clusters.count && map->sectors.count && !map->sector_status);
        assert(map->file_bytes == (dll ? 16385 : 8201) && map->sector_bytes != 0);
        LONGLONG sectors = 0;
        for (DWORD i = 0; i < map->sectors.count; i++) sectors += map->sectors.runs[i].count;
        assert(sectors == 1 + (map->file_bytes - 1) / map->sector_bytes);
        if (dll) ++dlls;
        else if (!wcscmp(name, L"entry.exe")) { ++exes; first_exe_cluster = map->clusters.runs[0].start; }
        else { ++aliases; first_link_cluster = map->clusters.runs[0].start; }
    } else if (!wcscmp(name, L"bin\\junction") || !wcscmp(name, L"file-link.dll")) {
        assert(!map && error == ERROR_REPARSE_POINT_ENCOUNTERED && (attr & FILE_ATTRIBUTE_REPARSE_POINT));
        ++links;
    } else if (!wcscmp(name, L"restricted")) {
        assert(!map && error == ERROR_ACCESS_DENIED);
        ++locked;
    } else {
        assert(!wcsncmp(name, L"small-", 6) && !error && map && !map->file_bytes && !map->clusters.count);
        ++empty_files;
    }
    if (stop_event) assert(SetEvent(stop_event));
    return !cancel_after;
}

static void create_file(const WCHAR *name, DWORD bytes)
{
    BYTE data[16385] = {1};
    assert(bytes <= sizeof data);
    HANDLE file = CreateFileW(name, GENERIC_WRITE, 0, NULL, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, NULL);
    assert(file != INVALID_HANDLE_VALUE);
    DWORD written;
    assert(WriteFile(file, data, bytes, &written, NULL) && written == bytes);
    assert(CloseHandle(file));
}

static void create_junction(const WCHAR *name, const WCHAR *target)
{
    struct {
        DWORD tag;
        USHORT bytes, reserved, offset, length, print_offset, print_length;
        WCHAR path[1024];
    } point = {0};
    assert(CreateDirectoryW(name, NULL));
    HANDLE dir = CreateFileW(name, GENERIC_WRITE, 0, NULL, OPEN_EXISTING,
        FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS, NULL);
    assert(dir != INVALID_HANDLE_VALUE);
    point.tag = IO_REPARSE_TAG_MOUNT_POINT;
    assert(swprintf_s(point.path, ARRAYSIZE(point.path), L"\\??\\%ls", target) > 0);
    point.length = (USHORT)(wcslen(point.path) * sizeof(WCHAR));
    point.print_offset = point.length + sizeof(WCHAR);
    point.bytes = 8 + point.print_offset + sizeof(WCHAR);
    DWORD used;
    assert(DeviceIoControl(dir, FSCTL_SET_REPARSE_POINT, &point, 8 + point.bytes, NULL, 0, &used, NULL));
    assert(CloseHandle(dir));
}

int wmain(void)
{
    WCHAR root[1024], outside[1024], name[128], path[1200], format[32];
    assert(GetFullPathNameW(L"install-fixture", ARRAYSIZE(root), root, NULL) > 0);
    assert(GetFullPathNameW(L"outside-fixture", ARRAYSIZE(outside), outside, NULL) > 0);
    WCHAR drive[] = {root[0], L':', L'\\', 0};
    assert(GetVolumeInformationW(drive, NULL, 0, NULL, NULL, NULL, format, ARRAYSIZE(format)));
    if (_wcsicmp(format, L"NTFS")) { puts("Install-folder fixture requires a local NTFS workspace."); return 0; }
    assert(CreateDirectoryW(root, NULL));
    assert(CreateDirectoryW(outside, NULL));
    assert(CreateDirectoryW(L"install-fixture\\bin", NULL));
    assert(CreateDirectoryW(L"outside-fixture\\empty", NULL));
    create_file(L"install-fixture\\entry.exe", 8201);
    create_file(L"install-fixture\\bin\\core.dll", 16385);
    create_file(L"outside-fixture\\never-visit.exe", 15000);
    assert(CreateHardLinkW(L"install-fixture\\also.bin", L"install-fixture\\entry.exe", NULL));
    create_junction(L"install-fixture\\bin\\junction", outside);
    BOOL sym = CreateSymbolicLinkW(L"install-fixture\\file-link.dll", L"..\\outside-fixture\\never-visit.exe",
        SYMBOLIC_LINK_FLAG_ALLOW_UNPRIVILEGED_CREATE);
    if (!sym) assert(GetLastError() == ERROR_PRIVILEGE_NOT_HELD || GetLastError() == ERROR_INVALID_PARAMETER);
    for (int i = 0; i < 125; ++i) {
        assert(swprintf_s(name, ARRAYSIZE(name), L"install-fixture\\small-%d", i) > 0);
        create_file(name, 0);
    }
    assert(CreateDirectoryW(L"install-fixture\\restricted", NULL));
    HANDLE restricted = CreateFileW(L"install-fixture\\restricted", READ_CONTROL | WRITE_DAC, FS_SHARE,
        NULL, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, NULL);
    assert(restricted != INVALID_HANDLE_VALUE);
    PACL old_dacl = NULL;
    PSECURITY_DESCRIPTOR previous = NULL;
    ACL empty_dacl;
    assert(GetSecurityInfo(restricted, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION, NULL, NULL, &old_dacl, NULL, &previous) == 0);
    assert(InitializeAcl(&empty_dacl, sizeof empty_dacl, ACL_REVISION));
    assert(SetSecurityInfo(restricted, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION | PROTECTED_DACL_SECURITY_INFORMATION,
        NULL, NULL, &empty_dacl, NULL) == 0);
    FS_TRACKED_FILE folder;
    DWORD error = FsScanInstallFolder(root, NULL, check_file, &folder);
    if (error) fprintf(stderr, "Folder scan returned Win32 error %lu.\n", error);
    assert(!error && folder.volume.clusters && !folder.clusters.runs && !folder.sectors.runs);
    assert(exes == 1 && dlls == 1 && aliases == 1 && links == 1 + (unsigned)(sym != 0) && locked == 1 && empty_files == 125);
    assert(first_link_cluster == first_exe_cluster);
    FsFreeTrackedFile(&folder);

    const WCHAR *size_path = L"install-fixture\\size-only.bin";
    create_file(size_path, 4097);
    DWORD size_attributes = GetFileAttributesW(size_path);
    assert(size_attributes != INVALID_FILE_ATTRIBUTES);
    assert(SetFileAttributesW(size_path, size_attributes | FILE_ATTRIBUTE_OFFLINE));
    assert(!FsScanInstallFolderWithSizes(root, NULL, check_size, &folder));
    FsFreeTrackedFile(&folder);
    assert(SetFileAttributesW(size_path, size_attributes) && DeleteFileW(size_path));
    assert(swprintf_s(path, ARRAYSIZE(path), L"%ls\\bin\\junction\\empty", root) > 0);
    assert(FsScanInstallFolder(path, NULL, check_file, &folder) == ERROR_REPARSE_POINT_ENCOUNTERED);
    assert(!folder.volume.clusters);
    assert(swprintf_s(path, ARRAYSIZE(path), L"%ls\\empty", outside) > 0);
    assert(!FsScanInstallFolder(path, NULL, check_file, &folder) && folder.volume.clusters);
    assert(FsScanInstallFolder(L"\\\\outside.invalid\\share\\dir", NULL, check_file, &folder) == ERROR_NOT_SUPPORTED);
    cancel_after = 1;
    assert(FsScanInstallFolder(root, NULL, check_file, &folder) == ERROR_CANCELLED && !folder.volume.clusters);
    cancel_after = 0;
    stop_event = CreateEventW(NULL, TRUE, FALSE, NULL);
    assert(stop_event);
    assert(FsScanInstallFolder(root, stop_event, check_file, &folder) == ERROR_CANCELLED && !folder.volume.clusters);
    assert(FsScanInstallFolder(root, stop_event, check_file, &folder) == ERROR_CANCELLED);
    assert(CloseHandle(stop_event));
    assert(SetSecurityInfo(restricted, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION, NULL, NULL, old_dacl, NULL) == 0);
    LocalFree(previous);
    assert(CloseHandle(restricted));
    if (sym) assert(DeleteFileW(L"install-fixture\\file-link.dll"));
    assert(RemoveDirectoryW(L"install-fixture\\bin\\junction"));
    assert(DeleteFileW(L"install-fixture\\bin\\core.dll"));
    assert(RemoveDirectoryW(L"install-fixture\\bin"));
    assert(DeleteFileW(L"install-fixture\\also.bin"));
    assert(DeleteFileW(L"install-fixture\\entry.exe"));
    assert(RemoveDirectoryW(L"install-fixture\\restricted"));
    for (int i = 0; i < 125; ++i) {
        assert(swprintf_s(name, ARRAYSIZE(name), L"install-fixture\\small-%d", i) > 0);
        assert(DeleteFileW(name));
    }
    assert(RemoveDirectoryW(root));
    assert(DeleteFileW(L"outside-fixture\\never-visit.exe"));
    assert(RemoveDirectoryW(L"outside-fixture\\empty"));
    assert(RemoveDirectoryW(outside));
    if (size_file_mapped || size_file_error != ERROR_FILE_OFFLINE || size_file_bytes != 4097)
        fprintf(stderr, "Size-only fixture: map=%d, error=%lu, bytes=%lld.\n", size_file_mapped, size_file_error, size_file_bytes);
    assert(!size_file_mapped && size_file_error == ERROR_FILE_OFFLINE && size_file_bytes == 4097);
    assert(files_with_sizes == 129 && logical_bytes == 8201 * 2 + 16385 + 4097 &&
        offline_with_size == 1 && incomplete_dirs == 1);
    puts("PASS  Folder enumeration returns logical file sizes even when an offline file cannot be mapped. "
        "Links and unreadable directories do not contribute a file length.");
    printf("PASS  Install-folder scan mapped the EXE, nested DLL and hard link; enumerated 125 resident files; "
        "reported a denied folder; excluded junctions in descendants and chosen paths; and honored cancellation. "
        "File symlink fixture: %s.\n", sym ? "passed" : "unavailable to this account");
    return 0;
}
