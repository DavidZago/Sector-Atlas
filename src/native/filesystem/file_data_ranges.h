#pragma once

#include "filesystem.h"

/* Prefix length in logical file bytes. Intersect with allocated extents before
   mapping sectors. On failure the prefix is unknown; do not substitute EOF. */
DWORD fs_file_valid_length(HANDLE file, LONGLONG file_size, HANDLE cancel, LONGLONG *valid_bytes);
