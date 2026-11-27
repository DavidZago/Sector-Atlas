/* Supply volume bitmap responses at the Windows I/O boundary and exercise the exported reader. */
#include "../../src/native/filesystem/filesystem.h"
#include <assert.h>
#include <stdio.h>
#include <winioctl.h>

static FS_VOLUME volume;
static LONGLONG occupied[8];
static int occupied_count, calls, identity_checks;
static DWORD payload_limit;
static enum { valid, bad_header, short_success, no_progress, small_bitmap, fails_later,
    cancelled_later, replaced, denied, denied_with_fallback } scenario;

static HANDLE mock_open(LPCWSTR path, DWORD access, DWORD share, LPSECURITY_ATTRIBUTES security,
    DWORD creation, DWORD flags, HANDLE template_file)
{
    assert(path && (access == GENERIC_READ || ((scenario == denied || scenario == denied_with_fallback) && !access)) &&
        share == FS_SHARE && !security && creation == OPEN_EXISTING &&
        flags == FILE_FLAG_OVERLAPPED && !template_file);
    if (scenario == denied || (scenario == denied_with_fallback && access == GENERIC_READ)) {
        SetLastError(ERROR_ACCESS_DENIED);
        return INVALID_HANDLE_VALUE;
    }
    return CreateEventW(NULL, TRUE, FALSE, NULL);
}

#define CreateFileW mock_open
#include "../../src/native/filesystem/free_groups.c"
#undef CreateFileW

BOOL __cdecl FsVolumeCurrent(INT disk, LONGLONG bytes, DWORD sectors, const FS_VOLUME *v)
{
    assert(disk == 3 && bytes == 100000 && sectors == 512 && v == &volume);
    return ++identity_checks == 1 || scenario != replaced;
}

BOOL fs_device_path(const WCHAR *root, WCHAR *target, size_t capacity)
{
    assert(root == volume.root);
    return wcscpy_s(target, capacity, L"test volume") == 0;
}

DWORD fs_control(HANDLE file, DWORD code, const void *input, DWORD input_size,
    void *output, DWORD output_size, DWORD *used, HANDLE cancel)
{
    assert(file && code == FSCTL_GET_VOLUME_BITMAP && input_size == sizeof(LONGLONG));
    assert(output_size > bitmap_header && output_size <= bitmap_header + bitmap_bytes);
    ++calls;
    if (scenario == denied_with_fallback) return ERROR_INVALID_FUNCTION;
    if (scenario == fails_later && calls == 2) return ERROR_READ_FAULT;
    if (scenario == cancelled_later && calls == 2) SetEvent(cancel);
    LONGLONG start = fs_i64(input);
    if (scenario == bad_header) start += 32;
    LONGLONG total = volume.clusters - start;
    LONGLONG needed = total / 8 + (total % 8 != 0);
    DWORD payload = (DWORD)min(needed, min(payload_limit, output_size - bitmap_header));
    if (scenario == no_progress || scenario == short_success) payload = 1;
    BYTE *reply = output, *bits = reply + bitmap_header;
    memset(bits, 0, payload);
    for (INT i = 0; i < occupied_count; ++i) {
        LONGLONG bit = occupied[i] - start;
        if (bit >= 0 && bit / 8 < payload) bits[bit / 8] |= (BYTE)(1u << (bit % 8));
    }
    if (payload == needed && total % 8) bits[payload - 1] |= (BYTE)(0xffu << (total % 8));
    if (scenario == small_bitmap) total = 2;
    memcpy(reply, &start, sizeof start);
    memcpy(reply + sizeof start, &total, sizeof total);
    *used = bitmap_header + payload;
    return scenario == bad_header || scenario == short_success || payload == needed ? ERROR_SUCCESS : ERROR_MORE_DATA;
}

static DWORD run(LONGLONG first, LONGLONG width, INT count, BYTE *result, HANDLE cancel)
{
    calls = identity_checks = 0;
    memset(result, 0xbb, (size_t)count);
    return FsReadFreeGroups(3, 100000, 512, &volume, first, width, count, result, cancel);
}

static DWORD count_free(LONGLONG first, LONGLONG width, INT count, LONGLONG *result)
{
    calls = identity_checks = 0;
    memset(result, 0xbb, (size_t)count * sizeof *result);
    return FsCountFreeClusters(3, 100000, 512, &volume, first, width, count, result, NULL);
}

int main(void)
{
    BYTE result[8];
    wcscpy_s(volume.format, ARRAYSIZE(volume.format), L"NTFS");
    volume.clusters = 45;
    payload_limit = MAXDWORD;
    occupied[0] = 0; occupied[1] = 12; occupied[2] = 23; occupied[3] = 42;
    occupied_count = 4;
    assert(!run(3, 10, 7, result, NULL) && calls == 1 && identity_checks == 2);
    const BYTE expected[] = {0, 1, 0, 0, 1, 0, 0};
    assert(!memcmp(result, expected, sizeof expected));
    LONGLONG totals[7];
    const LONGLONG exact[] = {9, 10, 9, 9, 2, 0, 0};
    assert(!count_free(3, 10, 7, totals) && calls == 1 && !memcmp(totals, exact, sizeof exact));
    assert(!run(43, LLONG_MAX, 3, result, NULL) && result[0] && !result[1] && !result[2]);
    assert(!run(45, 8, 2, result, NULL) && !result[0] && !result[1] && !calls);

    volume.clusters = 100003;
    payload_limit = 4097;
    occupied_count = 1; occupied[0] = 90000;
    assert(!run(1, 50000, 3, result, NULL) && calls > 1 && result[0] && !result[1] && result[2]);
    assert(!count_free(1, 50000, 3, totals) && calls > 1 &&
        totals[0] == 50000 && totals[1] == 49999 && totals[2] == 2);
    const BYTE zeros[] = {0, 0, 0};
    for (scenario = bad_header; scenario <= denied_with_fallback; ++scenario) {
        HANDLE cancel = CreateEventW(NULL, TRUE, FALSE, NULL);
        DWORD error = run(11, 20000, 3, result, cancel);
        assert(error != ERROR_SUCCESS && !memcmp(result, zeros, sizeof zeros));
        if (scenario == denied) assert(error == ERROR_ACCESS_DENIED && !calls);
        if (scenario == denied_with_fallback) assert(error == ERROR_ACCESS_DENIED && calls == 1);
        if (scenario == replaced) assert(error == ERROR_MEDIA_CHANGED && identity_checks == 2);
        if (scenario == cancelled_later) assert(error == ERROR_CANCELLED);
        CloseHandle(cancel);
    }
    scenario = fails_later;
    assert(count_free(11, 20000, 3, totals) == ERROR_READ_FAULT && !totals[0] && !totals[1] && !totals[2]);
    scenario = valid;
    volume.clusters = LLONG_MAX;
    payload_limit = MAXDWORD;
    occupied_count = 1; occupied[0] = LLONG_MAX - 7;
    assert(!run(LLONG_MAX - 12, 5, 3, result, NULL) && result[0] && !result[1] && result[2]);
    assert(!count_free(LLONG_MAX - 12, 5, 3, totals) && totals[0] == 5 && totals[1] == 4 && totals[2] == 2);
    HANDLE cancel = CreateEventW(NULL, TRUE, TRUE, NULL);
    assert(run(0, 1, 1, result, cancel) == ERROR_CANCELLED && !result[0] && !calls);
    CloseHandle(cancel);
    const WCHAR *fat_formats[] = {L"FAT", L"FAT32", L"exFAT"};
    for (INT i = 0; i < (INT)ARRAYSIZE(fat_formats); ++i) {
        wcscpy_s(volume.format, ARRAYSIZE(volume.format), fat_formats[i]);
        assert(!run(0, 1, 1, result, NULL) && result[0] && calls == 1);
    }
    wcscpy_s(volume.format, ARRAYSIZE(volume.format), L"unknown");
    assert(run(0, 1, 1, result, NULL) == ERROR_NOT_SUPPORTED && !result[0] && !calls);
    puts("PASS  Grouped free clusters require full allocation-bitmap coverage, including unaligned edges, "
         "multiple replies and the last partial group. Errors, cancellation and changed media clear the result.");
    return 0;
}
