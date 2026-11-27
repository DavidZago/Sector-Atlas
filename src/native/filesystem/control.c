#include "filesystem.h"

/* Wait on both I/O and caller cancellation. Drain terminal completion before releasing buffers. */
DWORD fs_control(HANDLE file, DWORD code, const void *input, DWORD input_size,
    void *output, DWORD output_size, DWORD *used, HANDLE cancel)
{
    OVERLAPPED op = {0};
    HANDLE events[2];
    DWORD error = ERROR_SUCCESS;
    *used = 0;
    if (fs_cancelled(cancel)) return ERROR_CANCELLED;
    op.hEvent = CreateEventW(NULL, TRUE, FALSE, NULL);
    if (!op.hEvent) return GetLastError();
    if (!DeviceIoControl(file, code, (void *)input, input_size, output, output_size, used, &op))
        error = GetLastError();
    if (error == ERROR_IO_PENDING) {
        events[0] = op.hEvent;
        events[1] = cancel;
        DWORD wait = WaitForMultipleObjects(cancel ? 2u : 1u, events, FALSE, INFINITE);
        if (wait != WAIT_OBJECT_0) CancelIoEx(file, &op);
    }
    if (error == ERROR_SUCCESS || error == ERROR_IO_PENDING)
        error = GetOverlappedResult(file, &op, used, TRUE) ? ERROR_SUCCESS : GetLastError();
    if (error == ERROR_MORE_DATA && !*used && op.InternalHigh <= output_size) *used = (DWORD)op.InternalHigh;
    CloseHandle(op.hEvent);
    if (fs_cancelled(cancel)) return ERROR_CANCELLED;
    return *used <= output_size ? error : ERROR_INVALID_DATA;
}
