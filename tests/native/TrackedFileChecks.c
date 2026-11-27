#include <assert.h>
#include <stdio.h>
#include "../../src/native/filesystem/tracked_file.c"

static void check_projection(void)
{
    FS_TRACKED_FILE map = {0};
    map.volume.first_lba = 2048;
    map.volume.clusters = 2000;
    map.volume.sectors_per_cluster = 8;
    /* Two pages of fragmented retrieval pointers. VCN 1 is sparse and VCNs 4–5
       are allocated beyond VDL. Only one byte in VCN 3's first sector is valid. */
    struct { DWORD n, pad; LONGLONG start, data[4]; } first = {2, 0, 0, {1, 90, 2, -1}};
    struct { DWORD n, pad; LONGLONG start, data[4]; } second = {2, 0, 2, {4, 20, 6, 1000}};
    LONGLONG vcn = 0;
    assert(!append_reply(&map, (BYTE *)&first, sizeof first, &vcn, 25));
    assert(!append_reply(&map, (BYTE *)&second, sizeof second, &vcn, 25));
    assert(vcn == 6 && map.clusters.count == 3 && map.sectors.count == 2);
    assert(!FsSortMftRuns(map.clusters.runs, (INT)map.clusters.count));
    assert(!FsSortMftRuns(map.sectors.runs, (INT)map.sectors.count));
    assert(map.clusters.runs[0].start == 20 && map.clusters.runs[0].count == 2);
    assert(map.clusters.runs[1].start == 90 && map.clusters.runs[2].start == 1000);
    assert(map.sectors.runs[0].start == 2048 + 20 * 8 && map.sectors.runs[0].count == 9);
    assert(map.sectors.runs[1].start == 2048 + 90 * 8 && map.sectors.runs[1].count == 8);
    assert(append_reply(&map, (BYTE *)&first, sizeof first, &vcn, 0) == ERROR_INVALID_DATA);
    assert(append_extent(&map, vcn, vcn + 1, 2000, 0) == ERROR_INVALID_DATA);
    assert(append_extent(&map, vcn, vcn, 3, 0) == ERROR_INVALID_DATA);
    assert(append_extent(&map, vcn, vcn + 2, -2, 0) == ERROR_INVALID_DATA);
    assert(!append_extent(&map, vcn, vcn + 1, 3, 0) && map.sectors.count == 2);
    FsFreeTrackedFile(&map);
    FsFreeTrackedFile(&map);
}

static void check_fixture(void)
{
    const WCHAR *name = L"tracked-file-test.txt";
    FS_TRACKED_FILE map;
    BYTE data[8201] = {1};
    DWORD written;
    HANDLE writer = CreateFileW(name, GENERIC_WRITE | FILE_READ_ATTRIBUTES, 0, NULL, CREATE_NEW, 0, NULL);
    assert(writer != INVALID_HANDLE_VALUE);
    WCHAR format[32];
    assert(GetVolumeInformationByHandleW(writer, NULL, 0, NULL, NULL, NULL, format, ARRAYSIZE(format)));
    if (_wcsicmp(format, L"NTFS")) {
        CloseHandle(writer);
        assert(DeleteFileW(name));
        puts("Live tracking fixture skipped on this filesystem.");
        return;
    }
    assert(WriteFile(writer, data, sizeof data, &written, NULL) && written == sizeof data);
    FILE_END_OF_FILE_INFO end;
    end.EndOfFile.QuadPart = 131072;
    assert(SetFileInformationByHandle(writer, FileEndOfFileInfo, &end, sizeof end));
    assert(CloseHandle(writer));
    DWORD error = FsTrackFile(name, NULL, &map);
    if (error) fprintf(stderr, "File tracking failed: Windows error %lu\n", error);
    assert(!error && map.clusters.count && map.sectors.count && !map.sector_status);
    assert(map.file_bytes == end.EndOfFile.QuadPart && map.disk_bytes > map.file_bytes && map.sector_bytes);
    LONGLONG sectors = 0;
    for (DWORD i = 0; i < map.sectors.count; ++i) {
        FS_RUN run = map.sectors.runs[i];
        sectors += run.count;
        LONGLONG first = FsClusterAt(map.volume.first_lba, map.volume.clusters, map.volume.sectors_per_cluster, run.start);
        LONGLONG last = FsClusterAt(map.volume.first_lba, map.volume.clusters, map.volume.sectors_per_cluster, run.start + run.count - 1);
        assert(first >= 0 && last >= first);
        assert(FsMftIntersects(map.clusters.runs, (INT)map.clusters.count, first, first));
        assert(FsMftIntersects(map.clusters.runs, (INT)map.clusters.count, last, last));
    }
    assert(sectors == 1 + ((LONGLONG)sizeof data - 1) / map.sector_bytes);
    FsFreeTrackedFile(&map);

    HANDLE cancelled = CreateEventW(NULL, TRUE, TRUE, NULL);
    assert(cancelled && FsTrackFile(name, cancelled, &map) == ERROR_CANCELLED && !map.clusters.runs);
    assert(CloseHandle(cancelled));
    /* A named stream must never be presented as the file's default stream. */
    const WCHAR *ads = L"tracked-file-test.txt:metadata";
    HANDLE stream = CreateFileW(ads, GENERIC_WRITE, 0, NULL, CREATE_NEW, 0, NULL);
    assert(stream != INVALID_HANDLE_VALUE && CloseHandle(stream));
    assert(FsTrackFile(ads, NULL, &map) == ERROR_NOT_SUPPORTED);
    assert(FsTrackFile(NULL, NULL, &map) == ERROR_INVALID_NAME);
    assert(FsTrackFile(L"", NULL, &map) == ERROR_INVALID_NAME);
    assert(FsTrackFile(L".", NULL, &map) != ERROR_SUCCESS && !map.clusters.count && !map.sectors.count);
    const WCHAR *extensionless = L"tracked-file-test-no-extension";
    assert(MoveFileW(name, extensionless));
    assert(!FsTrackFile(extensionless, NULL, &map) && map.clusters.count && map.sectors.count);
    FsFreeTrackedFile(&map);
    assert(DeleteFileW(extensionless));

    writer = CreateFileW(name, GENERIC_WRITE, 0, NULL, CREATE_NEW, 0, NULL);
    assert(writer != INVALID_HANDLE_VALUE && CloseHandle(writer));
    assert(!FsTrackFile(name, NULL, &map) && !map.file_bytes && !map.clusters.count && !map.sectors.count);
    FsFreeTrackedFile(&map);
    assert(DeleteFileW(name));

    WCHAR self[32768];
    assert(GetModuleFileNameW(NULL, self, ARRAYSIZE(self)));
    assert(!FsTrackFile(self, NULL, &map) && map.clusters.count && map.sectors.count && !map.sector_status);
    FsFreeTrackedFile(&map);
}

int main(void)
{
    check_projection();
    check_fixture();
    puts("File tracking passed fragmentation, sparse holes, partial sectors, uninitialized tails and cancellation.");
    return 0;
}
