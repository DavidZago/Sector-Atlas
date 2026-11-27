#include <assert.h>
#include <stdio.h>
#include "../../src/native/apps/app_catalog.c"

/* Two distinct entries in one registered package must resolve by AUMID, even
   if the second application appears later in the manifest. No package install. */
static void check_manifest_entries(void)
{
    const char xml[] =
        "<Package xmlns=\"http://schemas.microsoft.com/appx/2010/manifest\">"
        "<Identity Name=\"Atlas.Fixture\" Publisher=\"CN=Atlas\" Version=\"1.0.0.0\"/>"
        "<Properties><DisplayName>Fixture</DisplayName><PublisherDisplayName>Atlas</PublisherDisplayName>"
        "<Logo>Logo.png</Logo></Properties><Prerequisites><OSMinVersion>6.2.1</OSMinVersion>"
        "<OSMaxVersionTested>6.3.0</OSMaxVersionTested></Prerequisites><Resources><Resource Language=\"en-US\"/></Resources>"
        "<Applications><Application Id=\"First\" Executable=\"first.exe\" EntryPoint=\"Atlas.First\">"
        "<VisualElements DisplayName=\"First\" Description=\"First app\" Logo=\"Logo.png\" SmallLogo=\"Small.png\" "
        "ForegroundText=\"light\" BackgroundColor=\"#000000\"><SplashScreen Image=\"Splash.png\"/></VisualElements></Application>"
        "<Application Id=\"Second\" Executable=\"bin\\second.exe\" EntryPoint=\"Atlas.Second\">"
        "<VisualElements DisplayName=\"Second\" Description=\"Second app\" Logo=\"Logo.png\" SmallLogo=\"Small.png\" "
        "ForegroundText=\"light\" BackgroundColor=\"#000000\"><SplashScreen Image=\"Splash.png\"/></VisualElements></Application>"
        "</Applications></Package>";
    IAppxFactory *factory = NULL;
    IAppxManifestReader *reader = NULL;
    IAppxManifestPackageId *identity = NULL;
    WCHAR *family = NULL, aumid[256];
    IStream *stream = SHCreateMemStream((const BYTE *)xml, (UINT)(sizeof xml - 1));
    assert(stream && SUCCEEDED(CoCreateInstance(&CLSID_AppxFactory, NULL, CLSCTX_INPROC_SERVER,
        &IID_IAppxFactory, (void **)&factory)));
    assert(SUCCEEDED(IAppxFactory_CreateManifestReader(factory, stream, &reader)));
    assert(SUCCEEDED(IAppxManifestReader_GetPackageId(reader, &identity)));
    assert(SUCCEEDED(IAppxManifestPackageId_GetPackageFamilyName(identity, &family)));
    assert(swprintf_s(aumid, ARRAYSIZE(aumid), L"%ls!Second", family) > 0);
    WCHAR *exe = find_manifest_exe(reader, aumid, L"C:\\Fixture");
    assert(exe && !_wcsicmp(exe, L"C:\\Fixture\\bin\\second.exe"));
    assert(!find_manifest_exe(reader, L"Other.Application!Second", L"C:\\Fixture"));
    CoTaskMemFree(exe);
    CoTaskMemFree(family);
    IAppxManifestPackageId_Release(identity);
    IAppxManifestReader_Release(reader);
    IAppxFactory_Release(factory);
    IStream_Release(stream);
}

static unsigned entries;
static INT __cdecl stop_at_first(const WCHAR *name, const WCHAR *exe, const WCHAR *reason)
{
    assert(name && *name && ((exe && !reason) || (!exe && reason && *reason)));
    ++entries;
    return 0;
}

int wmain(void)
{
    assert(SUCCEEDED(CoInitializeEx(NULL, COINIT_MULTITHREADED)));
    check_manifest_entries();
    assert(!package_file(L"C:\\Pkg", L"..\\Outside.exe"));
    assert(!package_file(L"C:\\Pkg", L"C:\\Other\\Outside.exe"));
    assert(!package_file(L"C:\\Pkg", L"sub\\.. \\outside.exe"));
    assert(!package_file(L"C:\\Pkg", L"\\rooted.exe"));
    assert(check_exe(L"C:\\page.html") == no_target);
    assert(check_exe(L"https://example.invalid/") == no_target);
    assert(check_exe(L"\\\\example.invalid\\share\\app.exe") == remote_target);
    assert(AppsEnumerate(NULL, NULL) == E_INVALIDARG);
    HANDLE cancel = CreateEventW(NULL, TRUE, TRUE, NULL);
    assert(cancel && AppsEnumerate(cancel, stop_at_first) == HRESULT_FROM_WIN32(ERROR_CANCELLED) && entries == 0);
    /* The native suite can run under a token without a registered Start menu.
       Exercise the visitor on a real local shell item independently of that menu. */
    WCHAR module[32768];
    DWORD length = GetModuleFileNameW(NULL, module, ARRAYSIZE(module));
    IShellItem *item = NULL;
    assert(length && length < ARRAYSIZE(module));
    assert(SUCCEEDED(SHCreateItemFromParsingName(module, NULL, &IID_IShellItem, (void **)&item)));
    assert(report_app(item, NULL, NULL, stop_at_first) == HRESULT_FROM_WIN32(ERROR_CANCELLED) && entries == 1);
    IShellItem_Release(item);
    CloseHandle(cancel);
    CoUninitialize();
    puts("PASS  Windows app catalog selects the exact manifest application, rejects nonlocal and non-EXE targets, and supports cancellation.");
    return 0;
}
