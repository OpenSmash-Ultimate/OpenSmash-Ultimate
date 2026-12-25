/* A crash report's last part (Linux, host.c's on_fault, after the backtraces): the processor's registers, the guest's as
 * its code last wrote them down (before its last call or system call: inside a function the newer values are in the
 * processor's), and the memory they point to: the guest's stack from sp (0x80 bytes) and 32 bytes at each of x19 to x28,
 * a function's own values. The kernel copies that memory (process_vm_readv) or says no: a bad pointer is no second fault.
 * GUEST_OUT(fmt, ...) is the includer's. Takes no lock and no memory. */
#pragma once
#include <stdint.h>
#include <sys/syscall.h>
#include <sys/uio.h>
#include <unistd.h>

static void guest_bytes(const char *name, unsigned long long at, int words) {
    unsigned long long w[4];
    for (int i = 0; i < words; i += 4) {
        struct iovec to = {w, sizeof w}, from = {(void *)(uintptr_t)(at + 8ull * (unsigned)i), sizeof w};
        if (syscall(SYS_process_vm_readv, getpid(), &to, 1UL, &from, 1UL, 0UL) != (long)sizeof w) {
            if (!i) GUEST_OUT("  %s %#llx: cannot be read\n", name, at);
            return;
        }
        GUEST_OUT("  %s %#llx: %016llx %016llx %016llx %016llx\n", name, at + 8ull * (unsigned)i, w[0], w[1], w[2], w[3]);
    }
}

/* host: rax rbx rcx rdx rsi rdi rbp rsp r8 to r15; x: the guest's x0 to x30, or NULL (a thread that is not the game's) */
static void guest_report(const unsigned long long host[16], const unsigned long long *x, unsigned long long sp) {
    static const char *const H[16] = {"rax", "rbx", "rcx", "rdx", "rsi", "rdi", "rbp", "rsp", "r8", "r9", "r10", "r11", "r12", "r13", "r14", "r15"};
    GUEST_OUT("processor registers:\n");
    for (int i = 0; i < 16; i += 4)
        GUEST_OUT("  %s %llx  %s %llx  %s %llx  %s %llx\n", H[i], host[i], H[i + 1], host[i + 1], H[i + 2], host[i + 2], H[i + 3], host[i + 3]);
    if (!x) return;
    GUEST_OUT("guest registers (as of its code's last call):\n");
    for (int i = 0; i < 31; i++) GUEST_OUT("  x%d %llx%s", i, x[i], i % 4 == 3 ? "\n" : "");
    GUEST_OUT("  sp %llx\n", sp);
    GUEST_OUT("memory there:\n");
    guest_bytes("sp", sp, 16);
    for (int i = 19; i <= 28; i++) {
        char name[4] = {'x', (char)('0' + i / 10), (char)('0' + i % 10), 0};
        if (x[i] >= 0x10000) guest_bytes(name, x[i], 4);
    }
}
