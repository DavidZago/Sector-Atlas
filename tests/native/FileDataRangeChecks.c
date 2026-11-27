#include "../../src/native/filesystem/file_data_ranges.h"
#include <assert.h>
#include <stdio.h>

int wmain(void)
{
    /* The test runner supplies a private working directory. Extending EOF with
       no intervening write gives the fixture an allocated, uninitialized tail. */
    const WCHAR *name = L"file-valid-length-test.dat";
    const BYTE data[4101] = {1};
    FILE_END_OF_FILE_INFO eof = {0};
    DWORD written = 0;
    HANDLE writer = CreateFileW(name, GENERIC_WRITE | FILE_READ_ATTRIBUTES, 0,
        NULL, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, NULL);
    assert(writer != INVALID_HANDLE_VALUE);
    WCHAR format[32];
    assert(GetVolumeInformationByHandleW(writer, NULL, 0, NULL, NULL, NULL, format, ARRAYSIZE(format)));
    if (_wcsicmp(format, L"NTFS") != 0) {
        CloseHandle(writer);
        assert(DeleteFileW(name));
        puts("NTFS valid-length fixture skipped on this filesystem.");
        return 0;
    }
    assert(WriteFile(writer, data, sizeof data, &written, NULL) && written == sizeof data);
    eof.EndOfFile.QuadPart = 73411;
    assert(SetFileInformationByHandle(writer, FileEndOfFileInfo, &eof, sizeof eof));
    assert(CloseHandle(writer));

    HANDLE reader = CreateFileW(name, FILE_READ_ATTRIBUTES, FILE_SHARE_READ, NULL,
        OPEN_EXISTING, FILE_FLAG_OVERLAPPED, NULL);
    assert(reader != INVALID_HANDLE_VALUE);
    LONGLONG valid = -1;
    assert(fs_file_valid_length(reader, eof.EndOfFile.QuadPart, NULL, &valid) == ERROR_SUCCESS);
    assert(valid == (LONGLONG)sizeof data);
    assert(fs_file_valid_length(reader, eof.EndOfFile.QuadPart - 1, NULL, &valid) == ERROR_INVALID_DATA && valid == 0);
    HANDLE cancel = CreateEventW(NULL, TRUE, TRUE, NULL);
    assert(cancel);
    assert(fs_file_valid_length(reader, eof.EndOfFile.QuadPart, cancel, &valid) == ERROR_CANCELLED && valid == 0);
    assert(CloseHandle(cancel));
    assert(CloseHandle(reader));
    assert(DeleteFileW(name));
    puts("NTFS file metadata identified 4101 valid bytes in a 73411-byte stream.");
    return 0;
}
