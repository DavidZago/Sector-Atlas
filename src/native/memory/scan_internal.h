#ifndef SA_RAM_SCAN_INTERNAL_H
#define SA_RAM_SCAN_INTERNAL_H

#include "memory.h"

typedef int(__cdecl *RamReader)(int range_index, int64_t first, int count, int *kinds);
DWORD ram_scan_with_reader(RamCache *cache, const RamRange *ranges, int count, RamReader reader,
                           RamCancelled cancelled, RamProgress progress, ULONG *query_status);

#endif
