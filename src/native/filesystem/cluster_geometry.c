#include "filesystem.h"

/* Keep the exclusive upper bound representable; -1 denotes a coordinate outside the volume. */
LONGLONG __cdecl FsLastLba(LONGLONG first, LONGLONG clusters, INT sectors_per_cluster)
{
    if (first < 0 || sectors_per_cluster < 1 || clusters < 1 || clusters > (LLONG_MAX - first) / sectors_per_cluster)
        return -1;
    return first + clusters * sectors_per_cluster - 1;
}

LONGLONG __cdecl FsLbaAt(LONGLONG first, LONGLONG clusters, INT sectors_per_cluster, LONGLONG lcn)
{
    if (lcn < 0 || lcn >= clusters || FsLastLba(first, clusters, sectors_per_cluster) < 0) return -1;
    return first + lcn * sectors_per_cluster;
}

LONGLONG __cdecl FsClusterAt(LONGLONG first, LONGLONG clusters, INT sectors_per_cluster, LONGLONG lba)
{
    if (lba < first || lba < 0 || lba > FsLastLba(first, clusters, sectors_per_cluster)) return -1;
    return (lba - first) / sectors_per_cluster;
}
