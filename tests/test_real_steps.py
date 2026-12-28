"""Motion between frames = real (runtime/hle_frame_rate.c, native_frame): the game steps every picture by a part of a frame. On
a copy of its scheduler and of its own slow motion's counters: 60 whole frames a second at every rate, through a pause inside a
frame, a slow motion of the game's own, late pictures and a fight left; and training's 2/3 speed is 2/3 (40), not made up."""
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
CLANG = shutil.which('clang')
HOST = r"""#pragma once
#include <stdint.h>
#include <stddef.h>
#include <pthread.h>
#include <semaphore.h>
#include <time.h>
#include <unistd.h>
typedef uint8_t u8; typedef uint16_t u16; typedef uint32_t u32; typedef uint64_t u64; typedef int16_t i16; typedef int32_t i32; typedef int64_t i64; typedef float f32;
typedef long LONG; typedef long long LONG64; typedef unsigned long DWORD; typedef void *HANDLE, *LPVOID; typedef int BOOL; typedef size_t SIZE_T;
#define WINAPI
#define INFINITE 0
#define TRUE 1
#define FALSE 0
#define HEAP_BASE 0x7400000000ull
#define HEAP_LIMIT 0x4000000ull
#define ALIAS_BASE 0x6000000000ull
#define ALIAS_SIZE 0x100000ull
extern u8 *mem, *mem2;
#define G2H(a) ((void *)((u64)(a) >= HEAP_BASE ? mem + ((u64)(a) - HEAP_BASE) : mem2 + ((u64)(a) - ALIAS_BASE)))
typedef struct { void *BaseAddress; size_t RegionSize; DWORD State, Protect; } MEMORY_BASIC_INFORMATION;
#define MEM_COMMIT 1
#define PAGE_NOACCESS 1
#define PAGE_GUARD 2
#define PAGE_READONLY 4
#define PAGE_READWRITE 8
#define PAGE_WRITECOPY 16
#define PAGE_EXECUTE_READ 32
#define PAGE_EXECUTE_READWRITE 64
static inline size_t VirtualQuery(const void *p, MEMORY_BASIC_INFORMATION *m, size_t n) {
  const u8 *q = p; if (q >= mem && q < mem + HEAP_LIMIT) { m->BaseAddress = mem; m->RegionSize = HEAP_LIMIT; } else { m->BaseAddress = mem2; m->RegionSize = ALIAS_SIZE; }
  m->State = 1; m->Protect = 8; return n; }
typedef pthread_mutex_t SRWLOCK;
#define SRWLOCK_INIT PTHREAD_MUTEX_INITIALIZER
#define AcquireSRWLockExclusive pthread_mutex_lock
#define ReleaseSRWLockExclusive pthread_mutex_unlock
#define InterlockedExchange(p, v) __atomic_exchange_n(p, v, 5)
#define InterlockedIncrement(p) __atomic_add_fetch(p, 1, 5)
#define InterlockedIncrement64(p) __atomic_add_fetch(p, 1, 5)
#define InterlockedExchangeAdd64(p, v) __atomic_fetch_add(p, v, 5)
#define InterlockedExchangeAdd(p, v) __atomic_fetch_add(p, v, 5)
#define InterlockedExchange64(p, v) __atomic_exchange_n(p, v, 5)
#define InterlockedCompareExchange(p, v, c) __sync_val_compare_and_swap(p, c, v)
#define THREAD_PRIORITY_BELOW_NORMAL 0
#define SetThreadPriority(a, b) ((void)0)
#define CloseHandle(a) ((void)0)
#define Sleep(x) usleep((x) * 1000)
static inline HANDLE mkev(void) { sem_t *s = __builtin_malloc(sizeof *s); sem_init(s, 0, 0); return s; }
#define CreateEventW(a, b, c, d) mkev()
#define SetEvent(e) sem_post((sem_t *)(e))
#define WaitForSingleObject(e, t) sem_wait((sem_t *)(e))
static inline HANDLE mkth(DWORD (*f)(void *)) { pthread_t t; pthread_create(&t, 0, (void *(*)(void *))f, 0); return (HANDLE)1; }
#define CreateThread(a, b, f, c, d, e) mkth(f)
extern u64 T_; static inline u64 rt_now_ns(void) { return T_; }
#define _stricmp strcasecmp
#define __debugbreak()
#include <string.h>
#include <stdio.h>
typedef long long LONG64x; typedef struct { u64 x[31]; u64 sp; } Cpu; typedef void GuestFn(Cpu *);
typedef struct { const char *build_id; } RtModule; extern RtModule rt_module_main;
extern u8 G[]; 
static inline u8 *g_(u64 a) { extern u8 *gm(u64); return gm(a); }
static inline u32 ld32(u64 a) { u32 v; memcpy(&v, g_(a), 4); return v; } static inline u8 ld8(u64 a) { return *g_(a); } static inline u64 ld64(u64 a) { u64 v; memcpy(&v, g_(a), 8); return v; }
static inline void st32(u64 a, u32 v) { memcpy(g_(a), &v, 4); } static inline void st8(u64 a, u8 v) { *g_(a) = v; } static inline void st64(u64 a, u64 v) { memcpy(g_(a), &v, 8); }
#undef rt_now_ns
"""
HOOKS = r"""#define FRAME_HOOK_LINE 1
#define FRAME_HOOK_END 2
static inline int frame_hook_add(int a,int b,void*c,void*d,void*e){return 0;}
"""
SIM = r"""#include "new.c"
u64 T_ = 1000000000; RtModule rt_module_main = {FR_BUILD}; u8 *mem,*mem2;
static u8 O_[0x100], O2_[0x1000]; static u8 A_[0x10000], B_[0x40000], C_[0x1000], D_[0x1000], E_[0x1000];
u8 *gm(u64 a) { if (a>=0x1000&&a<0x1100) return O_+(a-0x1000); if (a>=0x71052c3000&&a<0x71052c4000) return O2_+(a&0xfff); if (a>>16==0x710474) return A_+(a&0xffff); if (a>=0x7105230000&&a<0x7105270000) return B_+(a-0x7105230000); if (a>=0x71052c5000&&a<0x71052c6000) return C_+(a&0xfff); if (a>=0x710593b000&&a<0x710593c000) return D_+(a&0xfff); if (a>=0x7105314000&&a<0x7105315000) return E_+(a&0xfff); fprintf(stderr,"bad %llx\n",(unsigned long long)a); abort(); }
volatile LONG rt_refresh_mult = 4, rt_refresh_hz = 240, rb_fast; volatile LONG64 rb_clock_logic = -1; volatile int display_frame_rate_refused, gpu_replay_on, rt_frame_preview; volatile u64 rt_gc_ns;
int real_steps_ok = 1, mode, fight = 1, net; unsigned long long real_steps_left_out(void){return 0;}
int display_motion(void){return mode;} int display_frame_preview(void){return 1;} int display_online_hold_rate(void){return 0;} int rb_ra_predicting(void){return 0;} int net_match_now(void){return net;} int rb_net_fight_now(void){return 0;} int game_fight_on(void){return fight;} int rb_preview_frame_end(void){return 0;} void motion_next_picture(int a,float b){}
#define W32(a) ld32(a)
static u32 want_game = 0; static int dirty, paused; static u64 steps, decided, badpart; static u32 lastpart;
static void battle(void) {   /* 0x710135ca..: as read */
  if (paused || !fight) return; steps++;
  if (ld8(0x71052c518a) == 0) decided++;
  if (dirty) { st8(0x1041, want_game); st8(0x71052c5189, want_game); dirty = 0; }
  u32 div = ld8(0x71052c5188);
  if (div == 1) { u8 w = ld8(0x71052c5189); st32(0x71052c5184, ld32(0x71052c5184)+1); st8(0x71052c5188, w); st8(0x71052c518a,0); st8(0x71052c518b,0); st32(0x71052c518c, ld32(0x71052c518c)+1); }
  else { u8 p = ld8(0x71052c518a)+1; st8(0x71052c518a,p); if (p >= div) { st8(0x71052c518a,0); st8(0x71052c5188, ld8(0x71052c5189)); st32(0x71052c5184, ld32(0x71052c5184)+1); }
    u8 q = ld8(0x71052c518b)+1; st8(0x71052c518b,q); if (q >= div) { st8(0x71052c518b,0); st32(0x71052c518c, ld32(0x71052c518c)+1); } }
}
static u64 logic; static u32 rng = 7;
static void pass(int jitter) {
  Cpu c = {0}; u64 args[8] = {0};
  frame_end_after(&c, args, 0);
  i32 left = (i32)ld32(0x710593b454) - (i32)ld32(FR_STEP); u32 n = 0;
  while (left <= 0) { left += 60; n++; logic++; battle(); }
  st32(0x710593b454, left); st32(0x710523d000, n); st32(FR_RAN, n);
  u64 d = 1000000000ull / rt_refresh_hz; rng = rng * 1103515245 + 12345; if (jitter && rng % 100 < (u32)jitter) d = d * (120 + rng / 65536 % 150) / 100;
  T_ += d;
}
static double last_rate;
static void run(const char *t, double secs, int jitter) { u32 f0 = ld32(0x71052c5184); u64 t0 = T_; while (T_ - t0 < secs * 1e9) pass(jitter); last_rate = (ld32(0x71052c5184) - f0) / ((T_ - t0) / 1e9); }
static void see(const char *t, double want, double secs, int jitter) { run(t, secs, jitter); printf("%s|%g|%g\n", t, want, last_rate); }
int main(void) { static const u32 tb[16] = {60,30,40,90,120,150,180,210,240,270,300,360,420,480,540,600}; for (int i = 0; i < 16; i++) st32(FR_TABLE + 4 * i, tb[i]);
  st64(0x71052c3610, 0x1000); st8(0x71052c5188, 1); st8(0x71052c5189, 1); st8(0x71053144d8, 1); st32(FR_STEP, 60); freopen("/dev/null", "w", stderr);
  run("", 1, 0); see("240", 60, 10, 8);
  st32(FR_SPEED, 4); want_game = 3; dirty = 1; run("", 1, 0); see("training 2/3", 40, 10, 8); st32(FR_SPEED, 0); want_game = 1; dirty = 1; run("", 1, 0);
  mode = 3; run("", 0.2, 0); if (!rt_real_steps) return 2;
  see("real", 60, 5, 0); see("real, late pictures", 60, 10, 8);
  for (int k = 0; k < 4; k++) { while (ld8(0x71052c518a) != k) pass(0); paused = 1; see("paused inside a frame", 0, 1, 0); if (ld32(FR_SPEED)) return 3; paused = 0; run("", 0.2, 0); see("on again", 60, 3, 0); }
  want_game = 4; dirty = 1; run("", 0.2, 0); see("the game's slow motion", 15, 4, 0); want_game = 1; dirty = 1; run("", 0.2, 0); see("over", 60, 3, 0);
  while (ld8(0x71052c518a) != 2) pass(0); mode = 2; run("", 0.1, 0); if (rt_real_steps || ld8(0x71052c5188) != 1) return 4; see("switched off", 60, 3, 0);
  mode = 3; run("", 1, 0); rt_refresh_mult = 2; rt_refresh_hz = 120; run("", 0.5, 0); see("120", 60, 4, 8); rt_refresh_mult = 6; rt_refresh_hz = 360; run("", 0.5, 0); see("360", 60, 4, 0);
  rt_refresh_mult = 3; rt_refresh_hz = 144; run("", 0.5, 0); if (rt_real_steps) return 5; see("144: blended", 60, 3, 0); rt_refresh_mult = 4; rt_refresh_hz = 240;
  net = 1; run("", 0.5, 0); if (rt_real_steps) return 6; see("an online match", 60, 3, 0); net = 0; run("", 2, 0); if (rt_real_steps) return 9;   /* (its flag gone, its fight not) */
  fight = 0; line_at = 0; T_ += 2000000000ull; run("", 0.5, 0); fight = 1; run("", 0.5, 0); if (!rt_real_steps) return 10;
  while (ld8(0x71052c518a) != 1) pass(0); fight = 0; line_at = 0; T_ += 2000000000ull; run("", 0.5, 0); if (rt_real_steps || ld32(FR_SPEED)) return 7;
  { u64 l = logic, t = T_; for (int i = 0; i < 480; i++) pass(0); printf("menus|60|%g\n", (logic - l) / ((T_ - t) / 1e9)); }
  fight = 1; run("", 0.5, 0); if (!rt_real_steps) return 8; see("the next fight", 60, 3, 0);
  return 0; }
"""

FREEZE = r"""#include "new.c"
u64 T_ = 1000000000; RtModule rt_module_main = {FR_BUILD}; u8 *mem,*mem2;
static u8 O_[0x100], O2_[0x1000]; static u8 A_[0x10000], B_[0x40000], C_[0x1000], D_[0x1000], E_[0x1000];
u8 *gm(u64 a) { if (a>=0x1000&&a<0x1100) return O_+(a-0x1000); if (a>=0x71052c3000&&a<0x71052c4000) return O2_+(a&0xfff); if (a>>16==0x710474) return A_+(a&0xffff); if (a>=0x7105230000&&a<0x7105270000) return B_+(a-0x7105230000); if (a>=0x71052c5000&&a<0x71052c6000) return C_+(a&0xfff); if (a>=0x710593b000&&a<0x710593c000) return D_+(a&0xfff); if (a>=0x7105314000&&a<0x7105315000) return E_+(a&0xfff); fprintf(stderr,"bad %llx\n",(unsigned long long)a); abort(); }
volatile LONG rt_refresh_mult = 4, rt_refresh_hz = 240, rb_fast; volatile LONG64 rb_clock_logic = -1; volatile int display_frame_rate_refused, gpu_replay_on, rt_frame_preview; volatile u64 rt_gc_ns;
int real_steps_ok = 1, mode, fight = 1, net; unsigned long long real_steps_left_out(void){return 0;}
int display_motion(void){return mode;} int display_frame_preview(void){return 1;} int display_online_hold_rate(void){return 0;} volatile int previewing_; int rb_ra_predicting(void){return 0;} int net_match_now(void){return net;} int rb_net_fight_now(void){return 0;} int game_fight_on(void){return fight;} int rb_preview_frame_end(void){return 0;} void motion_next_picture(int a,float b){}
#define W32(a) ld32(a)
static u32 want_game = 0; static int dirty, paused; static u64 steps, decided, badpart; static u32 lastpart;
static void step_hook(void); static void step_hook_(void) { step_hook(); }
static void battle(void) {   /* 0x710135ca..: as read */
  if (paused || !fight) return; steps++; step_hook_();
  if (ld8(0x71052c518a) == 0) decided++;
  if (dirty) { st8(0x1041, want_game); st8(0x71052c5189, want_game); dirty = 0; }
  u32 div = ld8(0x71052c5188);
  if (div == 1) { u8 w = ld8(0x71052c5189); st32(0x71052c5184, ld32(0x71052c5184)+1); st8(0x71052c5188, w); st8(0x71052c518a,0); st8(0x71052c518b,0); st32(0x71052c518c, ld32(0x71052c518c)+1); }
  else { u8 p = ld8(0x71052c518a)+1; st8(0x71052c518a,p); if (p >= div) { st8(0x71052c518a,0); st8(0x71052c5188, ld8(0x71052c5189)); st32(0x71052c5184, ld32(0x71052c5184)+1); }
    u8 q = ld8(0x71052c518b)+1; st8(0x71052c518b,q); if (q >= div) { st8(0x71052c518b,0); st32(0x71052c518c, ld32(0x71052c518c)+1); } }
}
static u64 logic; static u32 rng = 7;
static void pass(int jitter) {
  Cpu c = {0}; u64 args[8] = {0};
  frame_end_after(&c, args, 0);
  i32 left = (i32)ld32(0x710593b454) - (i32)ld32(FR_STEP); u32 n = 0;
  while (left <= 0) { left += 60; n++; logic++; battle(); }
  st32(0x710593b454, left); st32(0x710523d000, n); st32(FR_RAN, n);
  u64 d = 1000000000ull / rt_refresh_hz; rng = rng * 1103515245 + 12345; if (jitter && rng % 100 < (u32)jitter) d = d * (120 + rng / 65536 % 150) / 100;
  T_ += d;
}
static void run(const char *t, double secs, int jitter) { u32 f0 = ld32(0x71052c5184); u64 l0 = logic, s0 = steps, d0 = decided, t0 = T_; u32 p = 0; while (T_ - t0 < secs * 1e9) { pass(jitter); p++; }
  double s = (T_-t0)/1e9; printf("%-44s pictures %5.1f/s  steps %5.1f/s  whole frames %5.1f/s  decisions %5.1f/s | div %u want %u part %u speed %u native %d\n", t, p/s, (steps-s0)/s, (ld32(0x71052c5184)-f0)/s, (decided-d0)/s, ld8(0x71052c5188), ld8(0x71052c5189), ld8(0x71052c518a), ld32(FR_SPEED), rt_frame_native); }

extern int real_step_part(int *of);
/* a finish zoom as the game does one: asked for in a step's decisions (its last part), a slow motion by g for F of its steps */
static int left_, F_, G_, begun; static u64 t_beg, t_end, own_n; static u32 f_beg, f_end; static int ask;
static void step_hook(void) { int of, p = real_step_part(&of);
  if (left_ > 0 && p == 0) { own_n++; if (--left_ == 0) { want_game = 1; dirty = 1; t_end = steps; f_end = ld32(0x71052c5184); } }   /* SlowModule's, held between */
  if (ask && p == of - 1 && ld8(0x71052c518a) + 1 >= ld8(0x71052c5188)) { ask = 0; left_ = F_; want_game = G_; dirty = 1; t_beg = steps; f_beg = ld32(0x71052c5184); } }
static void go(int m, int g, int F) { int hz = 60 * m; rt_refresh_mult = m; rt_refresh_hz = hz; for (int i = 0; i < 300; i++) pass(0);
  G_ = g; F_ = F; own_n = 0; ask = 1; u64 s0 = steps; for (int i = 0; i < 400 * m; i++) pass(i % 37 == 5 ? 8 : 0);
  int per = mode == 3 && m > 1 ? m : 1;
  printf("%s %d Hz, by %d|%d|%g\n", per > 1 ? "real" : "the game", hz, g, F, (double)(t_end - t_beg) / per); }
int main(void) { static const u32 tb[16] = {60,30,40,90,120,150,180,210,240,270,300,360,420,480,540,600}; for (int i=0;i<16;i++) st32(FR_TABLE+4*i,tb[i]);
  st64(0x71052c3610, 0x1000); st8(0x1041,1); st8(0x71052c5188,1); st8(0x71052c5189,1); st8(0x71053144d8,1); st32(FR_STEP,60); freopen("/dev/null","w",stderr);
  int gs[4] = {4, 10, 25, 2}, fs[4] = {50, 45, 50, 30};
  for (int k = 0; k < 4; k++) { mode = 2; for (int i=0;i<200;i++) pass(0); go(4, gs[k], fs[k]); mode = 3; for (int i=0;i<200;i++) pass(0); go(4, gs[k], fs[k]); go(2, gs[k], fs[k]); go(6, gs[k], fs[k]); }
}
"""


COUNTS = r"""#include "host.h"
#include <math.h>
u64 rt_native(GuestFn *, const char *); GuestFn *rt_lookup(u64); u64 rt_symbol(const char *); void rt_call(Cpu *, u64); u64 rt_hook_function(u64, u64);
#include "steps.c"
/* its hooks on made-up originals: memory flat, m of our steps to one of the game's */
u8 *mem, *mem2; static u8 M[0x4000]; u8 *gm(u64 a) { if (a < sizeof M) return M + a; return M + 0x3f00; }
u64 T_ = 1000000; volatile int rt_real_steps, rt_real_shown; static int m, part;
int real_step_part(int *of) { *of = m; return part; }
static struct { u64 at; GuestFn *fn; } H[32]; static int nh; static GuestFn *N[64]; static int nn = 1;
static void none(Cpu *c) {}
static int gives; static void give_o(Cpu *c) { gives++; }
/* the game's: one down at each call; one that did not get that far; one up */
static int early; static void slow_o(Cpu *c) { u64 a = c->x[0] + 0x18; i32 v = (i32)ld32(a) - 1; if (!early && v >= 0) st32(a, v); }
static void block_o(Cpu *c) { st32(0x300, ld32(0x300) + 1); }
u64 rt_native(GuestFn *f, const char *n) { N[nn] = f; return nn++; } GuestFn *rt_lookup(u64 a) { return N[a]; }
u64 rt_symbol(const char *n) { return 0; } void rt_call(Cpu *c, u64 f) {}
u64 rt_hook_function(u64 at, u64 with) { H[nh].at = at; H[nh++].fn = N[with]; return rt_native(at == 0x71004ca720ull ? slow_o : at == 0x710166b540ull ? block_o : at == 0x71006c9ce0ull ? give_o : none, ""); }
static GuestFn *hook(u64 at) { for (int i = 0; i < nh; i++) if (H[i].at == at) return H[i].fn; return NULL; }
int main(void) { freopen("/dev/null", "w", stderr); real_steps_install(); if (!real_steps_ok) return 2;
  if (hook(0x71015a7730ull)) return 3;   /* (an item's step does its count at the frame's last step only: not ours to hold) */
  { Cpu c = {0}; c.x[0] = 0x200; rt_real_shown = 1; hook(0x71006c9ce0ull)(&c); if (gives != 1) return 4; rt_real_shown = 0; }   /* (online: every place given, as without) */
  static const int ms[4] = {1, 2, 4, 6}; rt_real_steps = 1;
  for (int k = 0; k < 4; k++) for (early = 0; early < 2; early++) { m = ms[k]; st32(0x118, 50); st32(0x300, 0); Cpu c = {0}; c.x[0] = 0x100;
    for (int f = 0; f < 20; f++) for (part = 0; part < m; part++) { hook(0x71004ca720ull)(&c); hook(0x710166b540ull)(&c); }
    printf("%d to a frame%s: a slow motion's count|%d|%d\n", m, early ? ", not reached" : "", early ? 50 : 30, (int)ld32(0x118));
    printf("%d to a frame: frames stood on a block|20|%d\n", m, (int)ld32(0x300)); }
}
"""


@unittest.skipUnless(CLANG and sys.platform.startswith('linux'), 'clang on Linux')
class RealSteps(unittest.TestCase):
    def test_a_slow_motion_lasts_its_time(self):
        """A finish zoom's freeze: given in steps of the game's own, of which real makes several."""
        self.run_sim(FREEZE)

    def test_counts_of_the_games_own_steps(self):
        """How long one stands on Steve's block, and a slow motion: one a frame however many steps it has."""
        self.run_sim(COUNTS)

    def test_whole_frames_a_second(self):
        self.run_sim(SIM)

    def run_sim(self, sim):
        with tempfile.TemporaryDirectory() as t:
            d = Path(t)
            (d / 'host.h').write_text(HOST)
            (d / 'frame_hooks.h').write_text(HOOKS)
            (d / 'main.c').write_text(sim)
            shutil.copy(ROOT / 'runtime/hle_frame_rate.c', d / 'new.c')   # (its own folder's host.h, not the runtime's)
            shutil.copy(ROOT / 'runtime/hle_real_steps.c', d / 'steps.c')
            r = subprocess.run([CLANG, '-O1', '-w', '-D_GNU_SOURCE', '-include', 'strings.h', '-I', str(d), str(d / 'main.c'), '-lm', '-no-pie',
                                '-Wl,--unresolved-symbols=ignore-all', '-o', str(d / 'sim')], capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stderr[-3000:])
            r = subprocess.run([str(d / 'sim')], capture_output=True, text=True, timeout=60)
            self.assertEqual(r.returncode, 0, r.stdout[-2000:])
            rows = [line.split('|') for line in r.stdout.splitlines()]
            self.assertGreater(len(rows), 15)
            for name, want, got in rows:
                with self.subTest(name):
                    self.assertAlmostEqual(float(got), float(want), delta=1.0)


if __name__ == '__main__':
    unittest.main()
