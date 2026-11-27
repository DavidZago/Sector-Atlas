#include <assert.h>
#include <stdio.h>
#include "../../src/native/system/process_access.h"

static DWORD query_error;
static DWORD query_size = sizeof(TOKEN_ELEVATION);
static DWORD elevated_value;
static BOOL open_denied;
static int closes;

static BOOL WINAPI test_open(HANDLE process, DWORD access, PHANDLE token)
{
    assert(process == GetCurrentProcess() && access == TOKEN_QUERY);
    if (open_denied) { SetLastError(ERROR_ACCESS_DENIED); return FALSE; }
    *token = (HANDLE)(ULONG_PTR)91;
    return TRUE;
}

static BOOL WINAPI test_query(HANDLE token, TOKEN_INFORMATION_CLASS kind, void *result, DWORD bytes, PDWORD used)
{
    assert(token == (HANDLE)(ULONG_PTR)91 && kind == TokenElevation && bytes == sizeof(TOKEN_ELEVATION));
    if (query_error) { SetLastError(query_error); return FALSE; }
    *used = query_size;
    ((TOKEN_ELEVATION *)result)->TokenIsElevated = elevated_value;
    return TRUE;
}

static BOOL WINAPI test_close(HANDLE token)
{
    assert(token == (HANDLE)(ULONG_PTR)91);
    ++closes;
    SetLastError(ERROR_INVALID_HANDLE);
    return TRUE;
}

#define OpenProcessToken test_open
#define GetTokenInformation test_query
#define CloseHandle test_close
#define DmGetProcessElevation fixture_elevation
#include "../../src/native/system/process_access.c"
#undef DmGetProcessElevation
#undef OpenProcessToken
#undef GetTokenInformation
#undef CloseHandle

int main(void)
{
    BOOL result = TRUE;
    TOKEN_ELEVATION actual;
    DWORD size;
    assert(fixture_elevation(NULL) == ERROR_INVALID_PARAMETER);
    open_denied = TRUE;
    assert(fixture_elevation(&result) == ERROR_ACCESS_DENIED && !result && closes == 0);
    open_denied = FALSE;
    query_error = ERROR_BAD_TOKEN_TYPE;
    assert(fixture_elevation(&result) == ERROR_BAD_TOKEN_TYPE && !result && closes == 1);
    query_error = ERROR_SUCCESS;
    query_size = 0;
    assert(fixture_elevation(&result) == ERROR_INVALID_DATA && !result && closes == 2);
    query_size = sizeof(TOKEN_ELEVATION);
    assert(fixture_elevation(&result) == ERROR_SUCCESS && !result && closes == 3);
    elevated_value = 1;
    assert(fixture_elevation(&result) == ERROR_SUCCESS && result && closes == 4);
    assert(GetTokenInformation(GetCurrentProcessToken(), TokenElevation, &actual, sizeof actual, &size));
    assert(DmGetProcessElevation(&result) == ERROR_SUCCESS && result == (actual.TokenIsElevated != 0));
    printf("PASS  Elevation labels distinguish full and standard tokens; query failures stay unknown. Live process: %s.\n",
        result ? "elevated" : "standard");
    return 0;
}
