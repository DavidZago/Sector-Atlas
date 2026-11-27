using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace DiskMap
{
    internal static class InstallFolderModelChecks
    {
        private static readonly FileMapRun[] Empty = new FileMapRun[0];

        private static TrackedFileMap FileMap(ClusterVolume volume, FileMapRun[] clusters, FileMapRun[] data,
            int status = 0, long fileBytes = 0)
        {
            return new TrackedFileMap(volume, 0, 128 * 1024 * 1024, 512, fileBytes, clusters, data, status, 0);
        }

        private static void Expect(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException(description);
        }

        internal static void Run()
        {
            var volume = new ClusterVolume("Test", 1024, 256, 8, "fixture", 1, "NTFS", -1);
            TrackedFileMap root = FileMap(volume, Empty, Empty);
            TrackedFileMap exe = FileMap(volume, new[] { new FileMapRun(2, 2) }, new[] { new FileMapRun(1040, 11) },
                fileBytes: 5500);
            TrackedFileMap dll = FileMap(volume, new[] { new FileMapRun(1, 1), new FileMapRun(8, 1) },
                new[] { new FileMapRun(1032, 1), new FileMapRun(1088, 2) }, fileBytes: 1500);
            TrackedFileMap partial = FileMap(volume, new[] { new FileMapRun(3, 2) }, Empty, 50, fileBytes: 16384);
            var entries = new[] {
                new InstallFolderEntry("shared.dll", dll, 0, FileAttributes.Normal),
                new InstallFolderEntry("app.exe", exe, 0, FileAttributes.Normal),
                new InstallFolderEntry(@"sub\alias.exe", exe, 0, FileAttributes.Normal),
                new InstallFolderEntry("partial.dat", partial, 0, FileAttributes.Normal),
                new InstallFolderEntry("empty", root, 0, FileAttributes.Normal),
                new InstallFolderEntry("junction", null, 4390, FileAttributes.Directory | FileAttributes.ReparsePoint),
                new InstallFolderEntry("restricted", null, 5, FileAttributes.Normal)
            };
            var folder = new InstallFolderMap(@"C:\Fixture", root, entries, CancellationToken.None);
            Expect(folder.MappedCount == 5 && folder.PartialCount == 1 && folder.SkippedCount == 2, "Folder entry counts");
            Expect(folder.Group.ClusterCount == 5 && folder.Group.DataSectorCount == 14, "Count unique physical sectors and clusters");
            Expect(folder.Group.Allocation.Length == 2 && folder.Group.Allocation[0].First == 1032 &&
                folder.Group.Allocation[0].Count == 32, "Merge adjacent, duplicate, and overlapping allocation runs");
            Expect(!folder.SizeIsComplete && folder.KnownFileBytes == 2 * 5500 + 1500 + 16384,
                "Known logical size should count named files, including hard links and allocation-only files.");
            var metadataOnly = new InstallFolderEntry("restricted.dat", null, 5, FileAttributes.Normal, 512);
            var knownSizes = new InstallFolderMap(@"C:\Known", root, new[] { metadataOnly, entries[5] }, CancellationToken.None);
            Expect(knownSizes.SizeIsComplete && knownSizes.KnownFileBytes == 512 && metadataOnly.SizeText == "512 B",
                "An ordinary file's known length should count even when its extents are unavailable. Junctions are outside the scan.");
            var inaccessible = new InstallFolderEntry("private", null, 5, FileAttributes.Directory);
            var partialTree = new InstallFolderMap(@"C:\Partial", root, new[] { metadataOnly, inaccessible }, CancellationToken.None);
            Expect(!partialTree.SizeIsComplete && partialTree.KnownFileBytes == 512,
                "An unreadable subdirectory should leave the rest of the total visible as a lower bound.");
            Expect(folder.Group.FirstMatch(1051, 1087, true) == -1 && folder.Group.FirstMatch(1051, 1063, false) == 1051,
                "Slack and unknown sector data must remain unmarked");
            Expect(folder.Group.FirstMatch(1041, 1041, true) == 1041 && folder.Group.FirstMatch(1089, 1089, true) == 1089,
                "Partially known folder keeps every confirmed sector");
            Expect(exe.Allocation.Length == 1 && exe.Allocation[0].First == 1040 && exe.Allocation[0].Count == 16 &&
                dll.Allocation.Length == 2 && !entries[5].CanMap, "A group must preserve per-file maps");
            var empty = new InstallFolderMap(@"C:\Empty", root, new InstallFolderEntry[0], CancellationToken.None);
            Expect(empty.Group.Allocation.Length == 0 && empty.Group.SameVolume(volume), "Empty folder keeps its volume identity");
            Expect(empty.SizeIsComplete && empty.KnownFileBytes == 0 && entries[4].SizeText == "0 B",
                "An empty folder and a known zero-byte file should both have an exact size.");
            bool cancelled = false;
            try { new InstallFolderMap(@"C:\Fixture", root, entries, new CancellationToken(true)); }
            catch (OperationCanceledException) { cancelled = true; }
            Expect(cancelled, "Cancelled group aggregation");
            var other = new ClusterVolume("Other", 1024, 256, 8, "other", 2, "NTFS", -1);
            bool changed = false;
            try { new InstallFolderMap(@"C:\Fixture", FileMap(other, Empty, Empty), entries, CancellationToken.None); }
            catch (InvalidDataException) { changed = true; }
            Expect(changed, "Reject ranges from a different volume");
            CheckRandomUnion(volume, root);
            Console.WriteLine("PASS  Folder unions count distinct allocation and valid-data sectors, preserve individual files, report exclusions, and reject mixed volumes.");
        }

        private static void CheckRandomUnion(ClusterVolume volume, TrackedFileMap root)
        {
            var random = new Random(4819);
            var entries = new List<InstallFolderEntry>();
            var used = new bool[volume.ClusterCount * volume.SectorsPerCluster];
            for (int i = 0; i < 300; i++)
            {
                int lcn = random.Next(0, 250);
                int clusters = random.Next(1, 6);
                int skip = random.Next(0, 8);
                int length = random.Next(1, clusters * 8 - skip + 1);
                int first = lcn * 8 + skip;
                for (int at = first; at < first + length; at++) used[at] = true;
                var map = FileMap(volume, new[] { new FileMapRun(lcn, clusters) },
                    new[] { new FileMapRun(volume.FirstLba + first, length) });
                entries.Add(new InstallFolderEntry(i.ToString(), map, 0, FileAttributes.Normal));
            }
            var group = new InstallFolderMap(@"C:\Fixture", root, entries.ToArray(), CancellationToken.None).Group;
            for (int i = 0; i < used.Length; i++)
            {
                long lba = volume.FirstLba + i;
                Expect((group.FirstMatch(lba, lba, true) >= 0) == used[i], "Physical run union disagrees with per-sector coverage");
            }
        }
    }
}
