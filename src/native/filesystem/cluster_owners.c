#include "filesystem.h"
#include <winioctl.h>

/* One row per requested LCN. Names are unique and sorted ordinally for stable UI output. */
FS_OWNERS *fs_owners_new(INT count)
{
    if (count < 1 || count > FS_MAX_OWNERS) return NULL;
    FS_OWNERS *out = calloc(1, sizeof *out);
    if (!out) return NULL;
    out->rows = calloc((size_t)count, sizeof *out->rows);
    if (!out->rows) { free(out); return NULL; }
    out->count = count;
    for (INT i = 0; i < count; i++) out->rows[i].kind = FS_UNKNOWN;
    return out;
}

static void clear_names(FS_OWNER *row)
{
    for (INT i = 0; i < row->name_count; ++i) free(row->names[i]);
    free(row->names);
    row->names = NULL;
    row->name_count = 0;
    row->is_mft = FALSE;
}

void __cdecl FsFreeOwners(FS_OWNERS *out)
{
    if (!out) return;
    for (INT i = 0; i < out->count; ++i) clear_names(&out->rows[i]);
    free(out->rows);
    free(out);
}

const FS_OWNER *__cdecl FsOwnerAt(const FS_OWNERS *out, INT index)
{
    return out && index >= 0 && index < out->count ? out->rows + index : NULL;
}

DWORD fs_owner_add(FS_OWNERS *out, INT index, const WCHAR *name)
{
    FS_OWNER *row = &out->rows[index];
    INT at = 0;
    while (at < row->name_count) {
        int cmp = wcscmp(row->names[at], name);
        if (!cmp) return 0;
        if (cmp > 0) break;
        ++at;
    }
    if ((size_t)row->name_count >= SIZE_MAX / sizeof(WCHAR *) - 1 || row->name_count == INT_MAX) return ERROR_OUTOFMEMORY;
    WCHAR *copy = _wcsdup(name);
    WCHAR **names = copy ? realloc(row->names, ((size_t)row->name_count + 1) * sizeof *names) : NULL;
    if (!names) { free(copy); return ERROR_OUTOFMEMORY; }
    row->names = names;
    memmove(names + at + 1, names + at, (size_t)(row->name_count - at) * sizeof *names);
    names[at] = copy;
    row->name_count++;
    row->kind = FS_FILE;
    return 0;
}

INT __cdecl FsClassifyOwner(INT allocation, DWORD error, BOOL named)
{
    if (allocation == 0) return FS_FREE;
    if (!error && named) return FS_FILE;
    if (error == ERROR_ACCESS_DENIED || error == ERROR_PRIVILEGE_NOT_HELD) return FS_RESTRICTED;
    if (error == ERROR_INVALID_FUNCTION || error == ERROR_NOT_SUPPORTED) return FS_UNSUPPORTED;
    return allocation == 1 ? FS_ALLOCATED : FS_UNKNOWN;
}

void __cdecl FsParseBitmap(const BYTE *data, DWORD used, LONGLONG first, BYTE *states, INT count)
{
    if (!data || !states || used < 16 || first < 0 || count <= 0 || first > LLONG_MAX - (count - 1)) return;
    LONGLONG start = fs_i64(data), bits = fs_i64(data + 8);
    if (start < 0 || start > first || bits < 0) return;
    if (bits > (LONGLONG)(used - 16) * 8) bits = (LONGLONG)(used - 16) * 8;
    for (INT i = 0; i < count; ++i) {
        LONGLONG bit = first + i - start;
        if (bit < bits) states[i] = (BYTE)((data[16 + (size_t)(bit / 8)] >> (bit % 8)) & 1);
    }
}

static WCHAR path_character(const BYTE *path)
{
    WCHAR character;
    memcpy(&character, path, sizeof character);
    return character;
}

static DWORD add_stream(const WCHAR *prefix, const BYTE *path, size_t length, FS_OWNERS *out, INT index)
{
    size_t prefix_length = wcslen(prefix);
    while (prefix_length && prefix[prefix_length - 1] == L'\\') --prefix_length;
    while (length && path_character(path) == L'\\') { path += sizeof(WCHAR); --length; }
    if (length > SIZE_MAX / sizeof(WCHAR) - prefix_length - 2) return ERROR_OUTOFMEMORY;
    WCHAR *full = malloc((prefix_length + 1 + length + 1) * sizeof(WCHAR));
    if (!full) return ERROR_OUTOFMEMORY;
    memcpy(full, prefix, prefix_length * sizeof(WCHAR));
    full[prefix_length] = L'\\';
    WCHAR *relative = full + prefix_length + 1;
    memcpy(relative, path, length * sizeof(WCHAR));
    if (length >= 7 && !_wcsnicmp(relative + length - 7, L"::$DATA", 7)) length -= 7;
    else if (length >= 6 && !_wcsnicmp(relative + length - 6, L":$DATA", 6)) length -= 6;
    relative[length] = 0;
    DWORD error = fs_owner_add(out, index, full);
    if (!error && length == 4 && !_wcsnicmp(relative, L"$MFT", 4)) out->rows[index].is_mft = TRUE;
    free(full);
    return error;
}

static DWORD parse_entries(const WCHAR *prefix, LONGLONG first, const BYTE *data, DWORD used, FS_OWNERS *out)
{
    if (used < 12) return ERROR_INVALID_DATA;
    DWORD offset = fs_u32(data), count = fs_u32(data + 4);
    if (!count) return offset ? ERROR_INVALID_DATA : 0;
    if (offset < 12) return ERROR_INVALID_DATA;
    for (DWORD i = 0; i < count; i++) {
        if ((offset & 1) || offset > used || used - offset < 26) return ERROR_INVALID_DATA;
        DWORD next = fs_u32(data + offset), size = next ? next : used - offset;
        if ((next && (next < 26 || next > used - offset || (next & 1))) ||
            ((i == count - 1) != (next == 0))) return ERROR_INVALID_DATA;
        LONGLONG lcn = fs_i64(data + offset + 16);
        if (lcn < first || lcn - first >= out->count) return ERROR_INVALID_DATA;
        const BYTE *path = data + offset + 24;
        size_t capacity = (size - 24) / sizeof(WCHAR), len = 0;
        while (len < capacity && path_character(path + len * sizeof(WCHAR))) ++len;
        if (len == capacity) return ERROR_INVALID_DATA;
        if (len) {
            DWORD error = add_stream(prefix, path, len, out, (INT)(lcn - first));
            if (error) return error;
        }
        offset += next;
    }
    return 0;
}

DWORD __cdecl FsParseOwners(const WCHAR *name, LONGLONG first, INT count, const BYTE *reply, DWORD used, FS_OWNERS **out)
{
    if (!out) return ERROR_INVALID_PARAMETER;
    *out = NULL;
    if (!name || !reply || first < 0 || count < 1 || count > FS_MAX_OWNERS) return ERROR_INVALID_PARAMETER;
    FS_OWNERS *table = fs_owners_new(count);
    if (!table) return ERROR_OUTOFMEMORY;
    DWORD status = parse_entries(name, first, reply, used, table);
    if (status) { FsFreeOwners(table); table = NULL; }
    *out = table;
    return status;
}

static DWORD read_bitmap(HANDLE file, LONGLONG first, BYTE *states, INT count, HANDLE cancel)
{
    BYTE data[16 + (32768 + FS_MAX_OWNERS + 7) / 8];
    LONGLONG start = first & ~32767LL;
    DWORD size = 16 + (DWORD)((first - start + count + 7) / 8), used;
    DWORD status = fs_control(file, FSCTL_GET_VOLUME_BITMAP, &start, sizeof start, data, size, &used, cancel);
    if (status && status != ERROR_MORE_DATA) return status;
    FsParseBitmap(data, used, first, states, count);
    return 0;
}

static DWORD read_streams(HANDLE file, const WCHAR *volume, LONGLONG first, FS_OWNERS *table,
    const LONGLONG *requested, DWORD count, HANDLE cancel)
{
    const DWORD limit = 16 * 1024 * 1024;
    DWORD input_size = 8 + count * 8, size = max(65536u, count * 512), status = 0;
    BYTE *input = calloc(1, input_size);
    if (!input) return ERROR_OUTOFMEMORY;
    memcpy(input + 4, &count, sizeof count);
    memcpy(input + 8, requested, count * 8);
    for (;;) {
        BYTE *reply = malloc(size);
        if (!reply) { status = ERROR_OUTOFMEMORY; break; }
        DWORD used;
        status = fs_control(file, FSCTL_LOOKUP_STREAM_FROM_CLUSTER, input, input_size, reply, size, &used, cancel);
        DWORD need = used >= 12 ? fs_u32(reply + 8) : 0;
        if (!status && need <= size) {
            status = parse_entries(volume, first, reply, used, table);
            free(reply);
            break;
        }
        free(reply);
        if (status && status != ERROR_MORE_DATA && status != ERROR_INSUFFICIENT_BUFFER) break;
        if (size >= limit || need > limit) {
            if (count == 1) { status = ERROR_INSUFFICIENT_BUFFER; break; }
            DWORD half = count / 2;
            status = read_streams(file, volume, first, table, requested, half, cancel);
            if (!status) status = read_streams(file, volume, first, table, requested + half, count - half, cancel);
            break;
        }
        size = min(limit, max(size * 2, need));
    }
    free(input);
    return status;
}

static BOOL denied(DWORD error) { return error == ERROR_ACCESS_DENIED || error == ERROR_PRIVILEGE_NOT_HELD; }
static BOOL retry_root(DWORD error)
{
    return error == ERROR_INVALID_FUNCTION || error == ERROR_ACCESS_DENIED || error == ERROR_NOT_SUPPORTED ||
        error == ERROR_INVALID_PARAMETER;
}

DWORD __cdecl FsReadOwners(INT disk, LONGLONG bytes, DWORD sectors, const FS_VOLUME *v, const WCHAR *name,
    LONGLONG first, INT count, HANDLE cancel, FS_OWNERS **out)
{
    BYTE allocated[FS_MAX_OWNERS];
    LONGLONG *requested = NULL;
    WCHAR device[128];
    DWORD requested_count = 0, lookup = 0, bitmap;
    if (!out) return ERROR_INVALID_PARAMETER;
    *out = NULL;
    if (!v || !name || first < 0 || count < 1 || count > FS_MAX_OWNERS ||
        first >= v->clusters || count > v->clusters - first) return ERROR_INVALID_PARAMETER;
    if (fs_cancelled(cancel)) return ERROR_CANCELLED;
    BOOL ntfs = !_wcsicmp(v->format, L"NTFS");
    if (!fs_supports_bitmap(v->format)) {
        *out = fs_owners_new(count);
        if (!*out) return ERROR_OUTOFMEMORY;
        for (INT i = 0; i < count; i++) (*out)->rows[i].kind = FS_UNSUPPORTED;
        return 0;
    }
    if (!FsVolumeCurrent(disk, bytes, sectors, v) || !fs_device_path(v->root, device, ARRAYSIZE(device)))
        return ERROR_MEDIA_CHANGED;
    FS_OWNERS *table = fs_owners_new(count);
    if (!table) return ERROR_OUTOFMEMORY;
    if (ntfs) {
        requested = malloc((size_t)count * sizeof *requested);
        if (!requested) { FsFreeOwners(table); return ERROR_OUTOFMEMORY; }
    }
    memset(allocated, 0xff, (size_t)count);
    HANDLE file = CreateFileW(device, GENERIC_READ, FS_SHARE, NULL, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, NULL);
    DWORD open_error = file == INVALID_HANDLE_VALUE ? GetLastError() : 0;
    HANDLE metadata = file;
    if (open_error) metadata = CreateFileW(device, 0, FS_SHARE, NULL, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, NULL);
    bitmap = metadata == INVALID_HANDLE_VALUE ? GetLastError() : read_bitmap(metadata, first, allocated, count, cancel);
    if (metadata != file && metadata != INVALID_HANDLE_VALUE) CloseHandle(metadata);
    if (bitmap && denied(open_error)) bitmap = open_error;
    if (ntfs) {
        for (INT i = 0; i < count; ++i) if (allocated[i] != 0) requested[requested_count++] = first + i;
    } else if (denied(bitmap)) lookup = bitmap;
    if (requested_count) {
        lookup = open_error ? open_error : read_streams(file, name, first, table, requested, requested_count, cancel);
        if (open_error || retry_root(lookup)) {
            DWORD original = lookup;
            /* A split lookup can fail after earlier batches have already populated some rows. */
            if (!open_error) for (INT i = 0; i < count; ++i) clear_names(&table->rows[i]);
            HANDLE root = CreateFileW(v->root, 0, FS_SHARE, NULL, OPEN_EXISTING,
                FILE_FLAG_OVERLAPPED | FILE_FLAG_BACKUP_SEMANTICS, NULL);
            lookup = root == INVALID_HANDLE_VALUE ? GetLastError() :
                read_streams(root, name, first, table, requested, requested_count, cancel);
            if (root != INVALID_HANDLE_VALUE) CloseHandle(root);
            if (denied(original) && (retry_root(lookup) || lookup == ERROR_INVALID_HANDLE)) lookup = original;
        }
    }
    if (file != INVALID_HANDLE_VALUE) CloseHandle(file);
    free(requested);
    DWORD error = 0;
    if (fs_cancelled(cancel)) error = ERROR_CANCELLED;
    else if (lookup == ERROR_OUTOFMEMORY) error = lookup;
    else if (!FsVolumeCurrent(disk, bytes, sectors, v)) error = ERROR_MEDIA_CHANGED;
    if (error) { FsFreeOwners(table); return error; }
    for (INT i = 0; i < count; i++) {
        FS_OWNER *row = table->rows + i;
        row->kind = FsClassifyOwner(allocated[i], lookup, row->name_count > 0);
        if (row->kind != FS_FILE) clear_names(row);
    }
    *out = table;
    return 0;
}
