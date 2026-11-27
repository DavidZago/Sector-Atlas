#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shlobj.h>

/* cidl == 0 selects the item described by the absolute PIDL in its parent folder. */
__declspec(dllexport) HRESULT __cdecl DmSelectFileInExplorer(const WCHAR *path)
{
    if (!path || !*path) return E_INVALIDARG;
    if (GetFileAttributesW(path) == INVALID_FILE_ATTRIBUTES)
        return HRESULT_FROM_WIN32(GetLastError());
    PIDLIST_ABSOLUTE item = NULL;
    HRESULT result = SHParseDisplayName(path, NULL, &item, 0, NULL);
    if (SUCCEEDED(result))
        result = SHOpenFolderAndSelectItems(item, 0, NULL, 0);
    CoTaskMemFree(item);
    return result;
}
