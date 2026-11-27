#pragma once
#include <windows.h>

/* Strings are borrowed for the duration of the callback. Each named item has
   either a local registered executable or a reason it cannot be tracked. */
typedef INT (__cdecl *APPS_VISITOR)(const WCHAR *name, const WCHAR *exe, const WCHAR *reason);
__declspec(dllexport) HRESULT __cdecl AppsEnumerate(HANDLE cancel, APPS_VISITOR visit);
