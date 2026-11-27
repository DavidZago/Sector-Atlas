/* SPDX-License-Identifier: GPL-3.0-only */
/* Both shortcuts follow the selected build. Only the explicit --admin shortcut
   requests elevation. */
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shellapi.h>
#include <wchar.h>
#include <wctype.h>

#define PATH_CHARS 32768

static BOOL directory_of(const WCHAR *path, WCHAR directory[PATH_CHARS])
{
    const WCHAR *slash = wcsrchr(path, L'\\');
    size_t length;
    if (!slash) return FALSE;
    length = (size_t)(slash - path + 1);
    if (length >= PATH_CHARS) return FALSE;
    wmemcpy(directory, path, length);
    directory[length] = 0;
    return TRUE;
}

static BOOL is_file(const WCHAR *path)
{
    DWORD attributes = GetFileAttributesW(path);
    return attributes != INVALID_FILE_ATTRIBUTES && !(attributes & FILE_ATTRIBUTE_DIRECTORY);
}

static DWORD current_target(const WCHAR *marker, WCHAR target[PATH_CHARS], WCHAR directory[PATH_CHARS])
{
    WCHAR dll[PATH_CHARS];
    BYTE utf8[PATH_CHARS * 4];
    DWORD size, got, err = ERROR_INVALID_DATA;
    const WCHAR *name;
    HANDLE file = CreateFileW(marker, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                              NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
    if (file == INVALID_HANDLE_VALUE) return GetLastError();
    size = GetFileSize(file, NULL);
    if (size > 0 && size < sizeof(utf8) && ReadFile(file, utf8, size, &got, NULL) && got == size) {
        int chars = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, (const char *)utf8, (int)got, target, PATH_CHARS - 1);
        if (chars > 0 && !wmemchr(target, 0, chars)) {
            target[chars] = 0;
            while (chars && iswspace(target[chars - 1])) target[--chars] = 0;
            name = wcsrchr(target, L'\\');
            if (name && !_wcsicmp(name + 1, L"DiskMap.exe") &&
                ((chars >= 3 && iswalpha(target[0]) && target[1] == L':' && target[2] == L'\\') ||
                 (target[0] == L'\\' && target[1] == L'\\')) &&
                directory_of(target, directory) &&
                swprintf_s(dll, PATH_CHARS, L"%lsSectorIO.dll", directory) > 0) {
                err = is_file(target) && is_file(dll) ? ERROR_SUCCESS : ERROR_FILE_NOT_FOUND;
            }
        }
    }
    CloseHandle(file);
    return err;
}

static const WCHAR *launch_verb(const WCHAR *arguments)
{
    if (!arguments || !*arguments) return L"open";
    if (!wcscmp(arguments, L"--admin")) return L"runas";
    return NULL;
}

int WINAPI wWinMain(HINSTANCE instance, HINSTANCE previous, PWSTR arguments, int show)
{
    WCHAR module[PATH_CHARS], directory[PATH_CHARS], marker[PATH_CHARS], target[PATH_CHARS], message[512];
    DWORD length, error = ERROR_INVALID_NAME;
    SHELLEXECUTEINFOW launch = {sizeof(launch)};
    const WCHAR *verb = launch_verb(arguments);
    (void)instance; (void)previous; (void)show;
    if (!verb) return ERROR_INVALID_PARAMETER;
    length = GetModuleFileNameW(NULL, module, PATH_CHARS);
    if (length && length < PATH_CHARS && directory_of(module, directory) &&
        swprintf_s(marker, PATH_CHARS, L"%lscurrent-build.txt", directory) > 0) {
        error = current_target(marker, target, directory);
        if (!error) {
            launch.fMask = SEE_MASK_NOASYNC | SEE_MASK_FLAG_NO_UI;
            launch.lpVerb = verb;
            launch.lpFile = target;
            launch.lpDirectory = directory;
            launch.nShow = SW_SHOWNORMAL;
            if (ShellExecuteExW(&launch)) return 0;
            error = GetLastError();
        }
    }
    if (error == ERROR_CANCELLED) return 0;
    if (!FormatMessageW(FORMAT_MESSAGE_FROM_SYSTEM | FORMAT_MESSAGE_IGNORE_INSERTS, NULL, error,
                        0, message, 512, NULL)) wcscpy_s(message, 512, L"Could not open the current Sector Atlas build.");
    MessageBoxW(NULL, message, L"Sector Atlas", MB_ICONERROR | MB_OK);
    return 1;
}
