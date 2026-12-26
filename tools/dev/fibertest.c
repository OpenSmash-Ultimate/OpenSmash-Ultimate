/* Offline checks of the guest fibers (runtime/hle_fiber.c): when a host fiber's stack is deleted, with and without savestates.
 * No game.
 *
 *   Windows: clang-cl /nologo /O1 tools\dev\fibertest.c /Febuild\fibertest.exe   (with cc.BASE_CFLAGS)
 *   Linux:   clang -O1 -I runtime/macos/include -I runtime/linux/include -I runtime tools/dev/fibertest.c runtime/linux/win32.c -lpthread -o build/fibertest
 *   macOS:   the same with runtime/macos/memory.c and runtime/macos/platform.c in place of -lpthread
 *
 *   fibertest
 *       coroutines made, run and finalized by the hundred: with no state alive one stack a slot; with one alive none deleted,
 *       a sweep doing nothing; the state freed, a few a sweep until one a slot is left; a coroutine a state holds put back as it
 *       was after its slot went to others and sweeps were asked for, and running on once the state is gone and the sweeps are
 *       through; a stack a thread stands on left alone though no slot has it, and gone once the thread has left it; four
 *       threads taking turns on the same coroutines with sweeps all along; SSBU_RB_FIBER_FREE=0 as before
 *       with states alive (a fight): those no state has go, a few a call, and exactly those; a long match of 24 states that move
 *       on, with loads, slots used again and new ones; one old state kept through all of it; more states than there is room for
 *
 * Exit code 0 when every check passes. tests/test_fiber_stacks.py builds and runs it. */
#include <stdarg.h>
#include <stdlib.h>
#include <string.h>
#define FIGHT_FULL 1000   /* (8000 in the game) */
#ifndef FIBER_C
#define FIBER_C "../../runtime/hle_fiber.c"
#endif
#include FIBER_C

/* ---- what hle_fiber.c needs from the rest of the runtime ---- */
_Noreturn void rt_fatal(const char *fmt, ...) {
    va_list a;
    va_start(a, fmt); printf("FATAL: "); vprintf(fmt, a); va_end(a);
    printf("\n"); fflush(stdout);
    exit(3);
}
int kernel_read64(u64 addr, u64 *out) { *out = ld64(addr); return 1; }
void fp_look(void *kthread, const char *where, u32 n) { (void)kthread; (void)where; (void)n; }
void f_710932f130_orig(Cpu *c) { (void)c; }
static void coroutine(Cpu *c);
GuestFn *rt_lookup(u64 a) { (void)a; return coroutine; }
#ifdef __APPLE__
void rt_upnp_remove(void) {}
#endif
#define CHECK(x) do { if (!(x)) { printf("failed: %s (line %d)\n", #x, __LINE__); fflush(stdout); exit(1); } } while (0)
#ifdef RT_MEMBASE
#define GUEST(p) ((u64)(uintptr_t)(p) - RT_MEMBASE)
#else
#define GUEST(p) ((u64)(uintptr_t)(p))
#endif
#define dispatch hle__ZN2nn2os6detail20DispatchFiberContextEPPNS1_22FiberContextForHorizonES4_

/* ---- a coroutine: its FiberType, its guest stack, and who runs it now ---- */
#define COS 512
typedef struct Co { u8 type[0x80]; _Alignas(16) u8 stack[0x400]; u64 *back; u32 id; int step; HANDLE stop; } Co;
static Co *crew;
static void start(Co *k, u32 id) {   /* nn::os::InitializeFiber */
    u64 frame = (GUEST(k->stack + sizeof k->stack) - FRAME) & ~15ull;
    memset(k->stack, 0, sizeof k->stack);
    st64(frame, id);
    st64(frame + 8, GUEST(k));             /* x19 */
    st64(frame + 8 * 12, 0x7100001000ull); /* x30 */
    st64(GUEST(k->type) + CONTEXT, frame);
    k->id = id; k->step = 0;
}
static __declspec(thread) Cpu *own;
static void run(Co *k, u64 *back) {   /* until it stops next */
    Cpu *c = own;
    k->back = back;
    c->x[0] = GUEST(back); c->x[1] = GUEST(k->type) + CONTEXT;
    dispatch(c);
}
static __declspec(noinline) void stop(Cpu *c, Co *k) {
    c->x[0] = GUEST(k->type) + CONTEXT; c->x[1] = GUEST(k->back);
    dispatch(c);
}
static void coroutine(Cpu *c) {
    Co *k = (Co *)RT_HOST(c->x[19]);
    volatile u32 mine[5000];   /* (20 KB of its host stack, looked at again at every step) */
    u32 id = k->id;
    CHECK(c->x[0] == id);
    for (int i = 0; i < 5000; i++) mine[i] = id * 31u + (u32)i;
    for (int step = 1;; step++) {
        k->step = step;
        if (k->stop) WaitForSingleObject(k->stop, INFINITE);
        stop(c, k);
        for (int i = 0; i < 5000; i++) CHECK(mine[i] == id * 31u + (u32)i);
        CHECK(k->id == id);
    }
}
static void finalize(Co *k) { Cpu c = {0}; c.x[0] = GUEST(k->type); hle_wrap_710932f130(&c); }
static u64 main_back;
static u32 next_id = 1;
static void churn(int n) {   /* n coroutines one after another, two steps each */
    for (int i = 0; i < n; i++) { Co *k = &crew[COS - 1]; start(k, next_id++); run(k, &main_back); run(k, &main_back); finalize(k); }
}
static void *save(void) {
    u64 bytes, live[1]; u32 suspended, in_use; volatile u64 here;
    live[0] = (u64)(uintptr_t)&here;
    rb_keep_fibers = 1;
    return fiber_rb_save(&bytes, &suspended, live, 1, &in_use);
}
static void load(void *s) { u32 skipped; u64 live[1]; volatile u64 here; live[0] = (u64)(uintptr_t)&here; fiber_rb_load(s, live, 1, &skipped); CHECK(!skipped); }
static u32 alive(void) { u32 n; u64 a, b; fiber_host_counts(&n, &a, &b); return n; }
static u32 sweep_all(void) { u32 all = 0; for (int i = 0; sweep_due; i++) { u32 n = fiber_rb_sweep(64); CHECK(n <= 64 && i < 1000); all += n; } return all; }

/* ---- a fight: states alive ---- */
static int there(const Host *h, u64 made_no) { for (u32 i = 0; i < nhosts; i++) if (hosts[i] == h) return h->made_no == made_no; return 0; }
static u32 drain(void) {   /* all that can go with the states alive */
    u32 all = 0;
    for (u32 still = 0; still <= nhosts / 256 + 1;) { u32 n = fiber_rb_sweep_states(8); CHECK(n <= 8); all += n; still = n ? 0 : still + 1; }
    return all;
}
#define FIGHT 48   /* coroutines */
#define KEPT 24
typedef struct Shot { FSnap *s; Co co[FIGHT]; u8 used[FIGHT]; u64 back; u64 made_no[COS]; } Shot;
static Shot *ring[KEPT + 1]; static u32 nring;
static u8 used[FIGHT];
static Shot *shoot(void) {
    Shot *x = _aligned_malloc(sizeof *x, 64);
    CHECK(x);
    memcpy(x->co, crew, sizeof x->co); memcpy(x->used, used, sizeof used); x->back = main_back;
    x->s = save();
    CHECK(x->s->fib_count <= COS);
    for (u32 i = 0; i < x->s->fib_count; i++) x->made_no[i] = x->s->v[i].f.made ? x->s->v[i].f.made->made_no : 0;
    return x;
}
static void drop(Shot *x) { fiber_rb_free(x->s); _aligned_free(x); }
static void whole(const Shot *x) { for (u32 i = 0; i < x->s->fib_count; i++) if (x->s->v[i].f.made) CHECK(there(x->s->v[i].f.made, x->made_no[i])); }
static int has(const Shot *x, const Host *h) { for (u32 i = 0; i < x->s->fib_count; i++) if (x->s->v[i].f.made == h) return 1; return 0; }
static void fight(int frames, int hold_first) {
    u32 r = 12345, gone = 0, loads = 0, most = 0, slots = fib_count;
#define RND(n) ((r = r * 1664525u + 1013904223u) >> 8) % (n)
    memset(used, 0, sizeof used);
    for (int f = 0; f < frames; f++) {
        if (nring < 2 || RND(4)) {   /* (not every frame has a state) */
            if (nring == KEPT) { u32 at = hold_first ? 1 : 0; drop(ring[at]); nring--; memmove(ring + at, ring + at + 1, sizeof *ring * (nring - at)); }
            ring[nring++] = shoot();
        }
        u32 busy_now = 4 + (u32)f * (FIGHT - 4) / (u32)frames;   /* (more and more of them: new slots all along) */
        for (int i = 0; i < 8; i++) {
            Co *k = &crew[RND(busy_now)]; u8 *u = &used[k - crew];
            if (!*u) { start(k, next_id++); *u = 1; }
            int was = k->step;
            run(k, &main_back);
            CHECK(k->step == was + 1);
            if (RND(3) == 0) { finalize(k); *u = 0; }
        }
        gone += fiber_rb_sweep_states(2);
        if (RND(5) == 0) {   /* a rollback */
            u32 at = RND(nring);
            while (nring > at + 1) drop(ring[--nring]);   /* (what came after it never was) */
            Shot *x = ring[at];
            whole(x);
            memcpy(crew, x->co, sizeof x->co); memcpy(used, x->used, sizeof used); main_back = x->back;
            load(x->s); loads++;
            for (u32 i = 0; i < FIGHT; i++) if (used[i] && RND(2)) { int was = crew[i].step; run(&crew[i], &main_back); CHECK(crew[i].step == was + 1); }
        }
        if (nhosts > most) most = nhosts;
        if (f % 16 == 0) {   /* those states have, and no others */
            gone += drain();
            for (u32 i = 0; i < nring; i++) whole(ring[i]);
            for (u32 i = 0; i < nhosts; i++) if (!host_named(hosts[i])) { int n = 0; for (u32 q = 0; q < nring; q++) n += has(ring[q], hosts[i]); CHECK(n); }
        }
    }
    CHECK(loads > (u32)frames / 8 && gone > (u32)frames && fib_count > slots + 8);
    CHECK(most < fib_count * (KEPT + 1));
    while (nring) drop(ring[--nring]);
    sweep_all();
    CHECK(alive() <= fib_count);
    for (u32 i = 0; i < FIGHT; i++) if (used[i]) { run(&crew[i], &main_back); finalize(&crew[i]); }
}

/* ---- a second thread, for a stack it stands on ---- */
static HANDLE go_on, in_it;
static DWORD WINAPI stander(void *arg) {
    static Cpu c; u64 back = 0;
    own = &c; (void)arg;
    start(&crew[1], 7001); run(&crew[1], &back);   /* (this thread a fiber, its slot there, before the state) */
    SetEvent(in_it); WaitForSingleObject(go_on, INFINITE);
    start(&crew[2], 7002); run(&crew[2], &back);   /* (stops inside, on its host stack) */
    CHECK(crew[2].step == 1);
    SetEvent(in_it);
    return 0;
}
/* ---- four threads on the same coroutines ---- */
static SRWLOCK pool_lock = SRWLOCK_INIT;
static u32 pool[COS]; static u32 npool;
static volatile LONG busy, turns;
static DWORD WINAPI worker(void *arg) {
    Cpu *c = _aligned_malloc(sizeof *c, 64);
    u64 *back = calloc(1, sizeof *back);
    u32 r = (u32)(uintptr_t)arg * 2654435761u + 1;
    memset(c, 0, sizeof *c); own = c;
    for (int i = 0; i < 6000; i++) {
        r = r * 1664525u + 1013904223u;
        AcquireSRWLockExclusive(&pool_lock);
        u32 at = (r >> 8) % npool, k = pool[at];
        pool[at] = pool[--npool];
        ReleaseSRWLockExclusive(&pool_lock);
        run(&crew[k], back);
        if (r % 3 == 0) { finalize(&crew[k]); start(&crew[k], (u32)InterlockedIncrement(&turns) + 100000); }
        AcquireSRWLockExclusive(&pool_lock);
        pool[npool++] = k;
        ReleaseSRWLockExclusive(&pool_lock);
    }
    InterlockedDecrement(&busy);
    return 0;
}

int main(void) {
    static Cpu c;
    own = &c;
    setvbuf(stdout, NULL, _IONBF, 0);
    crew = _aligned_malloc(sizeof *crew * COS, 64);
    CHECK(crew); memset(crew, 0, sizeof *crew * COS);
    CHECK(sweep_ms_most == 2.0); sweep_ms_most = 1e9;    /* (how many go in a step: not by this PC's speed) */

    /* no state: a slot's stack is deleted as the slot is used again */
    churn(300);
    CHECK(alive() == 1);
    CHECK(!sweep_due && !fiber_rb_sweep(64));

    /* a state alive: none is; freed: a few at a time, until each slot has one */
    void *s = save();
    churn(300);
    CHECK(alive() == 301 && fiber_rb_sweep(64) == 0 && alive() == 301);
    void *s2 = save();
    fiber_rb_free(s);
    CHECK(fiber_rb_sweep(64) == 0 && alive() == 301);   /* (another one still) */
    fiber_rb_free(s2);
    CHECK(fiber_rb_sweep(64) == 64 && alive() == 237);
    sweep_ms_most = 0; CHECK(fiber_rb_sweep(64) == 8 && fiber_rb_sweep(3) == 3 && alive() == 226); sweep_ms_most = 1e9;   /* (the time over: eight, no more) */
    CHECK(sweep_all() == 225 && alive() == 1);
    { u32 n; u64 back, bytes; fiber_host_counts(&n, &back, &bytes); CHECK(back == 300 && bytes > 300ull * 20000 && bytes < 300ull * 400000); }
    churn(300);                                          /* (a state was made once: no matter now) */
    CHECK(alive() == 1);

    /* a coroutine in a state: its slot to others, sweeps asked for, and it comes back as it was */
    start(&crew[0], 5000); run(&crew[0], &main_back); run(&crew[0], &main_back);
    static Co was; was = crew[0];
    u64 was_back = main_back;
    s = save();
    run(&crew[0], &main_back); CHECK(crew[0].step == 3);
    finalize(&crew[0]);
    churn(100);
    CHECK(fiber_rb_sweep(64) == 0);
    crew[0] = was; main_back = was_back; load(s);         /* (guest memory back, as a load does) */
    CHECK(fiber_rb_sweep(64) == 0);
    run(&crew[0], &main_back); CHECK(crew[0].step == 3);
    fiber_rb_free(s);
    CHECK(sweep_all() >= 100 && alive() <= fib_count);
    run(&crew[0], &main_back); CHECK(crew[0].step == 4);   /* (the slot's own stack stayed) */

    /* the same in a fight: a state alive throughout */
    finalize(&crew[0]); start(&crew[0], 5100); run(&crew[0], &main_back); run(&crew[0], &main_back);
    was = crew[0]; was_back = main_back;
    s = save();
    { Host *h = crew[0].step == 2 ? by_token(ld64(GUEST(crew[0].type) + CONTEXT))->made : NULL; u64 no = h->made_no; u32 first = alive();
      CHECK(!drain() && alive() == first);
      run(&crew[0], &main_back); finalize(&crew[0]);
      churn(100);                                        /* (its slot to a hundred others: made and let go since the state) */
      CHECK(alive() == first + 100);
      CHECK(fiber_rb_sweep_states(2) == 2 && fiber_rb_sweep_states(100) == 8);
      CHECK(drain() == 89 && alive() == first + 1 && there(h, no));   /* (the slot's own of now stays, and the state's) */
      void *later = save();
      churn(10);
      CHECK(drain() == 9 && alive() == first + 2);       /* (one the later state has) */
      fiber_rb_free(later);
      CHECK(drain() == 1 && alive() == first + 1);       /* (no later one than its last) */
      crew[0] = was; main_back = was_back; load(s);
      CHECK(drain() == 1 && alive() == first && there(h, no));   /* (made after the state it is back at) */
      run(&crew[0], &main_back); CHECK(crew[0].step == 3);
      fight_free_want = 0; churn(20); CHECK(!drain()); fight_free_want = 1;
      void *many[SNAPS_MAX + 5];                         /* (more than there is room for: nothing goes while one of those is alive) */
      for (int i = 0; i < SNAPS_MAX + 5; i++) many[i] = save();
      churn(20); CHECK(!drain());
      for (int i = 0; i < SNAPS_MAX + 5; i++) fiber_rb_free(many[(i * 7) % (SNAPS_MAX + 5)]);
      CHECK(!snaps_more && nsnaps_no == 1 && fsnaps == 1 && drain() >= 38);
      drain();                                           /* the share of a fight's frame, by how many wait and whether it has a rollback */
      static const u32 want[][3] = { {0, 2, 0}, {128, 2, 0}, {129, 4, 0}, {512, 4, 0}, {513, 8, 0}, {FIGHT_FULL, 8, 0}, {FIGHT_FULL + 1, 8, 8} };
      for (u32 i = 0; i < sizeof want / sizeof *want; i++) CHECK(fight_share(want[i][0], 0) == want[i][1] && fight_share(want[i][0], 1) == want[i][2]);
      { u32 base = alive(), quiet = 0;
        churn(700); CHECK(alive() == base + 700);
        CHECK(!fiber_rb_sweep_fight(1) && fiber_rb_sweep_fight(0) == 8);
        while (alive() > fib_count + 512) { CHECK(fiber_rb_sweep_fight(0) == 8 && ++quiet < 100); }
        CHECK(fiber_rb_sweep_fight(0) == 4 && !fiber_rb_sweep_fight(1));
        while (alive() > fib_count + 128) CHECK(fiber_rb_sweep_fight(0) == 4);
        CHECK(fiber_rb_sweep_fight(0) == 2);
        churn(300); fight_scale_want = 0; CHECK(fiber_rb_sweep_fight(0) == 2 && !fiber_rb_sweep_fight(1)); fight_scale_want = 1;
        drain(); CHECK(alive() <= base + 1); CHECK(there(h, no)); }
      { u32 base = alive(), low = 0;                     /* the valve: every frame with a rollback */
        churn(FIGHT_FULL + 200); CHECK(alive() == base + FIGHT_FULL + 200);
        while (fiber_rb_sweep_fight(1)) CHECK(++low < 1000);
        CHECK(low >= 20 && alive() <= fib_count + FIGHT_FULL && alive() + 8 > fib_count + FIGHT_FULL && fight_now.busy >= 180);
        for (int i = 0; i < 3000 && alive() > fib_count + 128; i++) fiber_rb_sweep_fight(0);
        CHECK(alive() <= fib_count + 128); drain(); CHECK(there(h, no)); }
      fiber_rb_free(s);
      sweep_all(); CHECK(alive() <= fib_count); }
    run(&crew[0], &main_back); CHECK(crew[0].step == 4);
    finalize(&crew[0]);
    fight(1500, 0);
    fight(600, 1);

    /* a load alone leaves one behind: a new slot's, the state freed, nothing made since */
    CHECK(!sweep_due);
    nspare = 0;
    s = save();
    start(&crew[3], 5200); run(&crew[3], &main_back);
    load(s); fiber_rb_free(s);
    CHECK(sweep_due && sweep_all() == 1);

    /* a thread on a stack that no slot has any more */
    go_on = CreateEventA(NULL, 0, 0, NULL); in_it = CreateEventA(NULL, 0, 0, NULL);
    HANDLE leave = CreateEventA(NULL, 0, 0, NULL), t = CreateThread(NULL, 0, stander, NULL, 0, NULL);
    CHECK(t);
    WaitForSingleObject(in_it, INFINITE);
    nspare = 0;                                          /* (a slot of its own for the second one, made after the state) */
    s = save();
    crew[2].stop = leave;
    SetEvent(go_on);
    while (*(volatile int *)&crew[2].step != 1) Sleep(1);
    Sleep(20);
    load(s);                                             /* (a real load is refused there: fiber_rb_check) */
    drain();
    { int on = 0; for (u32 i = 0; i < nhosts; i++) on += !host_named(hosts[i]) && hosts[i]->on; CHECK(on == 1); }
    fiber_rb_free(s);
    u32 with = alive();
    sweep_all();
    CHECK(alive() >= 1 && !sweep_due);
    { int there = 0; for (u32 i = 0; i < nhosts; i++) there += !host_named(hosts[i]); CHECK(there == 1); }
    SetEvent(leave);
    WaitForSingleObject(in_it, INFINITE); WaitForSingleObject(t, INFINITE);
    CHECK(sweep_due && sweep_all() == 1 && alive() < with);

    /* threads taking turns on the same coroutines, states coming and going, sweeps all along */
    for (u32 i = 0; i < 40; i++) { start(&crew[10 + i], 9000 + i); pool[npool++] = 10 + i; }
    busy = 4;
    HANDLE w[4];
    for (int i = 0; i < 4; i++) { w[i] = CreateThread(NULL, 0, worker, (void *)(uintptr_t)(i + 1), 0, NULL); CHECK(w[i]); }
    u32 all = 0, in_fight = 0;
    for (u32 i = 0; busy; i++) {
        static struct { Host *h; u64 no; } own_then[COS];   /* (a state's hold on the stacks alone: a real one needs the threads held) */
        AcquireSRWLockExclusive(&lock);
        u64 no = snap_in(); u32 slots = fib_count;
        for (u32 k = 0; k < slots; k++) { own_then[k].h = fibs[k]->made; own_then[k].no = own_then[k].h ? own_then[k].h->made_no : 0; }
        ReleaseSRWLockExclusive(&lock);
        for (u32 k = 0; k < 6; k++) { in_fight += fiber_rb_sweep_states(8); if (k % 3 == i % 3) Sleep(1); }
        AcquireSRWLockExclusive(&lock);
        for (u32 k = 0; k < slots; k++) if (own_then[k].h) CHECK(there(own_then[k].h, own_then[k].no));
        snap_out(no);
        ReleaseSRWLockExclusive(&lock);
        for (int k = 0; k < 8; k++) all += fiber_rb_sweep(64);
    }
    for (int i = 0; i < 4; i++) WaitForSingleObject(w[i], INFINITE);
    all += sweep_all();
    CHECK(turns > 4000 && all + in_fight > 500 && in_fight > 50);
    CHECK(alive() <= fib_count && fib_count < 200);
    for (u32 i = 0; i < nhosts; i++) CHECK(host_named(hosts[i]) && !hosts[i]->on);
    for (u32 i = 0; i < 40; i++) run(&crew[10 + i], &main_back);

    /* the old way: never again once a state was made */
    u32 before = alive();
    fiber_free_want = 0;
    s = save(); churn(50); fiber_rb_free(s); churn(50);
    CHECK(fiber_rb_sweep(64) == 0 && alive() >= before + 99);
    puts("ok");
    return 0;
}
