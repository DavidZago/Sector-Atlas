/* Feed Windows retrieval-pointer replies into the same parser, sorting pass,
   and range lookup used by the accessible-file index. */
#include <windows.h>
#include <winioctl.h>
#include <assert.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>

typedef struct {
    DWORD error;
    LONGLONG starting_vcn;
    LONGLONG next_vcn;
    LONGLONG lcn;
    DWORD extent_count;
} Reply;

static const Reply *script;
static size_t reply_count, next_reply;

static BOOL WINAPI fixture_control(HANDLE file, DWORD code, LPVOID input, DWORD input_size,
                                   LPVOID output, DWORD capacity, LPDWORD used, LPOVERLAPPED pending)
{
    const Reply *reply;
    BYTE *bytes = output;
    (void)file;
    assert(code == FSCTL_GET_RETRIEVAL_POINTERS && input_size == sizeof(LONGLONG));
    assert(capacity >= 32 && pending == NULL && next_reply < reply_count);
    reply = script + next_reply++;
    assert(memcmp(input, &reply->starting_vcn, sizeof(LONGLONG)) == 0);
    memcpy(bytes, &reply->extent_count, 4);
    memcpy(bytes + 8, &reply->starting_vcn, 8);
    memcpy(bytes + 16, &reply->next_vcn, 8);
    memcpy(bytes + 24, &reply->lcn, 8);
    *used = 32;
    SetLastError(reply->error);
    return reply->error == ERROR_SUCCESS;
}

#define DeviceIoControl fixture_control
#include "../../src/native/filesystem/file_index.c"
#undef DeviceIoControl

static void feed(WALK *walk, const WCHAR *name, const Reply *replies, size_t count)
{
    script = replies;
    reply_count = count;
    next_reply = 0;
    assert(index_handle(walk, NULL, name) == ERROR_SUCCESS);
    assert(next_reply == count);
}

int main(void)
{
    const LONGLONG high = INT64_C(1) << 35;
    const Reply shared[] = { { 0, 0, 40, 10, 1 } };
    const Reply stream[] = { { 0, 0, 2, 13, 1 } };
    const Reply sparse[] = { { ERROR_MORE_DATA, 0, 12, -1, 1 }, { 0, 12, 14, high, 1 } };
    const Reply truncated[] = { { ERROR_MORE_DATA, 0, 5, 60, 1 }, { 0, 5, 6, 70, 2 } };
    const Reply invalid_vcn[] = { { 0, 0, 0, 71, 1 } };
    const Reply outside[] = { { 0, 0, 3, high + 1, 1 } };
    const Reply missing[] = { { ERROR_ACCESS_DENIED, 0, 0, 0, 0 } };
    WALK walk = {0};
    FS_OWNERS *owners = NULL;
    HANDLE cancel;
    walk.index = calloc(1, sizeof(*walk.index));
    assert(walk.index);
    walk.index->clusters = high + 2;

    /* Insert in a different order than LCN and name order. */
    feed(&walk, L"D:\\shared:meta", stream, _countof(stream));
    feed(&walk, L"D:\\shared", shared, _countof(shared));
    feed(&walk, L"D:\\alias", shared, _countof(shared));
    feed(&walk, L"D:\\alias", shared, _countof(shared));
    feed(&walk, L"D:\\sparse", sparse, _countof(sparse));
    feed(&walk, L"D:\\incomplete", truncated, _countof(truncated));
    feed(&walk, L"D:\\bad-vcn", invalid_vcn, _countof(invalid_vcn));
    feed(&walk, L"D:\\outside", outside, _countof(outside));
    feed(&walk, L"D:\\missing", missing, _countof(missing));
    assert(walk.index->count == 5);
    assert(finish_runs(walk.index, NULL) == ERROR_SUCCESS);

    assert(FsIndexRead(walk.index, 9, 7, NULL, &owners) == ERROR_SUCCESS);
    assert(owners->rows[0].kind == FS_UNKNOWN);
    assert(owners->rows[1].kind == FS_FILE && owners->rows[1].name_count == 2);
    assert(owners->rows[4].name_count == 3);
    assert(!wcscmp(owners->rows[4].names[0], L"D:\\alias"));
    assert(!wcscmp(owners->rows[4].names[1], L"D:\\shared"));
    assert(!wcscmp(owners->rows[4].names[2], L"D:\\shared:meta"));
    assert(owners->rows[6].name_count == 2);
    FsFreeOwners(owners);
    /* A short later run has ended, but the earlier hard-linked runs remain active. */
    assert(FsIndexRead(walk.index, 49, 20, NULL, &owners) == ERROR_SUCCESS);
    assert(owners->rows[0].name_count == 2);
    for (int i = 1; i < owners->count; ++i) assert(owners->rows[i].kind == FS_UNKNOWN);
    FsFreeOwners(owners);
    assert(FsIndexRead(walk.index, high + 1, 1, NULL, &owners) == ERROR_SUCCESS);
    assert(owners->rows[0].name_count == 1 && !wcscmp(owners->rows[0].names[0], L"D:\\sparse"));
    FsFreeOwners(owners);
    owners = NULL;
    assert(FsIndexRead(walk.index, high + 1, 2, NULL, &owners) == ERROR_INVALID_PARAMETER);
    assert(FsIndexRead(walk.index, -1, 1, NULL, &owners) == ERROR_INVALID_PARAMETER);

    cancel = CreateEventW(NULL, TRUE, TRUE, NULL);
    assert(cancel);
    assert(FsIndexRead(walk.index, 10, 2, cancel, &owners) == ERROR_CANCELLED && !owners);
    assert(finish_runs(walk.index, cancel) == ERROR_CANCELLED);
    walk.cancel = cancel;
    assert(index_handle(&walk, NULL, L"cancel") == ERROR_CANCELLED);
    CloseHandle(cancel);
    FsIndexFree(walk.index);
    puts("PASS  File extent index preserves hard links and named streams, handles sparse and overlapping runs, and rejects incomplete replies and cancellation.");
    return 0;
}
