#include "file_index.h"
#include <winioctl.h>

typedef struct {
    LONGLONG start, end, max_end;
    const WCHAR *name;
} INDEX_RUN;

typedef struct { WCHAR **items; size_t count, capacity; } STRINGS;
typedef struct { ULONGLONG *slots; size_t count, capacity; } DIRECTORY_IDS;
struct FS_FILE_INDEX {
    INDEX_RUN *runs;
    size_t count, capacity;
    STRINGS paths;
    LONGLONG clusters;
};

typedef struct {
    FS_FILE_INDEX *index;
    STRINGS folders;
    DIRECTORY_IDS visited;
    HANDLE cancel;
    DWORD serial;
    BOOL ntfs;
    BYTE buffer[16384];
} WALK;

static void *reserve_array(void *old, size_t *capacity, size_t element_size)
{
    size_t next = *capacity ? *capacity * 2 : 64;
    void *items;
    if (next <= *capacity || next > SIZE_MAX / element_size) return NULL;
    items = realloc(old, next * element_size);
    if (items) *capacity = next;
    return items;
}

static BOOL push_string(STRINGS *strings, WCHAR *owned)
{
    if (strings->count == strings->capacity) {
        WCHAR **items = reserve_array(strings->items, &strings->capacity, sizeof(*items));
        if (!items) return FALSE;
        strings->items = items;
    }
    strings->items[strings->count++] = owned;
    return TRUE;
}

static void free_strings(STRINGS *strings)
{
    while (strings->count) free(strings->items[--strings->count]);
    free(strings->items);
}

static WCHAR *join_name(const WCHAR *base, const WCHAR *tail, BOOL path_separator)
{
    size_t a = wcslen(base), b = wcslen(tail);
    BOOL separator = path_separator && a && base[a - 1] != L'\\';
    WCHAR *result;
    if (b > SIZE_MAX / sizeof(WCHAR) - 2 || a > SIZE_MAX / sizeof(WCHAR) - b - 2) return NULL;
    result = malloc((a + b + 2) * sizeof(WCHAR));
    if (!result) return NULL;
    memcpy(result, base, a * sizeof(WCHAR));
    if (separator) result[a++] = L'\\';
    memcpy(result + a, tail, (b + 1) * sizeof(WCHAR));
    return result;
}

static size_t directory_slot(const ULONGLONG *slots, size_t capacity, ULONGLONG id)
{
    ULONGLONG hash = (id ^ (id >> 33)) * 0xff51afd7ed558ccdULL;
    size_t slot = (size_t)(hash ^ (hash >> 32)) & (capacity - 1);
    while (slots[slot] && slots[slot] != id) slot = (slot + 1) & (capacity - 1);
    return slot;
}

static DWORD visit_directory(DIRECTORY_IDS *set, ULONGLONG id, BOOL *fresh)
{
    size_t slot;
    *fresh = TRUE;
    if (!id) return ERROR_SUCCESS; /* Some filesystems omit file IDs. */
    if (set->count >= set->capacity / 2) {
        size_t i, capacity = set->capacity ? set->capacity * 2 : 128;
        ULONGLONG *slots;
        if (capacity <= set->capacity || capacity > SIZE_MAX / sizeof(*slots)) return ERROR_OUTOFMEMORY;
        slots = calloc(capacity, sizeof(*slots));
        if (!slots) return ERROR_OUTOFMEMORY;
        for (i = 0; i < set->capacity; i++) {
            ULONGLONG previous = set->slots[i];
            if (previous) slots[directory_slot(slots, capacity, previous)] = previous;
        }
        free(set->slots);
        set->slots = slots;
        set->capacity = capacity;
    }
    slot = directory_slot(set->slots, set->capacity, id);
    *fresh = set->slots[slot] == 0;
    if (*fresh) { set->slots[slot] = id; set->count++; }
    return ERROR_SUCCESS;
}

static HANDLE open_metadata(const WCHAR *path)
{
    return CreateFileW(path, 0, FS_SHARE, NULL, OPEN_EXISTING,
        FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS, NULL);
}

static DWORD add_run(FS_FILE_INDEX *index, LONGLONG start, LONGLONG end)
{
    INDEX_RUN *run;
    if (index->count == index->capacity) {
        INDEX_RUN *items = reserve_array(index->runs, &index->capacity, sizeof(*items));
        if (!items) return ERROR_OUTOFMEMORY;
        index->runs = items;
    }
    run = &index->runs[index->count++];
    run->start = start;
    run->end = end;
    return ERROR_SUCCESS;
}

static DWORD index_handle(WALK *walk, HANDLE file, const WCHAR *name)
{
    FS_FILE_INDEX *index = walk->index;
    size_t before = index->count, i;
    LONGLONG vcn = 0;
    WCHAR *stored;
    for (;;) {
        DWORD used = 0, n, j, error;
        BOOL ok;
        if (fs_cancelled(walk->cancel)) return ERROR_CANCELLED;
        ok = DeviceIoControl(file, FSCTL_GET_RETRIEVAL_POINTERS, &vcn, sizeof(vcn),
                             walk->buffer, sizeof(walk->buffer), &used, NULL);
        error = ok ? ERROR_SUCCESS : GetLastError();
        if (error == ERROR_HANDLE_EOF) break;
        if ((!ok && error != ERROR_MORE_DATA) || used < 16 || used > sizeof(walk->buffer) ||
            fs_i64(walk->buffer + 8) != vcn) goto unavailable;
        n = fs_u32(walk->buffer);
        if (!n || n > (used - 16) / 16) goto unavailable;
        for (j = 0; j < n; j++) {
            const BYTE *entry = walk->buffer + 16 + j * 16;
            LONGLONG next = fs_i64(entry), lcn = fs_i64(entry + 8);
            if (next <= vcn || lcn < -1) goto unavailable;
            if (lcn >= 0) {
                LONGLONG length = next - vcn;
                if (length > index->clusters - lcn) goto unavailable;
                error = add_run(index, lcn, lcn + length);
                if (error) return error;
            }
            vcn = next;
        }
        if (ok) break;
    }
    if (index->count == before) return ERROR_SUCCESS;
    stored = _wcsdup(name);
    if (!stored || !push_string(&index->paths, stored)) { free(stored); return ERROR_OUTOFMEMORY; }
    for (i = before; i < index->count; i++) index->runs[i].name = stored;
    return ERROR_SUCCESS;
unavailable:
    /* A later malformed/truncated reply invalidates this file's earlier runs. */
    index->count = before;
    return ERROR_SUCCESS;
}

static DWORD index_file(WALK *walk, const WCHAR *path, const WCHAR *name)
{
    BY_HANDLE_FILE_INFORMATION info;
    DWORD error = ERROR_SUCCESS;
    HANDLE file = open_metadata(path);
    if (file == INVALID_HANDLE_VALUE) return ERROR_SUCCESS;
    if (GetFileInformationByHandle(file, &info) && info.dwVolumeSerialNumber == walk->serial &&
        !(info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT)) error = index_handle(walk, file, name);
    CloseHandle(file);
    return error;
}

static DWORD index_streams(WALK *walk, const WCHAR *path, const WCHAR *name)
{
    WIN32_FIND_STREAM_DATA stream;
    DWORD error = ERROR_SUCCESS;
    HANDLE search;
    if (!walk->ntfs) return ERROR_SUCCESS;
    search = FindFirstStreamW(path, FindStreamInfoStandard, &stream, 0);
    if (search == INVALID_HANDLE_VALUE) return ERROR_SUCCESS;
    do {
        size_t length = wcslen(stream.cStreamName);
        WCHAR *target, *display;
        if (fs_cancelled(walk->cancel)) { error = ERROR_CANCELLED; break; }
        if (length <= 7 || stream.cStreamName[0] != L':' || _wcsicmp(stream.cStreamName + length - 6, L":$DATA")) continue;
        target = join_name(path, stream.cStreamName, FALSE);
        stream.cStreamName[length - 6] = 0;
        display = join_name(name, stream.cStreamName, FALSE);
        error = target && display ? index_file(walk, target, display) : ERROR_OUTOFMEMORY;
        free(target);
        free(display);
    } while (!error && FindNextStreamW(search, &stream));
    FindClose(search);
    return error;
}

static DWORD visit_folder(WALK *walk, const WCHAR *root, const WCHAR *label, const WCHAR *relative)
{
    BY_HANDLE_FILE_INFORMATION info;
    WIN32_FIND_DATAW entry;
    WCHAR *path = join_name(root, relative, TRUE), *name = join_name(label, relative, TRUE), *pattern = NULL;
    HANDLE directory = INVALID_HANDLE_VALUE, search = INVALID_HANDLE_VALUE;
    DWORD error = ERROR_SUCCESS;
    BOOL fresh;
    if (!path || !name) { error = ERROR_OUTOFMEMORY; goto done; }
    directory = open_metadata(path);
    if (directory == INVALID_HANDLE_VALUE || !GetFileInformationByHandle(directory, &info) ||
        info.dwVolumeSerialNumber != walk->serial ||
        (info.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) != FILE_ATTRIBUTE_DIRECTORY) goto done;
    error = visit_directory(&walk->visited, ((ULONGLONG)info.nFileIndexHigh << 32) | info.nFileIndexLow, &fresh);
    if (error || !fresh) goto done;
    error = index_handle(walk, directory, name);
    if (!error) error = index_streams(walk, path, name);
    if (error) goto done;
    pattern = join_name(path, L"*", TRUE);
    if (!pattern) { error = ERROR_OUTOFMEMORY; goto done; }
    search = FindFirstFileW(pattern, &entry);
    if (search == INVALID_HANDLE_VALUE) goto done;
    do {
        if (fs_cancelled(walk->cancel)) { error = ERROR_CANCELLED; break; }
        if ((entry.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) ||
            !wcscmp(entry.cFileName, L".") || !wcscmp(entry.cFileName, L"..")) continue;
        if (entry.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) {
            WCHAR *child = join_name(relative, entry.cFileName, TRUE);
            if (!child || !push_string(&walk->folders, child)) { free(child); error = ERROR_OUTOFMEMORY; }
        } else {
            WCHAR *child = join_name(path, entry.cFileName, TRUE), *display = join_name(name, entry.cFileName, TRUE);
            error = child && display ? index_file(walk, child, display) : ERROR_OUTOFMEMORY;
            if (!error) error = index_streams(walk, child, display);
            free(child);
            free(display);
        }
    } while (!error && FindNextFileW(search, &entry));
done:
    if (search != INVALID_HANDLE_VALUE) FindClose(search);
    if (directory != INVALID_HANDLE_VALUE) CloseHandle(directory);
    free(pattern);
    free(name);
    free(path);
    return error;
}

static int compare_start(const void *left, const void *right)
{
    const INDEX_RUN *a = left, *b = right;
    return (a->start > b->start) - (a->start < b->start);
}

static DWORD finish_runs(FS_FILE_INDEX *index, HANDLE cancel)
{
    LONGLONG max_end = 0;
    size_t i;
    if (fs_cancelled(cancel)) return ERROR_CANCELLED;
    if (!index->count) return ERROR_SUCCESS;
    qsort(index->runs, index->count, sizeof(INDEX_RUN), compare_start);
    for (i = 0; i < index->count; i++) {
        INDEX_RUN *run = &index->runs[i];
        if ((i % 4096) == 0 && fs_cancelled(cancel)) return ERROR_CANCELLED;
        if (run->end > max_end) max_end = run->end;
        run->max_end = max_end;
    }
    return ERROR_SUCCESS;
}

void __cdecl FsIndexFree(FS_FILE_INDEX *index)
{
    if (!index) return;
    free_strings(&index->paths);
    free(index->runs);
    free(index);
}

DWORD __cdecl FsIndexBuild(INT disk, LONGLONG disk_bytes, DWORD sector_bytes, const FS_VOLUME *volume,
                           const WCHAR *label, HANDLE cancel, FS_FILE_INDEX **out)
{
    WALK walk = {0};
    BY_HANDLE_FILE_INFORMATION root_info;
    HANDLE root;
    DWORD error;
    if (!out || !volume || !label) return ERROR_INVALID_PARAMETER;
    *out = NULL;
    if (fs_cancelled(cancel)) return ERROR_CANCELLED;
    if (!FsVolumeCurrent(disk, disk_bytes, sector_bytes, volume)) return ERROR_MEDIA_CHANGED;
    root = open_metadata(volume->root);
    if (root == INVALID_HANDLE_VALUE) return GetLastError();
    error = GetFileInformationByHandle(root, &root_info) ? ERROR_SUCCESS : GetLastError();
    CloseHandle(root);
    if (error) return error;
    walk.index = calloc(1, sizeof(*walk.index));
    if (!walk.index) return ERROR_OUTOFMEMORY;
    walk.index->clusters = volume->clusters;
    walk.cancel = cancel;
    walk.serial = root_info.dwVolumeSerialNumber;
    walk.ntfs = !_wcsicmp(volume->format, L"NTFS");
    error = visit_folder(&walk, volume->root, label, L"");
    while (!error && walk.folders.count) {
        WCHAR *folder = walk.folders.items[--walk.folders.count];
        error = visit_folder(&walk, volume->root, label, folder);
        free(folder);
    }
    free_strings(&walk.folders);
    free(walk.visited.slots);
    if (!error) error = finish_runs(walk.index, cancel);
    if (!error && fs_cancelled(cancel)) error = ERROR_CANCELLED;
    if (!error && !FsVolumeCurrent(disk, disk_bytes, sector_bytes, volume)) error = ERROR_MEDIA_CHANGED;
    if (error) FsIndexFree(walk.index);
    else *out = walk.index;
    return error;
}

DWORD __cdecl FsIndexRead(const FS_FILE_INDEX *index, LONGLONG first, INT count, HANDLE cancel, FS_OWNERS **out)
{
    size_t low = 0, high, i;
    DWORD error = ERROR_SUCCESS;
    FS_OWNERS *owners;
    if (!out || !index || count < 1 || count > FS_MAX_OWNERS || first < 0 || first > index->clusters - count)
        return ERROR_INVALID_PARAMETER;
    *out = NULL;
    if (fs_cancelled(cancel)) return ERROR_CANCELLED;
    owners = fs_owners_new(count);
    if (!owners) return ERROR_OUTOFMEMORY;
    high = index->count;
    while (low < high) {
        size_t mid = low + (high - low) / 2;
        if (index->runs[mid].max_end <= first) low = mid + 1; else high = mid;
    }
    for (i = low; !error && i < index->count && index->runs[i].start < first + count; i++) {
        const INDEX_RUN *run = &index->runs[i];
        LONGLONG lcn = max(first, run->start), end = min(first + count, run->end);
        if (fs_cancelled(cancel)) { error = ERROR_CANCELLED; break; }
        for (; lcn < end && !error; lcn++) error = fs_owner_add(owners, (INT)(lcn - first), run->name);
    }
    if (error) FsFreeOwners(owners);
    else *out = owners;
    return error;
}
