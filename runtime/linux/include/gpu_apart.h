/* (Linux, rollback) The end of an old submission run apart from the game's memory: linux/gpu_apart.inc says how and why. */
#pragma once
extern volatile int gpu_apart_ask;   /* a load asks the GPU thread to stop between two commands */
extern int gpu_apart_on;             /* the submission running now is an old one, run apart */
const u32 *gpu_apart_stop(const u32 *w, u64 at, u64 n);              /* the GPU thread stops here; its list from then on */
const u32 *gpu_apart_list(u32 entry);                                /* list `entry` of the submission, copied when it stopped */
void gpu_apart_entries(const u64 *entries, u32 count, u32 at);       /* where the submission is */
const void *gpu_apart_read(const void *host, u64 n);                 /* n bytes of guest memory as that submission sees them */
int gpu_apart_write(u64 guest, const void *src, u64 n);              /* its writes: 1 done here */
void gpu_apart_missed(u64 guest, u64 n);                             /* a read that has no copy: counted if it needed one */
/* (hle_rb_state.c's side) */
int gpu_apart_hold(u64 mark);                /* stop it, if it is the only one left before `mark`: 1 stopped, 0 wait for it instead */
u8 *gpu_apart_page(u64 guest);               /* where this page as it is now is to be copied, for that submission (while stopped); NULL: listed already */
void gpu_apart_go(int apart);                /* let it go on */
void gpu_apart_counts(char *b, size_t n);
int rb_apart_in_state(u64 guest);            /* (hle_rb_state.c) is this page in the states */
const u8 *rb_apart_shadow(u64 page);        /* (hle_rb_state.c) the states' copy of a page, NULL: none, or memory itself is */
u64 rb_apart_saves(void);                   /* (hle_rb_state.c) saves so far */
void watch_restamp(const u64 *pages, u32 n);  /* (gpu_watch.c) written, for everyone who asks from now on */
#define GPU_SEEN(p, n) (gpu_apart_on ? gpu_apart_read((p), (n)) : (const void *)(p))
#define GPU_PUT(g, src, n) (gpu_apart_on && gpu_apart_write((g), (src), (n)))
