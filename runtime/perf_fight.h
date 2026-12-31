/* A fight's numbers for a pre-release's launcher (debug_perf_session.c, SSBU_PERF_FIGHTS=1; without it these do nothing). */
#ifndef PERF_FIGHT_H
#define PERF_FIGHT_H
#include <stddef.h>
typedef struct {
    int delay;                                  /* input delay, frames */
    long long waits, slipped, desyncs, resyncs;
    long long first_desync;                     /* the fight's frame of the first difference (desyncs > 0) */
    unsigned long long match;                   /* the same number on both sides' PCs, 0 when no seed was agreed */
    const char *end;                            /* "normal", "time", "left" or NULL */
    unsigned mem_mb;                            /* what the rollback states hold in memory (at the fight's end alone) */
    long long impossible, unguarded;            /* wrong guesses no state could take back; guest threads made or ended and files closed with a guess outstanding */
    long long own_same, own_diff, own_diff_resync, own_frame;   /* the split log: frames run again with the same pads that came out as before, those that did not, of them after a resync, the first one's fight frame */
    int own_what;                               /* what differed there (hle_rb_core.c, IN_WHAT) */
    long long upper, upper_unmarked;            /* page faults with upper register halves in use, 32-byte writes with them marked unused (-1: not Windows) */
} PerfFightNet;
void perf_fight_setup(int idx, unsigned long long chara, unsigned long long stage);
int perf_loading(void);   /* 1: a match is set up and its fight has not begun (0 without SSBU_PERF_FIGHTS) */
void perf_fight_keys(int (*key)(unsigned long long ui_chara, char *out, size_t cap));
void perf_fight_flag(int fight, int online, unsigned stage_id);   /* (stage_id: ~0u not known) */
void perf_fight_rtt(double ms);
/* (hle_rb_core.c, a match's set-up) why rollback leaves the next fight to the game's own netcode ("" it does not, or no matter of
 * netcode), its players and the addresses the other one could have. Never told: rollback is off in this game ("kernel": this Linux's
 * kernel is too old for it, told once at the start). */
void perf_fight_left(const char *why, int players, int addresses);
void perf_fight_net(const PerfFightNet *n);
void perf_fight_live(const PerfFightNet *n);   /* (the same while the fight runs, once a second: a copy in memory, nothing else) */
/* gpu_vk.c, the drawing thread: a pipeline a draw needed that was not ready (listed: it was in the list). Only with perf_pipe_list told. */
typedef struct {
    unsigned sum, outputs;                      /* its record's sum; what its vertex program gives the pixel program */
    unsigned long long vs, ps;                  /* the programs' hashes (ps 0: none) */
    int listed;
    double ms;                                  /* how long the draw waited */
    const char *state;                          /* the draw state, [0-9a-f.,], 160 characters at most */
} PerfPipe;
void perf_pipe_list(unsigned sum);              /* (the shipped list's sum: the renderer counts them) */
int perf_pipes_on(void);                        /* (0: perf_pipe_made does nothing) */
void perf_pipe_made(const PerfPipe *p);
#endif
