/* Opening a file of the installation that something else may hold for a moment (an antivirus scan, a backup, the program
 * that stores files smaller): tried again while Windows says so, for at most `wait_ms`. A tester's fight stopped because
 * a fighter's image, there since the installation, could not be opened once ("cannot open ... reloc.bin", 24/12), and
 * nothing said why. INVALID_HANDLE_VALUE with the system's error when it cannot. */
#ifndef SSBU_HOST_OPEN_H
#define SSBU_HOST_OPEN_H
#include <windows.h>

static inline HANDLE host_open_patient(const char *path, DWORD access, DWORD wait_ms, int denied_too) {
    for (DWORD wait = 1, spent = 0;; spent += wait, wait = wait < 64 ? wait * 2 : 64) {
        HANDLE h = CreateFileA(path, access, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, NULL, OPEN_EXISTING, 0, NULL);
        DWORD e = h == INVALID_HANDLE_VALUE ? GetLastError() : 0;
        /* (32, 33: ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION; 5: ERROR_ACCESS_DENIED, also a file about to be deleted) */
        if (h != INVALID_HANDLE_VALUE || spent >= wait_ms || !(e == 32 || e == 33 || (denied_too && e == 5))) {
            if (h == INVALID_HANDLE_VALUE) SetLastError(e);
            return h;
        }
        Sleep(wait);
    }
}
static inline const char *host_open_why(DWORD e) {
    return e == 2 || e == 3 ? "the file is not there" : e == 32 || e == 33 ? "another program holds it" :
           e == 5 ? "no permission to read it, or a security program stops it" : e == 4 ? "too many files are open" : "see the number";
}
#endif
