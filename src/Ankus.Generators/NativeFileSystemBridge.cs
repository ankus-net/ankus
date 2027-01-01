namespace Ankus.Generators;

/// <summary>
/// Reads the size and free space of the file system that holds a path, and resolves paths through links and mount
/// points, without raising a PostgreSQL error.
/// </summary>
internal static class NativeFileSystemBridge
{
    /// <summary>
    /// Implements operation 53, the file system operations behind <c>PgFileSystem</c>.
    /// </summary>
    /// <remarks>
    /// Operation 1 reads the space of the file system that holds the UTF-8 path in <c>pointer</c> into the four 64-bit
    /// values at <c>data</c>: the block size and the total, free and available block counts. Operation 2 writes the
    /// final path of the UTF-8 path in <c>pointer</c>, and operation 3 the data directory, as UTF-8 into the
    /// <c>length</c> bytes at <c>data</c> and returns their full length, which may be larger. A failure returns a status
    /// in <c>context</c> and the system's error code in <c>value</c>, errno on Unix and <c>GetLastError</c> on Windows,
    /// and managed code raises the matching .NET exception. Nothing here raises a PostgreSQL error or allocates in a
    /// memory context.
    /// </remarks>
    internal const string Source = """

        #ifndef WIN32
        #ifdef __APPLE__
        #include <sys/mount.h>
        #else
        #include <sys/statvfs.h>
        #endif
        #endif

        #define ANKUS_FILE_SYSTEM_FAILED 1
        #define ANKUS_FILE_SYSTEM_MISSING 2
        #define ANKUS_FILE_SYSTEM_DENIED 3
        #define ANKUS_FILE_SYSTEM_TOO_LONG 4
        #define ANKUS_FILE_SYSTEM_NO_DATA_DIRECTORY 5
        #define ANKUS_FILE_SYSTEM_INVALID 6

        typedef struct AnkusFileSystemSpace
        {
            uint64 unit;
            uint64 blocks;
            uint64 free;
            uint64 available;
        } AnkusFileSystemSpace;

        /* Returns a system error and the kind of .NET exception it maps to, as .NET maps the same errors. */
        static void
        ankus_file_system_fail(AnkusMemoryResult *result, int64 error)
        {
            int status = ANKUS_FILE_SYSTEM_FAILED;
        #ifndef WIN32
            if (error == ENOENT || error == ENOTDIR)
                status = ANKUS_FILE_SYSTEM_MISSING;
            else if (error == EACCES || error == EPERM)
                status = ANKUS_FILE_SYSTEM_DENIED;
            else if (error == ENAMETOOLONG)
                status = ANKUS_FILE_SYSTEM_TOO_LONG;
        #else
            if (error == ERROR_FILE_NOT_FOUND || error == ERROR_PATH_NOT_FOUND || error == ERROR_INVALID_DRIVE ||
                error == ERROR_BAD_NETPATH || error == ERROR_BAD_NET_NAME)
                status = ANKUS_FILE_SYSTEM_MISSING;
            else if (error == ERROR_ACCESS_DENIED)
                status = ANKUS_FILE_SYSTEM_DENIED;
            else if (error == ERROR_FILENAME_EXCED_RANGE)
                status = ANKUS_FILE_SYSTEM_TOO_LONG;
        #endif
            result->context = status;
            result->value = (intptr_t) error;
        }

        /* Copies as much text as the managed buffer holds and returns its full length, so managed code can retry with a
         * larger buffer. */
        static void
        ankus_file_system_copy(AnkusMemoryRequest *request, AnkusMemoryResult *result, const char *text, size_t length)
        {
            if (request->data != 0)
                memcpy((void *) request->data, text, Min(length, (size_t) request->length));
            result->length = (uintptr_t) length;
        }

        #ifdef WIN32
        /* Converts NUL-terminated text in a code page to a wide string that the caller frees. */
        static wchar_t *
        ankus_file_system_wide(const char *text, UINT code_page, DWORD *error)
        {
            int length = MultiByteToWideChar(code_page, MB_ERR_INVALID_CHARS, text, -1, NULL, 0);
            wchar_t *wide;
            if (length <= 0)
            {
                *error = GetLastError();
                return NULL;
            }

            wide = malloc(sizeof(wchar_t) * (size_t) length);
            if (wide == NULL)
            {
                *error = ERROR_NOT_ENOUGH_MEMORY;
                return NULL;
            }

            if (MultiByteToWideChar(code_page, MB_ERR_INVALID_CHARS, text, -1, wide, length) != length)
            {
                *error = GetLastError();
                free(wide);
                return NULL;
            }

            return wide;
        }

        /* Copies a wide string to the managed buffer as UTF-8. */
        static void
        ankus_file_system_copy_wide(AnkusMemoryRequest *request, AnkusMemoryResult *result, const wchar_t *text)
        {
            int length = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, text, -1, NULL, 0, NULL, NULL);
            char *utf8;
            if (length <= 0)
            {
                ankus_file_system_fail(result, GetLastError());
                return;
            }

            utf8 = malloc((size_t) length);
            if (utf8 == NULL)
            {
                ankus_file_system_fail(result, ERROR_NOT_ENOUGH_MEMORY);
                return;
            }

            if (WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, text, -1, utf8, length, NULL, NULL) != length)
                ankus_file_system_fail(result, GetLastError());
            else
                ankus_file_system_copy(request, result, utf8, (size_t) length - 1);
            free(utf8);
        }

        /* Opens what a UTF-8 path names, following symbolic links, junctions and mount points to the file or directory
         * itself. */
        static HANDLE
        ankus_file_system_open(const char *path, DWORD *error)
        {
            wchar_t *wide = ankus_file_system_wide(path, CP_UTF8, error);
            HANDLE handle;
            if (wide == NULL)
                return INVALID_HANDLE_VALUE;
            handle = CreateFileW(wide, FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, NULL,
                OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, NULL);
            if (handle == INVALID_HANDLE_VALUE)
                *error = GetLastError();
            free(wide);
            return handle;
        }

        /* Gets an open file's final path in the given form, with room for one more character, for the caller to free. */
        static wchar_t *
        ankus_file_system_final_name(HANDLE handle, DWORD form, DWORD *error)
        {
            DWORD size = MAX_PATH;
            for (;;)
            {
                wchar_t *name = malloc(sizeof(wchar_t) * ((size_t) size + 1));
                DWORD length;
                if (name == NULL)
                {
                    *error = ERROR_NOT_ENOUGH_MEMORY;
                    return NULL;
                }

                length = GetFinalPathNameByHandleW(handle, name, size, form | FILE_NAME_NORMALIZED);
                if (length == 0)
                {
                    *error = GetLastError();
                    free(name);
                    return NULL;
                }

                if (length < size)
                    return name;
                free(name);
                size = length;
            }
        }
        #endif

        /* Reads the space of the file system that holds a path. */
        static void
        ankus_file_system_space(const char *path, AnkusFileSystemSpace *space, AnkusMemoryResult *result)
        {
        #if defined(__APPLE__)
            /* macOS's statvfs calls statfs and truncates its 64-bit block counts to 32 bits, which a volume over 16 TiB
             * exceeds, so this reads statfs itself. Its block size is the fundamental one that statvfs calls f_frsize. */
            struct statfs buffer;
            int status;
            while ((status = statfs(path, &buffer)) != 0 && errno == EINTR)
                ;
            if (status != 0)
            {
                ankus_file_system_fail(result, errno);
                return;
            }

            space->unit = buffer.f_bsize;
            space->blocks = buffer.f_blocks;
            space->free = buffer.f_bfree;
            space->available = buffer.f_bavail;
        #elif !defined(WIN32)
            struct statvfs buffer;
            int status;
            while ((status = statvfs(path, &buffer)) != 0 && errno == EINTR)
                ;
            if (status != 0)
            {
                ankus_file_system_fail(result, errno);
                return;
            }

            /* Block counts are in fragment units, as df counts them. */
            space->unit = buffer.f_frsize != 0 ? buffer.f_frsize : buffer.f_bsize;
            space->blocks = buffer.f_blocks;
            space->free = buffer.f_bfree;
            space->available = buffer.f_bavail;
        #else
            DWORD error = 0;
            HANDLE handle = ankus_file_system_open(path, &error);
            wchar_t *name;
            ULARGE_INTEGER available;
            ULARGE_INTEGER total;
            ULARGE_INTEGER free_bytes;
            if (handle == INVALID_HANDLE_VALUE)
            {
                ankus_file_system_fail(result, error);
                return;
            }

            /* DriveInfo keeps only a path's drive letter. The final path names the volume that holds the file itself,
             * however it was reached, and its GUID path names that volume alone. */
            name = ankus_file_system_final_name(handle, VOLUME_NAME_GUID, &error);
            if (name != NULL)
            {
                wchar_t *end = wcschr(name + 4, L'\\');
                if (end != NULL)
                    end[1] = L'\0';
            }
            else
            {
                /* A network share has no volume GUID, and its server answers for the directory itself, which may lie
                 * beneath a mount point on the server. */
                BY_HANDLE_FILE_INFORMATION information;
                name = ankus_file_system_final_name(handle, VOLUME_NAME_DOS, &error);
                if (name != NULL && GetFileInformationByHandle(handle, &information) &&
                    (information.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) == 0)
                {
                    wchar_t *last = wcsrchr(name, L'\\');
                    if (last != NULL)
                        last[1] = L'\0';
                }
                else if (name != NULL)
                {
                    /* GetDiskFreeSpaceExW needs a share's directory to end with a backslash. */
                    size_t length = wcslen(name);
                    if (length == 0 || name[length - 1] != L'\\')
                    {
                        name[length] = L'\\';
                        name[length + 1] = L'\0';
                    }
                }
            }

            CloseHandle(handle);
            if (name == NULL)
            {
                ankus_file_system_fail(result, error);
                return;
            }

            if (!GetDiskFreeSpaceExW(name, &available, &total, &free_bytes))
            {
                ankus_file_system_fail(result, GetLastError());
                free(name);
                return;
            }

            free(name);
            space->unit = 1;
            space->blocks = total.QuadPart;
            space->free = free_bytes.QuadPart;
            space->available = available.QuadPart;
        #endif
        }

        /* Resolves a path to the file or directory it names, through symbolic links, junctions and mount points. */
        static void
        ankus_file_system_resolve(AnkusMemoryRequest *request, AnkusMemoryResult *result, const char *path)
        {
        #ifndef WIN32
            char *resolved = realpath(path, NULL);
            if (resolved == NULL)
            {
                ankus_file_system_fail(result, errno);
                return;
            }

            ankus_file_system_copy(request, result, resolved, strlen(resolved));
            free(resolved);
        #else
            DWORD error = 0;
            HANDLE handle = ankus_file_system_open(path, &error);
            wchar_t *name;
            wchar_t *start;
            if (handle == INVALID_HANDLE_VALUE)
            {
                ankus_file_system_fail(result, error);
                return;
            }

            /* A drive letter or share names the path as users write it; a volume reached only through a GUID keeps that
             * form, which Windows also accepts. */
            name = ankus_file_system_final_name(handle, VOLUME_NAME_DOS, &error);
            if (name == NULL)
                name = ankus_file_system_final_name(handle, VOLUME_NAME_GUID, &error);
            CloseHandle(handle);
            if (name == NULL)
            {
                ankus_file_system_fail(result, error);
                return;
            }

            start = name;
            if (wcsncmp(name, L"\\\\?\\UNC\\", 8) == 0)
            {
                name[6] = L'\\';
                start = name + 6;
            }
            else if (wcsncmp(name, L"\\\\?\\", 4) == 0 && name[4] != L'\0' && name[5] == L':')
                start = name + 4;
            ankus_file_system_copy_wide(request, result, start);
            free(name);
        #endif
        }

        static void
        ankus_memory_file_system(AnkusMemoryRequest *request, AnkusMemoryResult *result)
        {
            const char *path = (const char *) request->pointer;
            if (request->flags == 3)
            {
                if (DataDir == NULL)
                {
                    result->context = ANKUS_FILE_SYSTEM_NO_DATA_DIRECTORY;
                    return;
                }

        #ifndef WIN32
                ankus_file_system_copy(request, result, DataDir, strlen(DataDir));
        #else
                {
                    /* PostgreSQL reads its paths in the ANSI code page on Windows. */
                    DWORD error = 0;
                    wchar_t *wide = ankus_file_system_wide(DataDir, CP_ACP, &error);
                    if (wide == NULL)
                    {
                        ankus_file_system_fail(result, error);
                        return;
                    }

                    ankus_file_system_copy_wide(request, result, wide);
                    free(wide);
                }
        #endif
                return;
            }

            if (path == NULL || path[0] == '\0' || (request->flags == 1 && request->data == 0) ||
                (request->flags != 1 && request->flags != 2))
            {
                result->context = ANKUS_FILE_SYSTEM_INVALID;
                return;
            }

            if (request->flags == 1)
                ankus_file_system_space(path, (AnkusFileSystemSpace *) request->data, result);
            else
                ankus_file_system_resolve(request, result, path);
        }

        """;
}
