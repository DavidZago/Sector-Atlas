#define COBJMACROS
#define WIN32_LEAN_AND_MEAN
#include "app_catalog.h"
#include <appmodel.h>
#include <appxpackaging.h>
#include <shlobj.h>
#include <shlwapi.h>
#include <propkey.h>
#include <wchar.h>

static const PROPERTYKEY link_target = INIT_PKEY_Link_TargetParsingPath;
static const PROPERTYKEY app_id = INIT_PKEY_AppUserModel_ID;
static const WCHAR no_target[] = L"Windows lists a shortcut or activation entry without a local EXE target.";
static const WCHAR no_package_exe[] = L"The package does not declare an accessible local EXE for this app.";
static const WCHAR no_file[] = L"The registered executable is missing or inaccessible.";
static const WCHAR remote_target[] = L"The registered target is outside a local drive.";

static BOOL local_drive(const WCHAR *path)
{
    if (!path) return FALSE;
    if (!wcsncmp(path, L"\\\\?\\", 4)) path += 4;
    if (!((path[0] >= L'a' && path[0] <= L'z') || (path[0] >= L'A' && path[0] <= L'Z')) ||
        path[1] != L':' || path[2] != L'\\') return FALSE;
    WCHAR root[] = {path[0], L':', L'\\', 0};
    UINT kind = GetDriveTypeW(root);
    return kind == DRIVE_FIXED || kind == DRIVE_REMOVABLE || kind == DRIVE_CDROM || kind == DRIVE_RAMDISK;
}

static const WCHAR *check_exe(const WCHAR *path)
{
    if (!path) return no_target;
    size_t n = wcslen(path);
    if (n <= 4 || _wcsicmp(path + n - 4, L".exe")) return no_target;
    if (!local_drive(path)) return remote_target;
    DWORD attr = GetFileAttributesW(path);
    if (attr == INVALID_FILE_ATTRIBUTES || (attr & FILE_ATTRIBUTE_DIRECTORY)) return no_file;
    return NULL;
}

/* An Application/@Executable is relative to this particular package root.
   A packaged URI, absolute path or parent traversal cannot identify a file here. */
static WCHAR *package_file(const WCHAR *root, const WCHAR *relative)
{
    if (!root || !*root || !relative || !*relative || wcspbrk(relative, L":/*?\"<>|")) return NULL;
    for (const WCHAR *part = relative; ; ) {
        const WCHAR *slash = wcschr(part, L'\\');
        size_t length = slash ? (size_t)(slash - part) : wcslen(part);
        if (!length || (length == 1 && part[0] == L'.') ||
            (length == 2 && part[0] == L'.' && part[1] == L'.') ||
            part[length - 1] == L' ' || part[length - 1] == L'.') return NULL;
        if (!slash) break;
        part = slash + 1;
    }
    size_t r = wcslen(root), n = wcslen(relative);
    if (r + n + 2 > 32768) return NULL;
    WCHAR *path = CoTaskMemAlloc((r + n + 2) * sizeof(WCHAR));
    if (path) {
        memcpy(path, root, r * sizeof(WCHAR));
        if (path[r - 1] != L'\\') path[r++] = L'\\';
        memcpy(path + r, relative, (n + 1) * sizeof(WCHAR));
    }
    return path;
}

static WCHAR *package_root(const WCHAR *full_name)
{
    UINT32 length = 0;
    if (!full_name || GetPackagePathByFullName(full_name, &length, NULL) != ERROR_INSUFFICIENT_BUFFER ||
        !length || length > 32768) return NULL;
    WCHAR *root = CoTaskMemAlloc(length * sizeof(WCHAR));
    if (root && (GetPackagePathByFullName(full_name, &length, root) != ERROR_SUCCESS || !local_drive(root))) {
        CoTaskMemFree(root);
        root = NULL;
    }
    return root;
}

static WCHAR *find_manifest_exe(IAppxManifestReader *reader, const WCHAR *aumid, const WCHAR *root)
{
    IAppxManifestApplicationsEnumerator *apps = NULL;
    BOOL more = FALSE;
    WCHAR *result = NULL;
    if (FAILED(IAppxManifestReader_GetApplications(reader, &apps))) return NULL;
    HRESULT hr = IAppxManifestApplicationsEnumerator_GetHasCurrent(apps, &more);
    while (SUCCEEDED(hr) && more) {
        IAppxManifestApplication *app = NULL;
        WCHAR *id = NULL, *relative = NULL;
        hr = IAppxManifestApplicationsEnumerator_GetCurrent(apps, &app);
        if (FAILED(hr)) break;
        BOOL match = SUCCEEDED(IAppxManifestApplication_GetAppUserModelId(app, &id)) && id && !_wcsicmp(id, aumid);
        if (match && SUCCEEDED(IAppxManifestApplication_GetStringValue(app, L"Executable", &relative)))
            result = package_file(root, relative);
        CoTaskMemFree(relative);
        CoTaskMemFree(id);
        IAppxManifestApplication_Release(app);
        if (match) break;
        hr = IAppxManifestApplicationsEnumerator_MoveNext(apps, &more);
    }
    IAppxManifestApplicationsEnumerator_Release(apps);
    return result;
}

static WCHAR *packaged_exe(IAppxFactory *factory, const WCHAR *full_name, const WCHAR *aumid)
{
    if (!factory || !aumid) return NULL;
    WCHAR *root = package_root(full_name);
    WCHAR *manifest = package_file(root, L"AppxManifest.xml");
    WCHAR *result = NULL;
    IStream *stream = NULL;
    if (manifest && SUCCEEDED(SHCreateStreamOnFileEx(manifest, STGM_READ | STGM_SHARE_DENY_NONE,
        FILE_ATTRIBUTE_NORMAL, FALSE, NULL, &stream))) {
        IAppxManifestReader *reader = NULL;
        if (SUCCEEDED(IAppxFactory_CreateManifestReader(factory, stream, &reader))) {
            result = find_manifest_exe(reader, aumid, root);
            IAppxManifestReader_Release(reader);
        }
        IStream_Release(stream);
    }
    CoTaskMemFree(manifest);
    CoTaskMemFree(root);
    return result;
}

static HRESULT report_app(IShellItem *item, IAppxFactory *factory, const PROPERTYKEY *package_key, APPS_VISITOR visit)
{
    IShellItem2 *properties = NULL;
    WCHAR *name = NULL, *exe = NULL, *package = NULL, *id = NULL;
    HRESULT hr = IShellItem_GetDisplayName(item, SIGDN_NORMALDISPLAY, &name);
    if (FAILED(hr) || !name || !*name) { CoTaskMemFree(name); return S_OK; }
    const WCHAR *reason = no_target;
    if (SUCCEEDED(IShellItem_QueryInterface(item, &IID_IShellItem2, (void **)&properties))) {
        if (package_key) IShellItem2_GetString(properties, package_key, &package);
        if (package && *package) {
            IShellItem2_GetString(properties, &app_id, &id);
            exe = packaged_exe(factory, package, id);
            reason = exe ? check_exe(exe) : no_package_exe;
        } else {
            IShellItem2_GetString(properties, &link_target, &exe);
            reason = check_exe(exe);
        }
        IShellItem2_Release(properties);
    }
    INT keep_going = visit(name, reason ? NULL : exe, reason);
    CoTaskMemFree(id);
    CoTaskMemFree(package);
    CoTaskMemFree(exe);
    CoTaskMemFree(name);
    return keep_going ? S_OK : HRESULT_FROM_WIN32(ERROR_CANCELLED);
}

HRESULT __cdecl AppsEnumerate(HANDLE cancel, APPS_VISITOR visit)
{
    if (!visit) return E_INVALIDARG;
    if (cancel && WaitForSingleObject(cancel, 0) == WAIT_OBJECT_0) return HRESULT_FROM_WIN32(ERROR_CANCELLED);
    HRESULT apartment = CoInitializeEx(NULL, COINIT_APARTMENTTHREADED | COINIT_DISABLE_OLE1DDE);
    if (FAILED(apartment) && apartment != RPC_E_CHANGED_MODE) return apartment;
    IShellItem *folder = NULL;
    IEnumShellItems *items = NULL;
    IAppxFactory *factory = NULL;
    PROPERTYKEY package_key;
    HRESULT key = PSGetPropertyKeyFromName(L"System.AppUserModel.PackageFullName", &package_key);
    HRESULT hr = SHGetKnownFolderItem(&FOLDERID_AppsFolder, KF_FLAG_DEFAULT, NULL, &IID_IShellItem, (void **)&folder);
    if (SUCCEEDED(hr))
        hr = IShellItem_BindToHandler(folder, NULL, &BHID_EnumItems, &IID_IEnumShellItems, (void **)&items);
    if (SUCCEEDED(hr)) {
        CoCreateInstance(&CLSID_AppxFactory, NULL, CLSCTX_INPROC_SERVER, &IID_IAppxFactory, (void **)&factory);
        for (;;) {
            IShellItem *item = NULL;
            if (cancel && WaitForSingleObject(cancel, 0) == WAIT_OBJECT_0) { hr = HRESULT_FROM_WIN32(ERROR_CANCELLED); break; }
            hr = IEnumShellItems_Next(items, 1, &item, NULL);
            if (hr != S_OK) { if (hr == S_FALSE) hr = S_OK; break; }
            hr = report_app(item, factory, SUCCEEDED(key) ? &package_key : NULL, visit);
            IShellItem_Release(item);
            if (FAILED(hr)) break;
        }
    }
    if (factory) IAppxFactory_Release(factory);
    if (items) IEnumShellItems_Release(items);
    if (folder) IShellItem_Release(folder);
    if (SUCCEEDED(apartment)) CoUninitialize();
    return hr;
}
