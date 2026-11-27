#include "filesystem.h"

/* Push the root down through a max-heap ordered by starting address. */
static void sift(FS_RUN *runs, int count, int root)
{
    FS_RUN value = runs[root];
    while (root < count / 2) {
        int child = 2 * root + 1;
        if (child + 1 < count && runs[child].start < runs[child + 1].start) ++child;
        if (value.start >= runs[child].start) break;
        runs[root] = runs[child];
        root = child;
    }
    runs[root] = value;
}

/* Sort and merge a disposable copy. Hard links, aliases and adjacent ranges
   all contribute at most one mark per physical address in the folder map. */
FS_API DWORD __cdecl FsUnionRuns(FS_RUN *runs, int count, HANDLE cancel, int *merged)
{
    if (!merged || count < 0 || (count && !runs)) return ERROR_INVALID_PARAMETER;
    *merged = 0;
    if (fs_cancelled(cancel)) return ERROR_CANCELLED;
    for (int i = 0; i < count; ++i) {
        if ((i & 2047) == 0 && fs_cancelled(cancel)) return ERROR_CANCELLED;
        if (runs[i].start < 0 || runs[i].count <= 0 || runs[i].start > LLONG_MAX - runs[i].count)
            return ERROR_INVALID_DATA;
    }
    for (int i = count / 2; i > 0; --i) {
        if ((i & 2047) == 0 && fs_cancelled(cancel)) return ERROR_CANCELLED;
        sift(runs, count, i - 1);
    }
    for (int i = count - 1; i > 0; --i) {
        if ((i & 2047) == 0 && fs_cancelled(cancel)) return ERROR_CANCELLED;
        FS_RUN maximum = runs[0];
        runs[0] = runs[i];
        runs[i] = maximum;
        sift(runs, i, 0);
    }
    int used = 0;
    for (int i = 0; i < count; ++i) {
        if ((i & 2047) == 0 && fs_cancelled(cancel)) return ERROR_CANCELLED;
        FS_RUN current = runs[i];
        if (used && current.start <= runs[used - 1].start + runs[used - 1].count) {
            FS_RUN *previous = &runs[used - 1];
            LONGLONG span = current.start + current.count - previous->start;
            if (span > previous->count) previous->count = span;
        } else {
            runs[used++] = current;
        }
    }
    *merged = used;
    return ERROR_SUCCESS;
}
