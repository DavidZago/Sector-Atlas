#define WIN32_LEAN_AND_MEAN
#include "sector_io.h"
#include <mi.h>
#include <stdlib.h>
#include <wchar.h>

#pragma comment(lib, "mi.lib")

typedef struct {
    LPCWSTR path;
    WCHAR *id;
    MI_Uint16 format;
    DWORD media_type;
    BOOL duplicate_path;
    BOOL physical_match;
} MediaLookup;

static BOOL property(const MI_Instance *row, LPCWSTR name, MI_Type expected, MI_Value *value)
{
    MI_Type type;
    MI_Uint32 flags;
    return MI_Instance_GetElement(row, name, value, &type, &flags, NULL) == MI_RESULT_OK &&
        type == expected && !(flags & MI_FLAG_NULL);
}

static BOOL collect_disk(const MI_Instance *row, MediaLookup *disks, DWORD count)
{
    MI_Value path, id, format;
    if (!property(row, L"Path", MI_STRING, &path) || !path.string ||
        !property(row, L"UniqueId", MI_STRING, &id) || !id.string || !*id.string ||
        !property(row, L"UniqueIdFormat", MI_UINT16, &format)) return TRUE;
    for (DWORD i = 0; i < count; ++i) {
        MediaLookup *disk = &disks[i];
        if (!disk->path || CompareStringOrdinal(disk->path, -1, path.string, -1, TRUE) != CSTR_EQUAL) continue;
        if (disk->id) {
            disk->duplicate_path = TRUE;
            continue;
        }
        disk->id = _wcsdup(id.string);
        if (!disk->id) return FALSE;
        disk->format = format.uint16;
    }
    return TRUE;
}

static void match_physical_disk(const MI_Instance *row, MediaLookup *disks, DWORD count)
{
    MI_Value id, format, type;
    MediaLookup *match = NULL;
    if (!property(row, L"UniqueId", MI_STRING, &id) || !id.string ||
        !property(row, L"UniqueIdFormat", MI_UINT16, &format)) return;
    for (DWORD i = 0; i < count; ++i) {
        MediaLookup *disk = &disks[i];
        if (!disk->id || disk->format != format.uint16 || wcscmp(disk->id, id.string) != 0) continue;
        if (match || disk->duplicate_path) return;
        match = disk;
    }
    if (!match) return;
    /* Multiple physical devices with the same ID cannot identify this disk. */
    match->media_type = !match->physical_match && property(row, L"MediaType", MI_UINT16, &type)
        ? type.uint16 : 0;
    match->physical_match = TRUE;
}

static BOOL query_disks(MI_Session *session, MI_OperationOptions *options, BOOL physical, MediaLookup *disks, DWORD count)
{
    MI_Operation operation = MI_OPERATION_NULL;
    MI_Boolean more;
    BOOL complete = TRUE;
    LPCWSTR query = physical ? L"SELECT UniqueId, UniqueIdFormat, MediaType FROM MSFT_PhysicalDisk"
        : L"SELECT Path, UniqueId, UniqueIdFormat FROM MSFT_Disk";
    MI_Session_QueryInstances(session, 0, options, L"root/Microsoft/Windows/Storage", L"WQL", query, NULL, &operation);
    do {
        const MI_Instance *row;
        MI_Result status;
        if (MI_Operation_GetInstance(&operation, &row, &more, &status, NULL, NULL) != MI_RESULT_OK ||
                status != MI_RESULT_OK) { complete = FALSE; break; }
        if (!row) continue;
        if (physical) match_physical_disk(row, disks, count);
        else if (!collect_disk(row, disks, count)) { complete = FALSE; break; }
    } while (more);
    if (!complete) MI_Operation_Cancel(&operation, MI_REASON_NONE);
    MI_Operation_Close(&operation);
    return complete;
}

void __cdecl DmQueryDiskMediaTypes(DWORD count, LPCWSTR const *paths, DWORD *types)
{
    MI_Application app = MI_APPLICATION_NULL;
    MI_Session session = MI_SESSION_NULL;
    MI_OperationOptions options = MI_OPERATIONOPTIONS_NULL;
    MI_Interval timeout = {0};
    MediaLookup *disks;
    if (!paths || !types || !count) return;
    for (DWORD i = 0; i < count; ++i) types[i] = 0;
    disks = calloc(count, sizeof(*disks));
    if (!disks) return;
    for (DWORD i = 0; i < count; ++i) disks[i].path = paths[i];

    /* Join by the OS disk interface path and the provider's typed identifier.
       A subsystem's physical DeviceId need not be a Windows disk number. */
    timeout.seconds = 3;
    if (MI_Application_Initialize(0, NULL, NULL, &app) == MI_RESULT_OK) {
        if (MI_Application_NewSession(&app, L"WMIDCOM", NULL, NULL, NULL, NULL, &session) == MI_RESULT_OK) {
            if (MI_Application_NewOperationOptions(&app, MI_FALSE, &options) == MI_RESULT_OK) {
                if (MI_OperationOptions_SetTimeout(&options, &timeout) == MI_RESULT_OK &&
                        query_disks(&session, &options, FALSE, disks, count) &&
                        query_disks(&session, &options, TRUE, disks, count))
                    for (DWORD i = 0; i < count; ++i) types[i] = disks[i].media_type;
                MI_OperationOptions_Delete(&options);
            }
            MI_Session_Close(&session, NULL, NULL);
        }
        MI_Application_Close(&app);
    }
    for (DWORD i = 0; i < count; ++i) free(disks[i].id);
    free(disks);
}
