#ifndef SA_PROCESS_ACCESS_H
#define SA_PROCESS_ACCESS_H

#include <windows.h>

/* The output is valid only when the function returns ERROR_SUCCESS. */
__declspec(dllexport) DWORD __cdecl DmGetProcessElevation(BOOL *elevated);

#endif
