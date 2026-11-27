#ifndef SA_RAM_PAGE_DECODE_H
#define SA_RAM_PAGE_DECODE_H

#include "memory.h"

/* Private wire decoders shared by Windows queries and the native protocol fixtures. */
typedef struct RamSources RamSources;
ULONG __cdecl DmRamDecodeRanges(const BYTE *data, int size, int version, RamRangeCallback emit);
RamSources *__cdecl DmRamDecodeSources(const BYTE *data, int size);
void __cdecl DmRamFreeSources(RamSources *sources);
ULONG __cdecl DmRamDecodePages(const BYTE *data, int size, int64_t first, int count, const RamSources *before,
                               const RamSources *after, RamPageInfo *pages, int *kinds);

#endif
