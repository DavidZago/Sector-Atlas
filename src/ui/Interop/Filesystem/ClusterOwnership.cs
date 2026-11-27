using System.Threading;

namespace DiskMap
{
    internal enum ClusterOwnerKind { File, Free, Allocated, Unknown, Restricted, Unsupported }

    internal sealed class ClusterOwner
    {
        public readonly ClusterOwnerKind Kind;
        public readonly string[] Names;
        public readonly bool IsMft;

        public ClusterOwner(ClusterOwnerKind kind, string[] names = null, bool isMft = false)
        {
            Kind = kind;
            Names = names;
            IsMft = isMft;
        }
    }

    internal interface IClusterOwnershipBackend
    {
        MftLayout ReadMftLayout(PhysicalDisk disk, ClusterVolume volume, CancellationToken token);
        ClusterOwner[] ReadOwners(PhysicalDisk disk, ClusterVolume volume, long firstCluster, int count, CancellationToken token);
    }

    internal interface IClusterAllocationBackend
    {
        long[] CountFreeClusters(PhysicalDisk disk, ClusterVolume volume, long firstCluster,
            long clustersPerGroup, int count, CancellationToken token);
    }

    internal interface IFileOwnerIndex
    {
        ClusterOwner[] Read(long firstCluster, int count, CancellationToken token);
    }

    internal interface IFileExtentIndexBackend
    {
        IFileOwnerIndex BuildFileIndex(PhysicalDisk disk, ClusterVolume volume, CancellationToken token);
    }
}
