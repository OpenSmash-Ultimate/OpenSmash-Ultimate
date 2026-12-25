/* Windows: the C library's copies and fills without 32-byte registers (included once by the program, runtime/host.c, and
 * once by the game library, tools/game_dll.py: each has a C library of its own).
 *
 * In a rollback fight a page of the game's memory nobody wrote since the last save is read-only; the first write to it faults,
 * rb's handler opens it, and the write goes again. On a Ryzen 5 3600 with Windows 11 the registers Windows then gives back can
 * lack the upper halves of ymm0-15: its record says "not in use" of them, before any handler of ours or of a driver has run
 * (tests of 25/12: 2 of 5 fights, at the first write of one memmove). So a copy that had its bytes in them wrote zeros, a list of
 * the stage's shapes got empty entries, and the game crashed (main+0x523a80). The lower halves were right in every fault looked
 * at. Nothing brings the lost bytes back in the handler, so nothing that writes the game's memory may keep data there: the
 * compiler's own 32-byte moves are off (tools/cc.py, NARROW), and so are the C library's, by the variable its memcpy, memmove and
 * memset go by (2: SSE4.2, 3: AVX). Its other readers only ask for 2 or more, or search strings.
 * SSBU_UPPER_HALVES=1: as before (at the build for the compiler's, at the start for these). */
#if defined(_WIN32) && defined(_M_X64)
extern int __isa_available;
__declspec(dllimport) unsigned long __stdcall GetEnvironmentVariableA(const char *, char *, unsigned long);   /* (the game library has no windows.h) */
static int __cdecl upper_halves_start(void) {
    char v[8];
    unsigned long n = GetEnvironmentVariableA("SSBU_UPPER_HALVES", v, sizeof v);
    if (!(n && n < sizeof v && v[0] != '0') && __isa_available > 2) __isa_available = 2;
    return 0;
}
#pragma section(".CRT$XIU", long, read)
__declspec(allocate(".CRT$XIU")) __attribute__((used)) static int (__cdecl *const upper_halves_entry)(void) = upper_halves_start;
#endif
