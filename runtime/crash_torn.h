/* A fault while a crash is being reported (Linux, host.c's on_fault): most often the walk of a stack that is itself what
 * the crash ruined. The report then ended empty and the game without a word. What is said here instead: the first fault's
 * signal, place and address as they came, its stack's words, and which program or library lies where, so that the places
 * can be named afterwards. Nothing here follows a pointer of the ruined stack (the kernel copies it, or says no), and
 * nothing takes a lock or memory. A file's name only, never its folder (the player's name is in it). */
#pragma once
#include <fcntl.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/syscall.h>
#include <sys/uio.h>
#include <unistd.h>

typedef struct TornFault { unsigned long long pc, addr, sp, bp; int sig; } TornFault;

static void torn_say(int fd, int fd2, const char *s, size_t n) {
    if (write(fd, s, n) < 0) { }
    if (fd2 >= 0 && write(fd2, s, n) < 0) { }
}

/* one line of /proc/self/maps: said when it is code, or holds one of the first fault's places */
static void torn_map(int fd, int fd2, char *line, const TornFault *f) {
    unsigned long long lo, hi, off;
    char mode[8], out[320];
    if (sscanf(line, "%llx-%llx %7s %llx", &lo, &hi, mode, &off) != 4) return;
#define TORN_IN(x) ((x) >= lo && (x) < hi)
    if (!strchr(mode, 'x') && !TORN_IN(f->pc) && !TORN_IN(f->addr) && !TORN_IN(f->sp) && !TORN_IN(f->bp)) return;
#undef TORN_IN
    const char *name = strchr(line, '/') ? strrchr(line, '/') + 1 : strchr(line, '[');
    int n = snprintf(out, sizeof out, "  %llx-%llx %s %llx %.200s\n", lo, hi, mode, off, name ? name : "");
    if (n > 0) torn_say(fd, fd2, out, (size_t)n < sizeof out ? (size_t)n : sizeof out - 1);
}

/* fd, and fd2 unless it is -1. pc, sig, addr: the second fault, which ended the report. */
static void torn_report(int fd, int fd2, const TornFault *f, int thread, unsigned long long pc, int sig, unsigned long long addr, const char *commit) {
    char b[2048], line[512];
    unsigned long long w[64];
    struct iovec to = {w, sizeof w}, from = {(void *)(uintptr_t)f->sp, sizeof w};
    int k = snprintf(b, sizeof b, "\n*** host exception (signal %d) at host pc %#llx, address %#llx, sp %#llx, bp %#llx, thread %d\n"
                     "its report failed: signal %d at host pc %#llx, address %#llx\nbuild commit: %.60s\n",
                     f->sig, f->pc, f->addr, f->sp, f->bp, thread, sig, pc, addr, commit ? commit : "not known");
    torn_say(fd, fd2, b, (size_t)k);
    long got = syscall(SYS_process_vm_readv, getpid(), &to, 1UL, &from, 1UL, 0UL);
    k = snprintf(b, sizeof b, got > 0 ? "stack from sp:" : "stack from sp: cannot be read");
    for (long i = 0; i < got / 8; i++) k += snprintf(b + k, sizeof b - (size_t)k, " %llx", w[i]);   /* (64 words of 17 at most: they fit) */
    k += snprintf(b + k, sizeof b - (size_t)k, "\nwhat lies where (start-end, mode, offset in the file, file):\n");
    torn_say(fd, fd2, b, (size_t)k);
    int m = open("/proc/self/maps", O_RDONLY | O_CLOEXEC);
    size_t n = 0;
    for (ssize_t r; m >= 0 && (r = read(m, b, sizeof b)) > 0; )
        for (ssize_t i = 0; i < r; i++) {
            if (b[i] != '\n') { if (n < sizeof line - 1) line[n++] = b[i]; continue; }
            line[n] = 0; n = 0;
            torn_map(fd, fd2, line, f);
        }
    if (m >= 0) close(m);
}

/* Tests: a write to address 0x10 from a function whose frame pointer is ruined and which says its caller is found by it:
 * walking this stack reads address 0x1008. */
void torn_test(void);
__asm__(".text\n.type torn_test, @function\ntorn_test:\n\t.cfi_startproc\n\t.cfi_def_cfa %rbp, 16\n\tmovl $0x1000, %ebp\n\tmovl $0, 0x10\n\tud2\n\t.cfi_endproc\n.size torn_test, .-torn_test\n");
