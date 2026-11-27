#include <assert.h>
#include <stdio.h>
#include "../../src/native/disk/disk_media.c"

static MI_Instance *storage_row(MI_Application *app, WCHAR *path, WCHAR *id, MI_Uint16 format, MI_Uint16 type)
{
    MI_Instance *row = NULL;
    MI_Value value;
    assert(MI_Application_NewInstance(app, L"Fixture", NULL, &row) == MI_RESULT_OK);
    if (path) {
        value.string = path;
        assert(MI_Instance_AddElement(row, L"Path", &value, MI_STRING, 0) == MI_RESULT_OK);
    }
    value.string = id;
    assert(MI_Instance_AddElement(row, L"UniqueId", &value, MI_STRING, 0) == MI_RESULT_OK);
    value.uint16 = format;
    assert(MI_Instance_AddElement(row, L"UniqueIdFormat", &value, MI_UINT16, 0) == MI_RESULT_OK);
    value.uint16 = type;
    assert(MI_Instance_AddElement(row, L"MediaType", &value, MI_UINT16, 0) == MI_RESULT_OK);
    return row;
}

int main(void)
{
    MI_Application app = MI_APPLICATION_NULL;
    MediaLookup drives[] = { { L"disk-a" }, { L"disk-b" }, { L"disk-c" } };
    MI_Instance *a, *b, *same_id, *ssd, *hdd, *different_format;
    assert(MI_Application_Initialize(0, NULL, NULL, &app) == MI_RESULT_OK);
    a = storage_row(&app, L"DISK-A", L"first", 8, 0);
    b = storage_row(&app, L"disk-b", L"second", 8, 0);
    same_id = storage_row(&app, L"disk-c", L"second", 8, 0);
    different_format = storage_row(&app, NULL, L"first", 2, 4);
    ssd = storage_row(&app, NULL, L"first", 8, 4);
    hdd = storage_row(&app, NULL, L"second", 8, 3);
    assert(collect_disk(b, drives, 3) && collect_disk(a, drives, 3));
    match_physical_disk(different_format, drives, 3);
    assert(!drives[0].physical_match);
    match_physical_disk(hdd, drives, 3);
    match_physical_disk(ssd, drives, 3);
    assert(drives[0].media_type == 4 && drives[1].media_type == 3 && drives[2].media_type == 0);
    match_physical_disk(ssd, drives, 3);
    assert(drives[0].media_type == 0);
    /* Start a new physical-row pass with two OS paths reporting the same ID. */
    drives[1].media_type = 0;
    drives[1].physical_match = FALSE;
    assert(collect_disk(same_id, drives, 3));
    match_physical_disk(hdd, drives, 3);
    assert(!drives[1].physical_match && !drives[2].physical_match);
    MI_Instance_Delete(different_format);
    MI_Instance_Delete(hdd);
    MI_Instance_Delete(ssd);
    MI_Instance_Delete(same_id);
    MI_Instance_Delete(b);
    MI_Instance_Delete(a);
    for (DWORD i = 0; i < ARRAYSIZE(drives); ++i) free(drives[i].id);
    MI_Application_Close(&app);
    puts("Disk interface and media type matching passed.");
    return 0;
}
