"""Listing a folder of many files on Windows: os.listdir's and os.walk's results, without asking for short names.

os.listdir, os.scandir, os.walk and glob ask Windows for every file's old 8.3 name too (FindFirstFileW). That is usually free,
but in one install's dump\\shadercache (66,773 files) it took 203 s of processor time, every time, and 0.2 s without those names.
Why that folder is slow is not known: the same names in a new folder are quick both ways. So what lists dump, dump\\shadercache
or the build folders asks here: no short names (FindExInfoBasic), many names at a time (FIND_FIRST_EX_LARGE_FETCH).
tools/install_opensmash.ps1 (Get-FolderBytes) and runtime/find_files.h do the same. Elsewhere than on Windows: os.listdir and
os.walk themselves."""
import os
import sys

DIRECTORY, REPARSE_POINT = 0x10, 0x400
SYMLINK = 0xA000000C   # (IO_REPARSE_TAG_SYMLINK)

if sys.platform == "win32":
    import ctypes
    from ctypes import wintypes

    _k32 = ctypes.WinDLL("kernel32", use_last_error=True)
    _first, _next, _close = _k32.FindFirstFileExW, _k32.FindNextFileW, _k32.FindClose
    _first.argtypes = [wintypes.LPCWSTR, ctypes.c_int, ctypes.c_void_p, ctypes.c_int, ctypes.c_void_p, wintypes.DWORD]
    _first.restype = wintypes.HANDLE
    _next.argtypes, _next.restype = [wintypes.HANDLE, ctypes.c_void_p], wintypes.BOOL
    _close.argtypes, _close.restype = [wintypes.HANDLE], wintypes.BOOL
    _INVALID = ctypes.c_void_p(-1).value
    _BASIC, _LARGE_FETCH = 1, 2
    _FILE_NOT_FOUND, _NO_MORE_FILES = 2, 18

    def entries(path):
        """[(name, attributes, reparse tag or 0)] of a folder, in the order Windows gives; OSError as os.listdir raises it."""
        path = os.fspath(path)
        if isinstance(path, bytes):
            path = os.fsdecode(path)
        path = path or "."
        pattern = path + ("*" if path[-1] in "\\/:" else "\\*")
        data = wintypes.WIN32_FIND_DATAW()
        ref = ctypes.byref(data)
        h = _first(pattern, _BASIC, ref, 0, None, _LARGE_FETCH)
        if h is None or h == _INVALID:
            error = ctypes.get_last_error()
            if error == _FILE_NOT_FOUND:   # (an empty drive: no "." there)
                return []
            raise OSError(None, ctypes.FormatError(error), path, error)
        out = []
        try:
            while True:
                name = data.cFileName
                if name not in (".", ".."):
                    attributes = data.dwFileAttributes
                    out.append((name, attributes, data.dwReserved0 if attributes & REPARSE_POINT else 0))
                if not _next(h, ref):
                    error = ctypes.get_last_error()
                    if error != _NO_MORE_FILES:
                        raise OSError(None, ctypes.FormatError(error), path, error)
                    return out
        finally:
            _close(h)

    def listdir(path):
        """os.listdir(path)."""
        return [name for name, _attributes, _tag in entries(path)]

    def walk(top):
        """os.walk(top): folders before what is in them (the list of folders may be cut in place), symbolic links not
        followed (junctions are, as there), a folder that can't be read left out."""
        try:
            found = entries(top)
        except OSError:
            return
        dirs = [n for n, a, _tag in found if a & DIRECTORY]
        links = {n for n, a, tag in found if a & DIRECTORY and tag == SYMLINK}
        yield top, dirs, [n for n, a, _tag in found if not a & DIRECTORY]
        for n in dirs:
            if n not in links:
                yield from walk(os.path.join(top, n))
else:
    listdir, walk = os.listdir, os.walk
