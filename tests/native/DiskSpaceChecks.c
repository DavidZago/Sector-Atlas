#include <assert.h>
#include <stdio.h>
#include "../../src/native/filesystem/volumes.c"

int main(void)
{
    FS_DISK_SPACE disk = {3, 0, 1000000, 0, 0};
    MEASURED_VOLUME *seen = NULL;
    DISK_EXTENT part = {0};
    part.DiskNumber = 3;
    part.StartingOffset.QuadPart = 1000;
    part.ExtentLength.QuadPart = 100000;
    assert(!add_measured_volume(&disk, &part, 80, 30, 1024, &seen));
    assert(!add_measured_volume(&disk, &part, 80, 30, 1024, &seen)); /* Duplicate view of one partition. */
    part.StartingOffset.QuadPart = 10000;
    assert(!add_measured_volume(&disk, &part, 60, 50, 1024, &seen)); /* Overlapping extent. */
    part.StartingOffset.QuadPart = 101000;
    assert(!add_measured_volume(&disk, &part, 20, 4, 4096, &seen));
    assert(disk.volume_count == 2 && disk.total_bytes == 80 * 1024 + 20 * 4096);
    assert(disk.free_bytes == 30 * 1024 + 4 * 4096);
    part.StartingOffset.QuadPart = 201000;
    part.DiskNumber = 4;
    assert(!add_measured_volume(&disk, &part, 1, 1, 1, &seen));
    part.DiskNumber = 3;
    assert(!add_measured_volume(&disk, &part, 100, 101, 512, &seen));
    assert(!add_measured_volume(&disk, &part, ULLONG_MAX, 0, 512, &seen));
    part.StartingOffset.QuadPart = LLONG_MAX;
    assert(!add_measured_volume(&disk, &part, 1, 1, 1, &seen));
    assert(disk.volume_count == 2 && disk.total_bytes == 163840 && disk.free_bytes == 47104);
    while (seen) {
        MEASURED_VOLUME *next = seen->next;
        free(seen);
        seen = next;
    }
    puts("PASS  Disk space weights volume counters by bytes, excludes gaps and overlapping extents, and rejects invalid or foreign capacity.");
    return 0;
}
