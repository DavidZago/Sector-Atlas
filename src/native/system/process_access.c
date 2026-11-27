#include "process_access.h"

#pragma comment(lib, "advapi32.lib")

DWORD __cdecl DmGetProcessElevation(BOOL *elevated)
{
    HANDLE token;
    TOKEN_ELEVATION elevation = {0};
    DWORD size = 0, error = ERROR_SUCCESS;

    if (!elevated) return ERROR_INVALID_PARAMETER;
    *elevated = FALSE;
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token))
        return GetLastError();
    if (!GetTokenInformation(token, TokenElevation, &elevation, sizeof elevation, &size))
        error = GetLastError();
    else if (size != sizeof elevation)
        error = ERROR_INVALID_DATA;
    else
        *elevated = elevation.TokenIsElevated != 0;
    CloseHandle(token);
    return error;
}
