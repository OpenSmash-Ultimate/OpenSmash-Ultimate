"""Runs a program on an empty desktop of its own and shows that desktop while it runs (Windows).

A machine that was never signed in to shows its first sign-in pages over every other window; there they are not.
Usage: python own_desktop.py program [argument ...]    (what it prints comes out here)
"""
import ctypes
import msvcrt
import subprocess
import sys
from ctypes import wintypes as w


class StartupInfo(ctypes.Structure):
    _fields_ = [("cb", w.DWORD), ("reserved", w.LPWSTR), ("desktop", w.LPWSTR), ("title", w.LPWSTR)] + [
        (n, w.DWORD) for n in ("x", "y", "width", "height", "columns", "rows", "fill", "flags")] + [
        ("show", w.WORD), ("reserved_size", w.WORD), ("reserved_data", ctypes.c_void_p),
        ("stdin", w.HANDLE), ("stdout", w.HANDLE), ("stderr", w.HANDLE)]


class ProcessInfo(ctypes.Structure):
    _fields_ = [("process", w.HANDLE), ("thread", w.HANDLE), ("pid", w.DWORD), ("tid", w.DWORD)]


def main(command):
    user = ctypes.WinDLL("user32", use_last_error=True)
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    user.CreateDesktopW.restype = user.OpenInputDesktop.restype = w.HANDLE
    user.CreateDesktopW.argtypes = [w.LPCWSTR, w.LPCWSTR, ctypes.c_void_p, w.DWORD, w.DWORD, ctypes.c_void_p]
    user.SwitchDesktop.argtypes = [w.HANDLE]
    kernel.CreateProcessW.argtypes = [w.LPCWSTR, w.LPWSTR, ctypes.c_void_p, ctypes.c_void_p, w.BOOL, w.DWORD,
                                      ctypes.c_void_p, w.LPCWSTR, ctypes.POINTER(StartupInfo), ctypes.POINTER(ProcessInfo)]
    kernel.WaitForSingleObject.argtypes = [w.HANDLE, w.DWORD]
    kernel.GetExitCodeProcess.argtypes = [w.HANDLE, ctypes.POINTER(w.DWORD)]
    kernel.SetHandleInformation.argtypes = [w.HANDLE, w.DWORD, w.DWORD]

    def checked(value):
        if not value:
            raise ctypes.WinError(ctypes.get_last_error())
        return value

    before = checked(user.OpenInputDesktop(0, False, 0x10000000))  # (GENERIC_ALL)
    own = checked(user.CreateDesktopW("OpenSmashTests", None, None, 0, 0x10000000, None))
    out = msvcrt.get_osfhandle(sys.stdout.fileno())
    checked(kernel.SetHandleInformation(out, 1, 1))  # (the program inherits it)
    start = StartupInfo(cb=ctypes.sizeof(StartupInfo), desktop="OpenSmashTests", flags=0x100, stdout=out, stderr=out)
    process = ProcessInfo()
    checked(user.SwitchDesktop(own))
    try:
        checked(kernel.CreateProcessW(None, ctypes.create_unicode_buffer(subprocess.list2cmdline(command)), None, None,
                                      True, 0x08000000, None, None, start, process))  # (CREATE_NO_WINDOW)
        kernel.WaitForSingleObject(process.process, 0xFFFFFFFF)
        code = w.DWORD()
        checked(kernel.GetExitCodeProcess(process.process, code))
        return code.value
    finally:
        user.SwitchDesktop(before)


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
