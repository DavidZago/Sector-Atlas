#include "memory.h"
#include <psapi.h>
#include <winternl.h>
#include <stdlib.h>
#include <wchar.h>

#pragma comment(lib, "psapi.lib")
#pragma comment(lib, "ntdll.lib")

static int compare_process(const void *a, const void *b)
{
    const SYSTEM_PROCESS_INFORMATION *left = *(const SYSTEM_PROCESS_INFORMATION *const *)a;
    const SYSTEM_PROCESS_INFORMATION *right = *(const SYSTEM_PROCESS_INFORMATION *const *)b;
    ULONG_PTR pid_a = (ULONG_PTR)left->UniqueProcessId, pid_b = (ULONG_PTR)right->UniqueProcessId;
    if (left->WorkingSetSize != right->WorkingSetSize)
        return left->WorkingSetSize > right->WorkingSetSize ? -1 : 1;
    return pid_a < pid_b ? -1 : pid_a > pid_b;
}

static DWORD report_processes(BYTE *bytes, ULONG length, RamProcessCallback emit)
{
    SYSTEM_PROCESS_INFORMATION **rows;
    size_t pos = 0, count = 0, index;
    WCHAR *name;
    size_t max_chars = 0;
    for (;;) {
        const SYSTEM_PROCESS_INFORMATION *p;
        ULONG next;
        uintptr_t offset;
        if (length - pos < sizeof(*p))
            return ERROR_INVALID_DATA;
        p = (const SYSTEM_PROCESS_INFORMATION *)(bytes + pos);
        if (p->ImageName.Length) {
            offset = (uintptr_t)p->ImageName.Buffer - (uintptr_t)bytes;
            if (offset > length || p->ImageName.Length > length - offset ||
                p->ImageName.Length % sizeof(WCHAR))
                return ERROR_INVALID_DATA;
            max_chars = max(max_chars, p->ImageName.Length / sizeof(WCHAR));
        }
        count++;
        next = p->NextEntryOffset;
        if (!next)
            break;
        if (next < sizeof(*p) || next > length - pos || next % sizeof(void *))
            return ERROR_INVALID_DATA;
        pos += next;
    }
    rows = malloc(count * sizeof(*rows));
    name = malloc((max_chars + 1) * sizeof(WCHAR));
    if (!rows || !name) {
        free(name);
        free(rows);
        return ERROR_NOT_ENOUGH_MEMORY;
    }
    for (pos = 0, index = 0; index < count; ++index) {
        rows[index] = (SYSTEM_PROCESS_INFORMATION *)(bytes + pos);
        pos += rows[index]->NextEntryOffset;
    }
    qsort(rows, count, sizeof(*rows), compare_process);
    for (index = 0; index < count; ++index) {
        SYSTEM_PROCESS_INFORMATION *p = rows[index];
        size_t chars = p->ImageName.Length / sizeof(WCHAR);
        int pid = (int)(ULONG_PTR)p->UniqueProcessId;
        if (chars) {
            memcpy(name, p->ImageName.Buffer, chars * sizeof(WCHAR));
            name[chars] = 0;
            if (chars > 4 && !_wcsicmp(name + chars - 4, L".exe"))
                name[chars - 4] = 0;
        }
        emit(pid, chars ? name : pid == 0 ? L"Idle" : L"System", (int64_t)p->WorkingSetSize);
    }
    free(name);
    free(rows);
    return 0;
}

static DWORD read_processes(RamProcessCallback emit)
{
    ULONG capacity = 256 * 1024;
    for (;;) {
        ULONG returned = 0;
        BYTE *buf = malloc(capacity);
        NTSTATUS status;
        DWORD error;
        if (!buf)
            return ERROR_NOT_ENOUGH_MEMORY;
        status = NtQuerySystemInformation(SystemProcessInformation, buf, capacity, &returned);
        if (status == 0)
            error = returned <= capacity ? report_processes(buf, returned, emit) : ERROR_INVALID_DATA;
        else
            error = RtlNtStatusToDosError(status);
        free(buf);
        if ((ULONG)status != 0xc0000004u)
            return error;
        if (capacity >= 128 * 1024 * 1024 || returned > 128 * 1024 * 1024)
            return ERROR_INSUFFICIENT_BUFFER;
        capacity = max(capacity * 2, returned);
    }
}

DWORD __cdecl DmRamStats(RamStats *stats, RamProcessCallback emit)
{
    PERFORMANCE_INFORMATION info;
    FILETIME now;
    if (!stats)
        return ERROR_INVALID_PARAMETER;
    if (!GetPerformanceInfo(&info, sizeof(info)))
        return GetLastError();
    if (!info.PageSize || !info.PhysicalTotal || info.PhysicalTotal > INT64_MAX / (uint64_t)info.PageSize ||
        info.PhysicalAvailable > info.PhysicalTotal ||
        info.KernelPaged > INT64_MAX / (uint64_t)info.PageSize ||
        info.KernelNonpaged > INT64_MAX / (uint64_t)info.PageSize)
        return ERROR_ARITHMETIC_OVERFLOW;
    GetSystemTimeAsFileTime(&now);
    memcpy(&stats->captured_filetime, &now, sizeof(now));
    stats->page_bytes = (int64_t)info.PageSize;
    stats->total_bytes = (int64_t)info.PhysicalTotal * stats->page_bytes;
    stats->available_bytes = (int64_t)info.PhysicalAvailable * stats->page_bytes;
    stats->paged_pool = (int64_t)info.KernelPaged * stats->page_bytes;
    stats->nonpaged_pool = (int64_t)info.KernelNonpaged * stats->page_bytes;
    stats->process_error = emit ? read_processes(emit) : ERROR_SUCCESS;
    return 0;
}
