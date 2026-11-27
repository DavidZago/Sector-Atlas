#include "tracked_file.h"
#include <winternl.h>
#include <stddef.h>
#include <wctype.h>

#pragma comment(lib, "ntdll.lib")

/* Open exactly one name against its already-open parent. No path prefix is
   re-resolved between checking a directory and opening one of its children. */
static DWORD open_child(HANDLE parent, const WCHAR *name, size_t n, BOOL directory, BOOL list,
    BOOL user_path, HANDLE *handle)
{
    if (!n || n > USHRT_MAX / sizeof(WCHAR) || wmemchr(name, L'\\', n) || wmemchr(name, L'/', n) ||
        wmemchr(name, L':', n) || wmemchr(name, 0, n) ||
        (n <= 2 && name[0] == L'.' && (n == 1 || name[1] == L'.'))) return ERROR_INVALID_NAME;
    UNICODE_STRING component;
    component.Buffer = (PWSTR)name;
    component.Length = component.MaximumLength = (USHORT)(n * sizeof(WCHAR));
    OBJECT_ATTRIBUTES object;
    InitializeObjectAttributes(&object, &component, OBJ_DONT_REPARSE | (user_path ? OBJ_CASE_INSENSITIVE : 0), parent, NULL);
    IO_STATUS_BLOCK io;
    DWORD access = FILE_READ_ATTRIBUTES, options = FILE_OPEN_REPARSE_POINT;
    if (directory) {
        access |= FILE_TRAVERSE | SYNCHRONIZE;
        if (list) access |= FILE_LIST_DIRECTORY;
        options |= FILE_DIRECTORY_FILE | FILE_SYNCHRONOUS_IO_NONALERT;
    } else options |= FILE_NON_DIRECTORY_FILE | FILE_OPEN_NO_RECALL;
    NTSTATUS status = NtOpenFile(handle, access, &object, &io,
        directory ? FILE_SHARE_READ | FILE_SHARE_WRITE : FILE_SHARE_READ, options);
    return status < 0 ? RtlNtStatusToDosError(status) : ERROR_SUCCESS;
}

static DWORD excluded_attributes(DWORD attributes)
{
    if (attributes & FILE_ATTRIBUTE_REPARSE_POINT) return ERROR_REPARSE_POINT_ENCOUNTERED;
    if (attributes & (FILE_ATTRIBUTE_OFFLINE | FILE_ATTRIBUTE_RECALL_ON_OPEN | FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS))
        return ERROR_FILE_OFFLINE;
    if (attributes & FILE_ATTRIBUTE_DEVICE) return ERROR_NOT_SUPPORTED;
    return ERROR_SUCCESS;
}

/* The entry point accepts local drive paths and local volume GUID paths.
   Start at the actual volume root, never a UNC path or a substituted directory. */
static DWORD split_root(const WCHAR *path, WCHAR volume[128], const WCHAR **rest)
{
    if (!path || wcsnlen_s(path, 32768) >= 32768) return ERROR_INVALID_NAME;
    if (!_wcsnicmp(path, L"\\\\?\\Volume{", 11)) {
        if (wcslen(path) < 49 || path[47] != L'}' || path[48] != L'\\') return ERROR_INVALID_NAME;
        for (int i = 0; i < 36; ++i) {
            WCHAR ch = path[11 + i];
            if (i == 8 || i == 13 || i == 18 || i == 23) {
                if (ch != L'-') return ERROR_INVALID_NAME;
            } else if (!iswxdigit(ch)) return ERROR_INVALID_NAME;
        }
        wmemcpy(volume, path, 49);
        volume[49] = 0;
        *rest = path + 49;
        return ERROR_SUCCESS;
    }
    if (!wcsncmp(path, L"\\\\?\\", 4)) path += 4;
    if (!((path[0] >= L'A' && path[0] <= L'Z') || (path[0] >= L'a' && path[0] <= L'z')) ||
        path[1] != L':' || path[2] != L'\\') return ERROR_NOT_SUPPORTED;
    WCHAR drive[] = {path[0], L':', 0}, mount[] = {path[0], L':', L'\\', 0}, device[1024];
    if (!QueryDosDeviceW(drive, device, ARRAYSIZE(device))) return GetLastError();
    if (_wcsnicmp(device, L"\\Device\\", 8)) return ERROR_NOT_SUPPORTED;
    UINT kind = GetDriveTypeW(mount);
    if (kind != DRIVE_FIXED && kind != DRIVE_REMOVABLE && kind != DRIVE_RAMDISK && kind != DRIVE_CDROM)
        return ERROR_NOT_SUPPORTED;
    if (!GetVolumeNameForVolumeMountPointW(mount, volume, 128)) return GetLastError();
    *rest = path + 3;
    return ERROR_SUCCESS;
}

static DWORD open_folder(const WCHAR *path, HANDLE cancel, FS_TRACKED_FILE *folder,
    HANDLE *directory, BY_HANDLE_FILE_INFORMATION *identity)
{
    WCHAR volume[128], format[32];
    const WCHAR *component = NULL;
    DWORD error = split_root(path, volume, &component);
    if (error) return error;
    if (!GetVolumeInformationW(volume, NULL, 0, NULL, NULL, NULL, format, ARRAYSIZE(format))) return GetLastError();
    if (_wcsicmp(format, L"NTFS")) return ERROR_NOT_SUPPORTED;
    error = fs_resolve_volume(volume, &folder->volume, &folder->disk_number, &folder->disk_bytes, &folder->sector_bytes);
    if (error) return error;
    HANDLE current = CreateFileW(volume, FILE_READ_ATTRIBUTES | FILE_TRAVERSE | (*component ? 0 : FILE_LIST_DIRECTORY),
        FILE_SHARE_READ | FILE_SHARE_WRITE, NULL, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS |
        FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_OPEN_NO_RECALL, NULL);
    if (current == INVALID_HANDLE_VALUE) return GetLastError();
    while (*component && !error) {
        if (fs_cancelled(cancel)) { error = ERROR_CANCELLED; break; }
        const WCHAR *end = wcschr(component, L'\\');
        if (!end) end = component + wcslen(component);
        const WCHAR *next = *end ? end + 1 : end;
        HANDLE child;
        error = open_child(current, component, (size_t)(end - component), TRUE, !*next, TRUE, &child);
        if (error) break;
        CloseHandle(current);
        current = child;
        if (!GetFileInformationByHandle(current, identity)) error = GetLastError();
        else error = excluded_attributes(identity->dwFileAttributes);
        component = next;
    }
    if (!error && !GetFileInformationByHandle(current, identity)) error = GetLastError();
    if (!error && (identity->dwVolumeSerialNumber != (DWORD)folder->volume.serial ||
        _wcsicmp(folder->volume.format, L"NTFS"))) error = ERROR_MEDIA_CHANGED;
    if (error) CloseHandle(current);
    else *directory = current;
    return error;
}

/* The traversal stack holds handles and enumeration cursors, not absolute
   paths. A path buffer is used only to label rows for the UI. */
typedef struct DIR_FRAME {
    struct DIR_FRAME *parent;
    HANDLE directory;
    ULONGLONG id;
    size_t prefix;
    FILE_ID_BOTH_DIR_INFO *next;
    ULONGLONG page[1024];
} DIR_FRAME;

typedef struct {
    FS_TRACKED_FILE *folder;
    FS_FOLDER_VISITOR visit;
    FS_FOLDER_SIZE_VISITOR visit_with_size;
    HANDLE cancel;
    DIR_FRAME *top;
    WCHAR *relative;
    size_t capacity;
    DWORD serial;
} SCAN;

static DWORD report_entry(SCAN *scan, const FS_TRACKED_FILE *file, DWORD error, DWORD attr, LONGLONG bytes)
{
    INT keep = scan->visit_with_size ? scan->visit_with_size(scan->relative, file, error, attr, bytes) :
        scan->visit(scan->relative, file, error, attr);
    return keep ? ERROR_SUCCESS : ERROR_CANCELLED;
}

static DWORD push_dir(SCAN *scan, HANDLE handle, ULONGLONG id, size_t prefix)
{
    for (DIR_FRAME *p = scan->top; p; p = p->parent)
        if (p->id == id) return ERROR_CIRCULAR_DEPENDENCY;
    DIR_FRAME *frame = calloc(1, sizeof *frame);
    if (!frame) return ERROR_OUTOFMEMORY;
    frame->parent = scan->top;
    frame->directory = handle;
    frame->id = id;
    frame->prefix = prefix;
    scan->top = frame;
    return ERROR_SUCCESS;
}

static void pop_dir(SCAN *scan)
{
    DIR_FRAME *frame = scan->top;
    scan->top = frame->parent;
    CloseHandle(frame->directory);
    free(frame);
}

static DWORD next_entry(DIR_FRAME *frame, FILE_ID_BOTH_DIR_INFO **entry)
{
    if (!frame->next) {
        if (!GetFileInformationByHandleEx(frame->directory, FileIdBothDirectoryInfo, frame->page, sizeof frame->page))
            return GetLastError();
        frame->next = (FILE_ID_BOTH_DIR_INFO *)frame->page;
    }
    FILE_ID_BOTH_DIR_INFO *item = frame->next;
    size_t left = sizeof frame->page - (size_t)((BYTE *)item - (BYTE *)frame->page);
    size_t header = offsetof(FILE_ID_BOTH_DIR_INFO, FileName);
    if (left < header || !item->FileNameLength || item->FileNameLength % sizeof(WCHAR) ||
        item->FileNameLength > left - header) return ERROR_INVALID_DATA;
    if (item->NextEntryOffset && (item->NextEntryOffset < header + item->FileNameLength ||
        item->NextEntryOffset >= left || item->NextEntryOffset % 8)) return ERROR_INVALID_DATA;
    frame->next = item->NextEntryOffset ? (FILE_ID_BOTH_DIR_INFO *)((BYTE *)item + item->NextEntryOffset) : NULL;
    *entry = item;
    return ERROR_SUCCESS;
}

static DWORD set_relative(SCAN *scan, const WCHAR *name, size_t n, size_t *length)
{
    size_t base = scan->top->prefix;
    if (base > SIZE_MAX / sizeof(WCHAR) - n - 2) return ERROR_OUTOFMEMORY;
    *length = base + (base != 0) + n;
    if (*length >= scan->capacity) {
        size_t capacity = *length + 1;
        WCHAR *grown = realloc(scan->relative, capacity * sizeof(WCHAR));
        if (!grown) return ERROR_OUTOFMEMORY;
        scan->relative = grown;
        scan->capacity = capacity;
    }
    if (base) scan->relative[base++] = L'\\';
    wmemcpy(scan->relative + base, name, n);
    scan->relative[*length] = 0;
    return ERROR_SUCCESS;
}

static DWORD inspect_entry(SCAN *scan, const FILE_ID_BOTH_DIR_INFO *entry)
{
    size_t n = entry->FileNameLength / sizeof(WCHAR);
    const WCHAR *name = entry->FileName;
    if ((n == 1 && name[0] == L'.') || (n == 2 && name[0] == L'.' && name[1] == L'.')) return ERROR_SUCCESS;
    size_t length;
    DWORD error = set_relative(scan, name, n, &length);
    if (error) return error;
    DWORD attr = entry->FileAttributes;
    BOOL directory = (attr & FILE_ATTRIBUTE_DIRECTORY) != 0;
    error = excluded_attributes(attr);
    HANDLE handle = NULL;
    FS_TRACKED_FILE mapping = {0};
    if (!error) {
        HANDLE opened;
        error = open_child(scan->top->directory, name, n, directory, directory, FALSE, &opened);
        if (!error) handle = opened;
    }
    if (!error) {
        BY_HANDLE_FILE_INFORMATION info;
        if (!GetFileInformationByHandle(handle, &info)) error = GetLastError();
        else {
            ULONGLONG id = ((ULONGLONG)info.nFileIndexHigh << 32) | info.nFileIndexLow;
            attr = info.dwFileAttributes;
            error = excluded_attributes(attr);
            if (!error && info.dwVolumeSerialNumber != scan->serial) error = ERROR_NOT_SAME_DEVICE;
            if (!error && (id != (ULONGLONG)entry->FileId.QuadPart ||
                directory != ((attr & FILE_ATTRIBUTE_DIRECTORY) != 0))) error = ERROR_RETRY;
            if (!error && directory) {
                error = push_dir(scan, handle, id, length);
                if (!error) return ERROR_SUCCESS; /* The new frame owns handle. */
            }
        }
    }
    if (!error) error = fs_capture_file(handle, scan->cancel, scan->folder, &mapping);
    if (handle) CloseHandle(handle);
    BOOL fatal = error == ERROR_CANCELLED || error == ERROR_OUTOFMEMORY || error == ERROR_NOT_ENOUGH_MEMORY;
    if (!fatal) {
        /* Enumeration includes EOF even for a regular file whose extents we cannot open. */
        LONGLONG bytes = mapping.file_bytes;
        if (error) {
            bytes = entry->EndOfFile.QuadPart;
            if ((attr & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_DEVICE | FILE_ATTRIBUTE_REPARSE_POINT)) ||
                    error == ERROR_RETRY || error == ERROR_NOT_SAME_DEVICE || error == ERROR_MEDIA_CHANGED ||
                    error == ERROR_FILE_NOT_FOUND || error == ERROR_PATH_NOT_FOUND)
                bytes = -1;
        }
        error = report_entry(scan, error ? NULL : &mapping, error, attr, bytes);
    }
    FsFreeTrackedFile(&mapping);
    return error;
}

static DWORD scan_folder(const WCHAR *path, HANDLE cancel, FS_FOLDER_VISITOR visit,
    FS_FOLDER_SIZE_VISITOR visit_with_size, FS_TRACKED_FILE *folder)
{
    if (!folder) return ERROR_INVALID_PARAMETER;
    ZeroMemory(folder, sizeof *folder);
    if (!path || (!visit && !visit_with_size)) return ERROR_INVALID_PARAMETER;
    if (fs_cancelled(cancel)) return ERROR_CANCELLED;
    SCAN scan = {0};
    scan.folder = folder;
    scan.cancel = cancel;
    scan.visit = visit;
    scan.visit_with_size = visit_with_size;
    HANDLE root;
    BY_HANDLE_FILE_INFORMATION identity;
    DWORD error = open_folder(path, cancel, folder, &root, &identity);
    if (!error) {
        scan.serial = identity.dwVolumeSerialNumber;
        error = push_dir(&scan, root, ((ULONGLONG)identity.nFileIndexHigh << 32) | identity.nFileIndexLow, 0);
        if (error) CloseHandle(root);
    }
    while (!error && scan.top) {
        if (fs_cancelled(cancel)) { error = ERROR_CANCELLED; break; }
        FILE_ID_BOTH_DIR_INFO *entry;
        error = next_entry(scan.top, &entry);
        if (!error) error = inspect_entry(&scan, entry);
        else {
            if (error == ERROR_NO_MORE_FILES) error = ERROR_SUCCESS;
            else if (scan.top->parent) {
                scan.relative[scan.top->prefix] = 0;
                error = report_entry(&scan, NULL, error, FILE_ATTRIBUTE_DIRECTORY, -1);
            }
            pop_dir(&scan);
        }
    }
    if (!error && fs_cancelled(cancel)) error = ERROR_CANCELLED;
    if (!error && !FsVolumeCurrent(folder->disk_number, folder->disk_bytes, folder->sector_bytes, &folder->volume))
        error = ERROR_MEDIA_CHANGED;
    while (scan.top) pop_dir(&scan);
    free(scan.relative);
    if (error) FsFreeTrackedFile(folder);
    return error;
}

DWORD __cdecl FsScanInstallFolder(const WCHAR *path, HANDLE cancel, FS_FOLDER_VISITOR visit, FS_TRACKED_FILE *folder)
{
    return scan_folder(path, cancel, visit, NULL, folder);
}

DWORD __cdecl FsScanInstallFolderWithSizes(const WCHAR *path, HANDLE cancel,
    FS_FOLDER_SIZE_VISITOR visit, FS_TRACKED_FILE *folder)
{
    return scan_folder(path, cancel, NULL, visit, folder);
}
