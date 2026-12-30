/* A plugin's empty pointer followed: 0 is read and a write is dropped, as on an emulator (null_page.h says why and
 * how). Windows; elsewhere such a fault is still the end of the game.
 *
 * Only for a fault in recompiled code (the game's or a plugin's), at a guest address below 64 KB, and only while
 * plugins run: the unmodified game does not do this, so there it stays a crash with its report. A jump or a call
 * through an empty pointer stays one too: there is nothing to go on with.
 *
 * What it gives does not depend on the PC or on time, so two players with the same mods still have the same fight,
 * and a frame played again by the rollback gets the same.
 *
 * Each place in the code is said once in the log ("[null page] ..."), with how often they came at the end of it.
 * SSBU_NULL_PAGE=0: off (a crash, as before 0.6.5). =1: without plugins too. (Not an HLE of anything: named hle_ so
 * every build's runtime file pattern takes it.) */
#define _CRT_SECURE_NO_WARNINGS
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "host.h"
#include "null_page.h"

#ifdef _WIN32
#define SAID_MAX 256
#define TRAP_FLAG 0x100

static __thread struct {
    u8 *zeros;             /* two pages' worth, so that an access at the first one's end has somewhere to go */
    int stepping, reg, loads_it, wrote;
    u32 at;                /* the address, within the page */
    u64 was, moved;        /* the register, before and while */
} step;
static volatile LONG said_n;
static volatile LONG64 total;
static u64 said[SAID_MAX];

static int null_page_on(void) {
    static volatile int on = -1;
    if (on < 0) { const char *v = getenv("SSBU_NULL_PAGE"); on = !v || !*v ? 2 : *v != '0'; }
    return on == 2 ? rt_plugin_patches_on() : on;
}

static u64 *context_reg(CONTEXT *c, int n) {   /* (x86's numbers are CONTEXT's order: Rax Rcx Rdx Rbx Rsp Rbp Rsi Rdi R8..R15) */
    return (u64 *)&c->Rax + n;
}

/* (the handler of a fault: no lock and no heap but the page's own) */
static void say(CONTEXT *c, u64 guest, int write, u64 at) {
    LONG64 n = InterlockedIncrement64(&total);
    LONG have = said_n;
    for (LONG i = 0; i < have && i < SAID_MAX; i++) if (said[i] == c->Rip) return;
    LONG k = InterlockedIncrement(&said_n) - 1;
    if (k >= SAID_MAX) { said_n = SAID_MAX; return; }
    said[k] = c->Rip;
    char where[96];
    fprintf(stderr, "[null page] %s of address %#llx in %s: %s, the game goes on as on an emulator (%lld so far)\n", write ? "a write" : "a read",
            (unsigned long long)at, rt_describe(guest, where, sizeof where), write ? "dropped" : "0", (long long)n);
}

/* guest: the guest function the fault is in, 0 for code that is not the game's. 1: go on. */
int null_page_fault(EXCEPTION_POINTERS *e, u64 (*guest_at)(u64 pc)) {
    EXCEPTION_RECORD *r = e->ExceptionRecord;
    CONTEXT *c = e->ContextRecord;
    if (step.stepping) {   /* the instruction has run (or stopped at something else): the register back */
        u64 *reg = context_reg(c, step.reg);
        if (!step.loads_it || *reg == step.moved) *reg = step.was;
        if (step.wrote) memset(step.zeros + step.at, 0, 64);
        step.stepping = 0;
        c->EFlags &= ~TRAP_FLAG;
        if (r->ExceptionCode == EXCEPTION_SINGLE_STEP) return 1;
    }
    if (r->ExceptionCode != EXCEPTION_ACCESS_VIOLATION || r->NumberParameters < 2 || r->ExceptionInformation[0] > 1) return 0;
    u64 at = (u64)r->ExceptionInformation[1];
    if (at >= NULL_PAGE_SIZE || (c->EFlags & TRAP_FLAG) || !null_page_on()) return 0;
    u64 guest = guest_at(c->Rip);
    NullPageOp op;
    if (!guest || !null_page_decode((const u8 *)(uintptr_t)c->Rip, &op)) return 0;
    if (!step.zeros && !(step.zeros = VirtualAlloc(NULL, 2 * NULL_PAGE_SIZE, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE))) return 0;
    say(c, guest, r->ExceptionInformation[0] == 1, at);
    step.reg = op.reg; step.loads_it = op.loads_it; step.at = (u32)at; step.wrote = r->ExceptionInformation[0] == 1;
    step.was = *context_reg(c, op.reg);
    step.moved = step.was + (u64)(uintptr_t)step.zeros;   /* (the same offsets: an aligned access stays one) */
    *context_reg(c, op.reg) = step.moved;
    c->EFlags |= TRAP_FLAG;
    step.stepping = 1;
    return 1;
}
#endif
