/* Verify target resolution on temporary files. The test entry point never calls
   wWinMain or starts a process. */
#include <assert.h>
#include <stdio.h>
#include "../../src/launcher/launcher.c"

static void write_bytes(const WCHAR *path, const void *data, DWORD size)
{
    DWORD written = 0;
    HANDLE file = CreateFileW(path, GENERIC_WRITE, 0, NULL, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
    assert(file != INVALID_HANDLE_VALUE);
    assert(!size || (WriteFile(file, data, size, &written, NULL) && written == size));
    CloseHandle(file);
}

static void write_text(const WCHAR *marker, const WCHAR *text)
{
    char utf8[4096];
    int size = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, text, (int)wcslen(text),
                                   utf8, sizeof utf8, NULL, NULL);
    assert(size > 0);
    write_bytes(marker, utf8, (DWORD)size);
}

int wmain(void)
{
    static WCHAR target[PATH_CHARS], directory[PATH_CHARS], exe[PATH_CHARS], dll[PATH_CHARS];
    static WCHAR folder[PATH_CHARS], marker[PATH_CHARS], formatted[PATH_CHARS];
    const BYTE invalid_utf8[] = {0xC3, 0x28};
    const char embedded_zero[] = "C:\\folder\\DiskMap.exe\0replacement";
    assert(!wcscmp(launch_verb(L""), L"open"));
    assert(!wcscmp(launch_verb(L"--admin"), L"runas"));
    assert(launch_verb(L"--unexpected") == NULL);
    DWORD chars = GetFullPathNameW(L"build \x03BC", PATH_CHARS, folder, NULL);
    assert(chars && chars < PATH_CHARS && CreateDirectoryW(folder, NULL));
    assert(swprintf_s(exe, PATH_CHARS, L"%ls\\DiskMap.exe", folder) > 0);
    assert(swprintf_s(dll, PATH_CHARS, L"%ls\\SectorIO.dll", folder) > 0);
    assert(swprintf_s(marker, PATH_CHARS, L"%ls\\current-build.txt", folder) > 0);
    assert(current_target(marker, target, directory) == ERROR_FILE_NOT_FOUND);
    write_bytes(exe, NULL, 0);
    assert(swprintf_s(formatted, PATH_CHARS, L"%ls\r\n", exe) > 0);
    write_text(marker, formatted);
    assert(current_target(marker, target, directory) == ERROR_FILE_NOT_FOUND);
    write_bytes(dll, NULL, 0);
    assert(current_target(marker, target, directory) == ERROR_SUCCESS && !wcscmp(target, exe));
    assert(swprintf_s(formatted, PATH_CHARS, L"%ls\\", folder) > 0 && !wcscmp(directory, formatted));
    write_text(marker, L"build\\DiskMap.exe");
    assert(current_target(marker, target, directory) == ERROR_INVALID_DATA);
    write_text(marker, L"C:DiskMap.exe");
    assert(current_target(marker, target, directory) == ERROR_INVALID_DATA);
    write_text(marker, dll);
    assert(current_target(marker, target, directory) == ERROR_INVALID_DATA);
    write_bytes(marker, embedded_zero, sizeof embedded_zero - 1);
    assert(current_target(marker, target, directory) == ERROR_INVALID_DATA);
    write_bytes(marker, invalid_utf8, sizeof invalid_utf8);
    assert(current_target(marker, target, directory) == ERROR_INVALID_DATA);
    assert(DeleteFileW(exe));
    write_text(marker, exe);
    assert(current_target(marker, target, directory) == ERROR_FILE_NOT_FOUND);
    assert(DeleteFileW(marker) && DeleteFileW(dll) && RemoveDirectoryW(folder));
    puts("PASS  Native launcher resolves UTF-8 paths with spaces, checks its DLL and executable, and rejects malformed or relative build markers.");
    return 0;
}
