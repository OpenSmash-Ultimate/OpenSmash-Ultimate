/* The shaders and pipelines made before the game asks for them (gpu_metal.m includes this once).
 *
 * What a draw needs is known beforehand: media/vulkan_pipelines.warm lists the pipelines the game draws with (its programs by the
 * keys of their cache files, its targets and its blending; gpu_vk.c WarmRecord) and media/vulkan_pipelines.groups what each is
 * first needed for - the menus, any fight, a fighter, a stage (gpu_vk.c, "the warm start's groups"). A record says all that a
 * Metal pipeline is made of, so the same two files serve here. The programs' Metal text comes from the shader cache: a file of
 * its own once the game has used it, or "ahead_m<version>.pack", which tools/mac/shader_ahead.py makes from the player's game.
 *
 * The compiler threads make them, after what the game itself waits for: the menus' first, then what this Mac drew with before
 * and no list has (metal_pipelines.warm in the cache), a match's fighters and stage as soon as they are known, what any fight
 * needs, and last the rest. The first frame waits for the menus' first ones, a match for its own (gfx_match_wait): no draw is
 * left out for a shader. The rest is made for Metal's own cache alone and given back at once - a later start, or a match that
 * wants it, then has it in a millisecond or two - and only once: metal_made.bin remembers what this macOS has compiled.
 *
 * SSBU_SHADER_PREWARM=0: nothing is made ahead. SSBU_SHADER_PREWARM_WAIT=<s>: the first frame waits at most that long (0: not at
 * all). SSBU_SHADER_MATCH_WAIT=<s>: a match (30). SSBU_WARM_THREADS=<n>: that many threads behind the menus.
 * SSBU_WARM_REST=0: they go on in a fight too (warm_rests). */
#include <compression.h>
#include <sys/sysctl.h>
__asm__(".linker_option \"-lcompression\"");

typedef struct WarmKey { u64 hash, table_hash; u32 vs_outputs, stage; } WarmKey;   /* (gpu_vk.c's) */

/* A program made ahead, or known to be there: under warm_lock */
enum { PW_NONE, PW_LISTED, PW_LOADING, PW_READY, PW_GAME, PW_FAILED };   /* (GAME: the game's own compile makes it) */
typedef struct Prewarm {
    WarmKey k;
    u64 at;                /* its text in the pack; size 0: a file */
    u32 size, raw;
    LONG state;
    u32 color_mask;        /* a pixel program's targets, and whether it writes depth: read from its text */
    u8 writes_depth, keep, used; /* keep: the game uses it, or it is one of the groups that stay; used: as WarmPipe's */
    id<MTLLibrary> lib;
    id<MTLFunction> fn;
    id<MTLComputePipelineState> cs;
    NSString *entry;       /* its function's name in an archive of the set-up's (gpu_metal_ready.h), which has its pipelines: lib and fn are nil then,
                            * unless something needed it made from its text (warm_from_text). nil: a program made here */
    Shader *waiter;        /* the game's shader that waits for this one */
} Prewarm;
#define PREWARM_SLOTS 65536
static Prewarm *volatile prewarm_table;   /* (there once it is filled) */
static SRWLOCK warm_lock = SRWLOCK_INIT;

/* A pipeline made ahead: PipeKey with the Prewarm entries in its shaders' place */
enum { WP_MAKING, WP_READY, WP_GAME, WP_CACHED, WP_FAILED };   /* (CACHED: made, given back: Metal's cache has it) */
struct WarmPipe { PipeKey key; LONG state; u8 used; /* first drawn with: 1 before a match, 2 after it was set up */ id<MTLRenderPipelineState> pso; Pipeline *waiter; };
#define WARM_PIPES 65536
static WarmPipe **warm_pipes;
static u32 warm_npipes;

typedef struct WarmRec { u32 kind, sum; WarmKey vs, ps; PipeKey key; } WarmRec;   /* 1 a pipeline, 2 a compute program, 3 a program */
enum { WG_FIRST, WG_OWN, WG_OFTEN, WG_BOOT, WG_COMMON, WG_PLAYED, WG_REST, WG_FIGHTER, WG_STAGE, WG_PAIR, WG_MAYBE };
typedef struct WarmGroup { u32 kind; u64 key, key2; u32 *idx, n, cap, next; LONG wanted, want_a, want_b, likely; } WarmGroup;
static WarmRec *warm_recs;
static u32 warm_nrecs, warm_nshipped;
static u8 *warm_state, *warm_keep;        /* per record: 0 to make, 1 being made, 2 made and there, 3 made and given back */
static u8 *warm_archived;                 /* per record: there from the set-up's archives (gpu_metal_ready.h), which says nothing of Metal's cache */
static WarmGroup *warm_groups;
static u32 warm_ngroups, warm_left, warm_must = ~0u;   /* (warm_must: so many of WG_OFTEN's a match waits for in any case) */
static LONG warm_seq, warm_match;         /* (the newest match's groups are wanted at warm_match or later) */
static volatile LONG warm_urgent;         /* the first frame, or a match, waits */
static u64 warm_t0, warm_bytes0;
static struct { u32 made, dropped, failed, notext, taken, late, own; } warm_stat;
static struct { u32 programs, pipelines; } warm_absent;   /* asked for and not there (warm_count) */
static u32 warm_thread_base, warm_thread_bg;
static int ready_making;                  /* (ssbu --warm-shaders, gpu_metal_ready.h: the lists are read, no thread makes anything) */
static u8 *pack_data;
static size_t pack_size;

static u64 private_bytes(void) {   /* (the process's own memory: what Activity Monitor shows) */
    task_vm_info_data_t info;
    mach_msg_type_number_t n = TASK_VM_INFO_COUNT;
    return task_info(mach_task_self(), TASK_VM_INFO, (task_info_t)&info, &n) == KERN_SUCCESS ? info.phys_footprint : 0;
}

static u32 key_hash(const void *d, size_t size);

/* ---- programs --------------------------------------------------------------------------- */
static Prewarm *prewarm_find(Prewarm *t, const WarmKey *k, int insert) {
    if (!t) return NULL;
    for (u32 h = key_hash(k, sizeof *k), i = 0; i < PREWARM_SLOTS; i++) {
        Prewarm *p = &t[(h + i) & (PREWARM_SLOTS - 1)];
        if (p->state == PW_NONE) {
            if (insert) p->k = *k;
            return insert ? p : NULL;
        }
        if (!memcmp(&p->k, k, sizeof *k)) return p;
    }
    return NULL;
}

/* The game asks for a program. 1: it is there, the shader has it. 2: a thread is making it, the shader gets it then (its state).
 * 0: the game's own compile makes it, and the threads leave it alone. */
static int prewarm_take(Shader *s) {
    WarmKey k = {s->hash, s->table_hash, s->vs_outputs, (u32)s->stage};
    int got = 0;
    AcquireSRWLockExclusive(&warm_lock);
    Prewarm *p = s->pw = prewarm_find(prewarm_table, &k, 0);
    if (p) {
        p->keep = 1;
        p->used = warm_match ? 2 : 1;
        if (p->state == PW_READY) {
            /* (an archive's: its lib and fn change under warm_text_lock alone, and make_pipeline takes them from warm_from_text) */
            if (!p->entry) { s->lib = p->lib; s->fn = p->fn; }
            s->cs = p->cs; s->entry = p->entry; got = 1;
        }
        else if (p->state == PW_LOADING) { p->waiter = s; InterlockedIncrement(&compiles_pending); got = 2; }
        else if (p->state == PW_LISTED) p->state = PW_GAME;
    }
    if (got != 1) warm_absent.programs++;
    ReleaseSRWLockExclusive(&warm_lock);
    return got;
}

static char *read_text(const char *path);
static void enqueue_shader(Shader *s);

/* a pixel program's targets, and whether it writes depth: read from its text (gpu_shader.c's output structure) */
static void program_targets(const char *msl, u32 *mask, u32 *depth) {
    *mask = 0;
    for (u32 i = 0; i < 8; i++) {
        char out[40];
        snprintf(out, sizeof out, "float4 c%uf [[color(", i);
        if (strstr(msl, out)) *mask |= 1u << i;
    }
    *depth = strstr(msl, "float depth [[depth(") != NULL;
}

static char *prewarm_text(const Prewarm *p) {
    if (p->size) {
        char *t = malloc((size_t)p->raw + 1);
        if (t && compression_decode_buffer((u8 *)t, p->raw, pack_data + p->at, p->size, NULL, COMPRESSION_LZMA) == p->raw) { t[p->raw] = 0; return t; }
        free(t);
    }
    char path[1200];
    shader_cache_file_msl(path, sizeof path, cache_dir(), (int)p->k.stage, p->k.hash, p->k.vs_outputs, p->k.table_hash);
    return read_text(path);
}

/* (on a compiler thread) the program made, unless it is there: 1 ready (its library, or a compute program's pipeline, held for
 * the caller), 0 not (no text, or it does not compile, or the game is making it) */
static int prewarm_ready(struct Compiler *me, Prewarm *p, id<MTLLibrary> *lib, id<MTLFunction> *fn) {
    for (;;) {
        AcquireSRWLockExclusive(&warm_lock);
        LONG was = p->state;
        if (was == PW_LISTED) p->state = PW_LOADING;
        if (was == PW_READY && !p->entry) { *lib = p->lib; *fn = p->fn; }   /* (an archive's: warm_from_text gives them) */
        ReleaseSRWLockExclusive(&warm_lock);
        if (was == PW_READY) return 1;
        if (was == PW_LISTED) break;
        if (was != PW_LOADING) return 0;
        Sleep(1);
    }
    char name[64];
    snprintf(name, sizeof name, "%s_%016llx", p->k.stage == SHADER_VERTEX ? "vs" : p->k.stage == SHADER_PIXEL ? "ps" : "cs", (unsigned long long)p->k.hash);
    me->step = STEP_CACHE;
    char *msl = prewarm_text(p);
    id<MTLComputePipelineState> cs = nil;
    int ok = msl && compile_msl(me, msl, (int)p->k.stage, name, NULL, lib, fn, &cs) == 1;
    u32 mask = 0, depth = 0;
    if (ok && p->k.stage == SHADER_PIXEL) program_targets(msl, &mask, &depth);
    if (!msl) warm_stat.notext++;
    free(msl);
    AcquireSRWLockExclusive(&warm_lock);
    p->color_mask = mask; p->writes_depth = (u8)depth;
    if (ok) { p->lib = *lib; p->fn = *fn; p->cs = cs; }
    p->state = ok ? PW_READY : PW_FAILED;
    Shader *w = p->waiter;
    p->waiter = NULL;
    ReleaseSRWLockExclusive(&warm_lock);
    if (w) {
        if (ok) {
            w->lib = *lib; w->fn = *fn; w->cs = cs;
            free(w->msl);
            w->msl = NULL;
            InterlockedIncrement64((volatile LONG64 *)&gfx_stat_shaders);
            publish(&w->state, 1);
        } else enqueue_shader(w);
        InterlockedDecrement(&compiles_pending);
    }
    return ok;
}

/* (lib and fn of a program the archives have: under one of these, not warm_lock, as a compile is long) */
static SRWLOCK *warm_text_lock(const struct Prewarm *p) {
    static SRWLOCK locks[64] = {[0 ... 63] = SRWLOCK_INIT};   /* (not zeros on macOS: such a lock is never taken, and keeps nobody out) */
    return &locks[((uintptr_t)p / sizeof *p) % 64];
}
/* (on a compiler thread) a program the archives have (its state is PW_READY), made from its text after all: a pipeline is asked for
 * that no archive has. 1 there, 0 not. */
static int warm_from_text(struct Compiler *me, struct Prewarm *p, id<MTLLibrary> *lib, id<MTLFunction> *fn) {
    SRWLOCK *lock = warm_text_lock(p);
    AcquireSRWLockExclusive(lock);
    if (!p->fn) {
        char name[64];
        snprintf(name, sizeof name, "%s_%016llx", p->k.stage == SHADER_VERTEX ? "vs" : "ps", (unsigned long long)p->k.hash);
        me->step = STEP_CACHE;
        char *msl = prewarm_text(p);
        id<MTLLibrary> l = nil;
        id<MTLFunction> f = nil;
        id<MTLComputePipelineState> cs = nil;
        if (msl && p->k.stage != SHADER_COMPUTE && compile_msl(me, msl, (int)p->k.stage, name, NULL, &l, &f, &cs) == 1) { p->lib = l; p->fn = f; }
        else fprintf(stderr, "[gfx] %s: %s\n", name, msl ? "not made from its text" : "its text is not in the shader cache");
        free(msl);
    }
    *lib = p->lib;
    *fn = p->fn;
    ReleaseSRWLockExclusive(lock);
    return *fn != nil;
}
static void warm_text_drop(struct Prewarm *p) {
    SRWLOCK *lock = warm_text_lock(p);
    AcquireSRWLockExclusive(lock);
    p->lib = nil;
    p->fn = nil;
    ReleaseSRWLockExclusive(lock);
}

/* (on a compiler thread) the game's own compile of a program is done: the threads can use it too */
static void prewarm_give(const Shader *s) {
    Prewarm *p = s->pw;
    if (!p) return;
    AcquireSRWLockExclusive(&warm_lock);
    if (p->state == PW_GAME) {
        p->lib = s->lib; p->fn = s->fn; p->cs = s->cs;
        p->color_mask = s->info.color_mask; p->writes_depth = s->info.writes_depth != 0;
        p->state = PW_READY;
    }
    ReleaseSRWLockExclusive(&warm_lock);
}

/* ---- pipelines -------------------------------------------------------------------------- */
/* (under warm_lock) the entry for a key; a new one (*made) when there is none */
static WarmPipe *warm_pipe(const PipeKey *k, int *made) {
    if (!warm_pipes && !(warm_pipes = calloc(WARM_PIPES, sizeof *warm_pipes))) return NULL;
    u32 h = key_hash(k, sizeof *k) & (WARM_PIPES - 1);
    for (; warm_pipes[h]; h = (h + 1) & (WARM_PIPES - 1)) if (!memcmp(&warm_pipes[h]->key, k, sizeof *k)) return warm_pipes[h];
    if (warm_npipes >= WARM_PIPES * 3 / 4) return NULL;
    WarmPipe *w = calloc(1, sizeof *w);
    if (!w) return NULL;
    w->key = *k;
    warm_pipes[h] = w;
    warm_npipes++;
    *made = 1;
    return w;
}

/* (under warm_lock) the entry for a key, or NULL */
static WarmPipe *warm_find(const PipeKey *k) {
    if (!warm_pipes) return NULL;
    u32 h = key_hash(k, sizeof *k) & (WARM_PIPES - 1);
    for (; warm_pipes[h]; h = (h + 1) & (WARM_PIPES - 1)) if (!memcmp(&warm_pipes[h]->key, k, sizeof *k)) return warm_pipes[h];
    return NULL;
}

static struct Prewarm *warm_program_of(const Shader *s) {   /* (under warm_lock) */
    WarmKey k = {s->hash, s->table_hash, s->vs_outputs, (u32)s->stage};
    return prewarm_find(prewarm_table, &k, 0);
}

/* A pipeline the game asks for the first time. 1: made ahead, p has it. 2: being made, p gets it. 0: the game's own job (*quick:
 * Metal's cache has it). */
static int warm_pipe_take(Pipeline *p, int *quick) {
    PipeKey k = p->key;
    int got = 0, made = 0;
    AcquireSRWLockExclusive(&warm_lock);
    /* (a shader the game asked for before the lists were read) */
    if (!p->key.vs->pw) p->key.vs->pw = warm_program_of(p->key.vs);
    if (p->key.ps && !p->key.ps->pw) p->key.ps->pw = warm_program_of(p->key.ps);
    k.vs = (Shader *)p->key.vs->pw;
    k.ps = p->key.ps ? (Shader *)p->key.ps->pw : NULL;
    WarmPipe *w = k.vs && (k.ps || !p->key.ps) ? warm_pipe(&k, &made) : NULL;
    if (w) {
        if (made) w->state = WP_GAME;
        else if (w->state == WP_READY) { p->pso = w->pso; got = 1; if (!w->used) warm_stat.taken++; }
        else if (w->state == WP_MAKING) { w->waiter = p; InterlockedIncrement(&compiles_pending); got = 2; warm_stat.late++; }
        else if (w->state == WP_CACHED) { *quick = 1; w->state = WP_GAME; }
        if (!w->used) w->used = warm_match ? 2 : 1;
        p->wp = w;
    }
    if (got != 1) warm_absent.pipelines++;
    ReleaseSRWLockExclusive(&warm_lock);
    return got;
}

typedef struct OwnHead { char magic[8]; u32 size, version; } OwnHead;
#define OWN_LIST_VERSION (SHADER_CACHE_VERSION * 100 + 3)   /* (the records name the game's programs, not our texts: Metal's dialect alone changing keeps them) */
static FILE *own_file;

/* (on a compiler thread) the game's own job made a pipeline: listed for this Mac's next start */
static void warm_pipe_made(Pipeline *p) {
    const Shader *vs = p->key.vs, *ps = p->key.ps;
    WarmRec r;
    memset(&r, 0, sizeof r);
    r.kind = 1;
    r.vs = (WarmKey){vs->hash, vs->table_hash, vs->vs_outputs, (u32)vs->stage};
    if (ps) r.ps = (WarmKey){ps->hash, ps->table_hash, ps->vs_outputs, (u32)ps->stage}; else r.ps.stage = ~0u;
    r.key = p->key;
    r.key.vs = r.key.ps = NULL;
    AcquireSRWLockExclusive(&warm_lock);
    if (p->wp && p->wp->state == WP_GAME) { p->wp->pso = p->pso; p->wp->state = WP_READY; }
    if (own_file && vs->hash && (!ps || ps->hash)) { fwrite(&r, sizeof r, 1, own_file); fflush(own_file); warm_stat.own++; }
    ReleaseSRWLockExclusive(&warm_lock);
}

/* What a draw makes of a pipeline's key once its pixel program is known (gfx_draw): a target the program does not write is left
 * as it is, the second source as Metal takes it, a depth target for a program that writes depth. */
static u32 dual_key(PipeKey *k, u32 color_mask, int has_ps);
static void key_with_program(PipeKey *k, u32 color_mask, int has_ps, int writes_depth) {
    for (u32 i = 0; i < 8; i++) if (!has_ps || !(color_mask >> i & 1)) k->mask[i] = 0;
    dual_key(k, color_mask, has_ps);
    if (!k->depth && writes_depth) k->depth = (u16)MTLPixelFormatDepth32Float;
}

/* (on a compiler thread) one record made; keep: it stays, for the draws */
static void warm_make(struct Compiler *me, u32 i, int keep) {
    const WarmRec *r = &warm_recs[i];
    Prewarm *vs = prewarm_find(prewarm_table, &r->vs, 0), *ps = r->kind == 1 && r->ps.stage != ~0u ? prewarm_find(prewarm_table, &r->ps, 0) : NULL;
    if (!vs || (r->kind == 1 && r->ps.stage != ~0u && !ps)) return;
    if (keep) { vs->keep = 1; if (ps) ps->keep = 1; }
    id<MTLLibrary> vlib = nil, plib = nil;
    id<MTLFunction> vfn = nil, pfn = nil;
    if (prewarm_ready(me, vs, &vlib, &vfn) && (!ps || prewarm_ready(me, ps, &plib, &pfn)) && r->kind == 1) {
        PipeKey k = r->key;
        key_with_program(&k, ps ? ps->color_mask : 0, ps != NULL, ps && ps->writes_depth);
        k.vs = (Shader *)vs; k.ps = (Shader *)ps;
        int mine = 0;
        AcquireSRWLockExclusive(&warm_lock);
        WarmPipe *w = warm_pipe(&k, &mine);
        if (w && !mine && w->state == WP_CACHED && keep) { w->state = WP_MAKING; mine = 1; }
        ReleaseSRWLockExclusive(&warm_lock);
        if (w && mine) {
            char a[40], b[40];
            snprintf(a, sizeof a, "vs_%016llx", (unsigned long long)vs->k.hash);
            snprintf(b, sizeof b, "ps_%016llx", ps ? (unsigned long long)ps->k.hash : 0);
            int text = (!vs->entry || warm_from_text(me, vs, &vlib, &vfn)) && (!ps || !ps->entry || warm_from_text(me, ps, &plib, &pfn));
            id<MTLRenderPipelineState> pso = text ? make_pso(me, &k, vfn, plib, nil, a, b, nil) : nil;
            AcquireSRWLockExclusive(&warm_lock);
            Pipeline *p = w->waiter;
            w->waiter = NULL;
            if (p) keep = 1;
            w->state = !pso ? WP_FAILED : keep || warm_keep[i] ? WP_READY : WP_CACHED;
            w->pso = w->state == WP_READY ? pso : nil;
            ReleaseSRWLockExclusive(&warm_lock);
            if (p) {
                p->pso = pso;
                if (pso) InterlockedIncrement64((volatile LONG64 *)&gfx_stat_pipelines);
                publish(&p->state, pso ? 1 : 2);
                InterlockedDecrement(&compiles_pending);
            }
            if (!pso) warm_stat.failed++;
        }
    }
    if (keep) return;
    AcquireSRWLockExclusive(&warm_lock);   /* (its programs given back too, unless something else has them) */
    for (int n = 0; n < 2; n++) {
        Prewarm *p = n ? ps : vs;
        if (p && !p->keep && !p->entry && p->state == PW_READY) { p->lib = nil; p->fn = nil; p->cs = nil; p->state = PW_LISTED; }
    }
    ReleaseSRWLockExclusive(&warm_lock);
    if (vs->entry) warm_text_drop(vs);
    if (ps && ps->entry) warm_text_drop(ps);
}

/* ---- what is made next ------------------------------------------------------------------ */
int game_fight_on(void), game_fight_stale(void);   /* (hle_fight_test.c; stale: the flag is set, but its match was left) */
static int fight_now(void) { return game_fight_on() && !game_fight_stale(); }   /* (as gpu_vk.c's) */

/* (under warm_lock) a group's next record, or -1 */
static LONG warm_from(WarmGroup *g, int keep) {
    while (g->next < g->n) {
        u32 i = g->idx[g->next++];
        if (warm_state[i] && !(keep && warm_state[i] == 3)) {
            if (keep) warm_keep[i] = 1;   /* (being made to be given back: warm_job) */
            continue;
        }
        if (keep) warm_keep[i] = 1;
        warm_state[i] = 1;
        return (LONG)i;
    }
    return -1;
}
static int warm_probable(const WarmGroup *g) { return g->kind == WG_MAYBE || (g->kind == WG_PAIR && g->key2); }   /* (gpu_vk.c: not waited for) */

/* A fight that rolls back (an online match, a Local Wireless room's): all but the match's own stands still until it is over. Metal's
 * compiler works in a process of its own, with some two processors for two threads here, and a first start has thousands to make when
 * its first match begins: a rollback of two frames took 7.9 ms beside it, 4.5 without (an M4 without a fan; two and three runs). A thread
 * asks for one at a time, so it is quiet as soon as the last one is there; what the picture lacks is made as the game's own (enqueue).
 * Every fight, with rollback or without: all is made before one plays, and nothing in a match. SSBU_WARM_REST=0: never; 1: only in a
 * fight that rolls back. */
int rb_net_fight_now(void);   /* (hle_rb_core.c) */
static int warm_rests(void) {
    static int how = -1;
    if (how < 0) { const char *e = getenv("SSBU_WARM_REST"); how = e && *e ? atoi(e) : 2; }
    return how == 2 || (how == 1 && rb_net_fight_now());
}
static volatile LONG warm_loading;   /* (a match is set up, and its fight not seen yet) */
static void warm_note(int *said, const char *what) {   /* (under warm_lock; once) */
    if (!(*said)++) fprintf(stderr, "[gfx] prewarm: %s, the last ones under way, %.1f s after the threads began (%u made, %u more for Metal's cache)\n", what, (rt_clock_ns() - warm_t0) / 1e9, warm_stat.made, warm_stat.dropped);
}

/* (a compiler thread with nothing of the game's to do) the next record, or -1. During a fight only its own and any fight's, on
 * the threads the game's shaders have. */
static LONG warm_next(u32 thread, int *keep) {
    if (!warm_left) return -1;
    int urgent = warm_urgent > 0, fight = !urgent && fight_now();
    if (thread >= (urgent ? ncompilers : fight ? warm_thread_base : warm_thread_bg)) return -1;
    if (!urgent && !thread) return -1;   /* (the first stays free for the game's own) */
    LONG i = -1;
    *keep = 1;
    if (fight) warm_loading = 0;
    AcquireSRWLockExclusive(&warm_lock);
    if (!warm_match) i = warm_from(&warm_groups[WG_FIRST], 1);
    for (int maybe = 0; i < 0 && maybe < 2 - fight; maybe++) {
        if (maybe && (i = warm_from(&warm_groups[WG_OFTEN], 1)) >= 0) break;
        if (maybe && (i = warm_from(&warm_groups[WG_OWN], 1)) >= 0) break;
        for (;;) {
            WarmGroup *best = NULL;
            for (u32 g = WG_FIGHTER; g < warm_ngroups; g++) {
                WarmGroup *w = &warm_groups[g];
                if (warm_match && w->wanted >= warm_match && w->next < w->n && warm_probable(w) == maybe && (!best || w->wanted > best->wanted)) best = w;
            }
            if (!best || (i = warm_from(best, 1)) >= 0) break;
        }
    }
    if (i < 0 && fight && warm_rests()) { ReleaseSRWLockExclusive(&warm_lock); return -1; }
    static u32 turn;   /* (the other menus' and what a match often needs by turns: nobody knows which the player comes to first) */
    if (i < 0 && !warm_match && turn++ % 2) i = warm_from(&warm_groups[WG_BOOT], 1);
    if (i < 0) i = warm_from(&warm_groups[WG_OFTEN], 1);
    if (i < 0) i = warm_from(&warm_groups[WG_OWN], 1);   /* (after those: this Mac's own are of every match so far) */
    if (i < 0 && !fight && !warm_loading) i = warm_from(&warm_groups[WG_BOOT], 1);
    if (i < 0) i = warm_from(&warm_groups[WG_COMMON], 1);   /* (while a match loads, before the menus': its fight draws with some, and may leave no thread to them) */
    if (i < 0 && !fight) i = warm_from(&warm_groups[WG_BOOT], 1);
    while (i < 0 && !fight) {   /* (the stage screen's choice) */
        WarmGroup *best = NULL;
        for (u32 g = WG_FIGHTER; g < warm_ngroups; g++)
            if (warm_groups[g].likely && warm_groups[g].next < warm_groups[g].n && (!best || warm_groups[g].likely > best->likely)) best = &warm_groups[g];
        if (!best) break;
        i = warm_from(best, 1);
    }
    static int said_any, said_all;
    if (i < 0 && !fight) warm_note(&said_any, "the menus' and any fight's");
    if (i < 0 && !fight && (i = warm_from(&warm_groups[WG_PLAYED], 1)) >= 0 && warm_recs[i].vs.stage != SHADER_COMPUTE) {
        warm_keep[i] = 0;   /* (for Metal's cache too: a compute program alone is worth its place) */
        *keep = 0;
    }
    if (i < 0 && !fight && !urgent && thread < warm_thread_base && ![NSProcessInfo processInfo].lowPowerModeEnabled) {   /* (for Metal's cache) */
        *keep = 0;
        for (u32 g = WG_FIGHTER; g < warm_ngroups && i < 0; g++) if (warm_groups[g].kind != WG_PAIR && warm_groups[g].kind != WG_MAYBE) i = warm_from(&warm_groups[g], 0);
        for (u32 g = WG_FIGHTER; g < warm_ngroups && i < 0; g++) if (warm_groups[g].kind == WG_MAYBE) i = warm_from(&warm_groups[g], 0);
        if (i < 0) i = warm_from(&warm_groups[WG_REST], 0);
        if (i < 0) { warm_left = 0; warm_note(&said_all, "all of the lists"); }
    }
    ReleaseSRWLockExclusive(&warm_lock);
    return i;
}

/* "metal_made.bin": which shipped records this Mac's Metal has compiled before (a byte each), for this list, translator, macOS and GPU */
typedef struct MadeHead { char magic[8]; u32 n, list; char system[112]; } MadeHead;
static MadeHead made_head;
static void metal_system(char *text, size_t n) {   /* (what GPU code is good for: the translator, the GPU, macOS) */
    char build[64] = "";
    size_t size = sizeof build;
    sysctlbyname("kern.osversion", build, &size, NULL, 0);   /* (as "26C101"; in no language) */
    snprintf(text, n, "%u %s %s", shader_msl_version(), dev.name.UTF8String, build);
}
static void made_path(char *path, size_t n) { snprintf(path, n, "%s/metal_made.bin", cache_dir()); }
static void made_save(void) {
    char path[1200], tmp[1300];
    made_path(path, sizeof path);
    snprintf(tmp, sizeof tmp, "%s.%u.tmp", path, (unsigned)GetCurrentThreadId());
    u8 *b = malloc(warm_nshipped + 1);
    if (!b) return;
    AcquireSRWLockExclusive(&warm_lock);
    for (u32 i = 0; i < warm_nshipped; i++) b[i] = warm_state[i] >= 2 && !warm_archived[i];
    ReleaseSRWLockExclusive(&warm_lock);
    FILE *f = fopen(tmp, "wb");
    if (f) {
        int ok = fwrite(&made_head, sizeof made_head, 1, f) == 1 && fwrite(b, 1, warm_nshipped, f) == warm_nshipped;
        if (fclose(f) || !ok || rename(tmp, path)) unlink(tmp);
    }
    free(b);
}
static void made_load(void) {
    char path[1200];
    made_path(path, sizeof path);
    memcpy(made_head.magic, "OSMTLMD1", 8);
    made_head.n = warm_nshipped;
    for (u32 i = 0; i < warm_nshipped; i++) made_head.list = made_head.list * 31 + warm_recs[i].sum;
    metal_system(made_head.system, sizeof made_head.system);
    FILE *f = fopen(path, "rb");
    MadeHead h;
    if (f && fread(&h, sizeof h, 1, f) == 1 && !memcmp(&h, &made_head, sizeof h) && fread(warm_state, 1, warm_nshipped, f) == warm_nshipped) {
        for (u32 i = 0; i < warm_nshipped; i++) warm_state[i] = warm_state[i] ? 3 : 0;
    } else memset(warm_state, 0, warm_nrecs);
    if (f) fclose(f);
}

/* (on a compiler thread, now and then) What the game asked for and was not there, fight by fight: 0 and 0 is what it should say. */
static void warm_count(void) {
    static int was;
    static u32 programs, pipelines, made;
    int now = fight_now();
    if (now == was) return;
    was = now;
    AcquireSRWLockExclusive(&warm_lock);
    if (now) { programs = warm_absent.programs; pipelines = warm_absent.pipelines; made = warm_stat.made + warm_stat.dropped; }
    else fprintf(stderr, "[gfx] shaders missing in this fight: %u programs and %u pipelines were not there when the game first drew with them, and %u listed ones were made ahead in it (%u and %u missing since the start)\n",
                 warm_absent.programs - programs, warm_absent.pipelines - pipelines, warm_stat.made + warm_stat.dropped - made, warm_absent.programs, warm_absent.pipelines);
    ReleaseSRWLockExclusive(&warm_lock);
}

/* (on a compiler thread) */
static void warm_job(struct Compiler *me, u32 i, int keep) {
    warm_make(me, i, keep);
    AcquireSRWLockExclusive(&warm_lock);
    if (!keep && warm_keep[i]) {   /* (a match asked for it meanwhile, and waits) */
        ReleaseSRWLockExclusive(&warm_lock);
        warm_make(me, i, keep = 1);
        AcquireSRWLockExclusive(&warm_lock);
    }
    warm_state[i] = keep ? 2 : 3;
    u32 n = keep ? ++warm_stat.made : ++warm_stat.dropped;
    ReleaseSRWLockExclusive(&warm_lock);
    if (n % 512 == 0) made_save();
}

/* (under warm_lock) a group's records not there yet; its compute programs of them */
static u32 warm_missing(const WarmGroup *g, u32 upto, u32 *compute) {
    u32 n = 0;
    for (u32 k = 0; k < g->n && k < upto; k++) if (warm_state[g->idx[k]] != 2) { n++; *compute += warm_recs[g->idx[k]].kind == 2; }
    return n;
}

/* ---- the lists read --------------------------------------------------------------------- */
static u8 *warm_file(const char *path, size_t *size) {   /* (a NUL after it) */
    FILE *f = fopen(path, "rb");
    if (!f) return NULL;
    fseek(f, 0, SEEK_END);
    long n = ftell(f);
    fseek(f, 0, SEEK_SET);
    u8 *b = n > 0 ? malloc((size_t)n + 1) : NULL;
    if (b && fread(b, 1, (size_t)n, f) == (size_t)n) { b[n] = 0; *size = (size_t)n; }
    else { free(b); b = NULL; }
    fclose(f);
    return b;
}

/* (gpu_vk.c's PipeKey, as its file has it, into this renderer's; 0: a format the game does not use here) */
static int warm_from_vk(const u8 *rec, WarmRec *r) {
    memset(r, 0, sizeof *r);
    memcpy(&r->kind, rec, 4); memcpy(&r->sum, rec + 4, 4);
    memcpy(&r->vs, rec + 8, 24); memcpy(&r->ps, rec + 32, 24);
    if (r->kind == 2) return 1;
    u32 w[92];   /* after the two modules: 9 words of state, two stencil faces of 4, ncolor, 8 formats, the depth's, 8 blends of 8 */
    memcpy(w, rec + 56 + 16, sizeof w);
    const u32 *color = w + 18, *blend = w + 27;
    static const u8 factor[19] = {MTLBlendFactorZero, MTLBlendFactorOne, MTLBlendFactorSourceColor, MTLBlendFactorOneMinusSourceColor, MTLBlendFactorDestinationColor,
        MTLBlendFactorOneMinusDestinationColor, MTLBlendFactorSourceAlpha, MTLBlendFactorOneMinusSourceAlpha, MTLBlendFactorDestinationAlpha,
        MTLBlendFactorOneMinusDestinationAlpha, MTLBlendFactorBlendColor, MTLBlendFactorOneMinusBlendColor, MTLBlendFactorBlendAlpha, MTLBlendFactorOneMinusBlendAlpha,
        MTLBlendFactorSourceAlphaSaturated, MTLBlendFactorSource1Color, MTLBlendFactorOneMinusSource1Color, MTLBlendFactorSource1Alpha, MTLBlendFactorOneMinusSource1Alpha};
    for (u32 i = 0; i < w[17] && i < 8; i++) {
        MTLPixelFormat f;
        switch (color[i]) {   /* (VkFormat) */
        case 0: continue;
        case 4: f = MTLPixelFormatB5G6R5Unorm; break;
        case 8: f = MTLPixelFormatBGR5A1Unorm; break;
        case 9: f = MTLPixelFormatR8Unorm; break;
        case 16: f = MTLPixelFormatRG8Unorm; break;
        case 37: f = MTLPixelFormatRGBA8Unorm; break;
        case 38: f = MTLPixelFormatRGBA8Snorm; break;
        case 43: f = MTLPixelFormatRGBA8Unorm_sRGB; break;
        case 44: f = MTLPixelFormatBGRA8Unorm; break;
        case 50: f = MTLPixelFormatBGRA8Unorm_sRGB; break;
        case 64: f = MTLPixelFormatRGB10A2Unorm; break;
        case 70: f = MTLPixelFormatR16Unorm; break;
        case 76: f = MTLPixelFormatR16Float; break;
        case 77: f = MTLPixelFormatRG16Unorm; break;
        case 83: f = MTLPixelFormatRG16Float; break;
        case 97: f = MTLPixelFormatRGBA16Float; break;
        case 100: f = MTLPixelFormatR32Float; break;
        case 122: f = MTLPixelFormatRG11B10Float; break;
        default: return 0;
        }
        const u32 *b = blend + 8 * i;
        r->key.color[i] = (u16)f;
        r->key.mask[i] = (u8)write_mask(b[7]);
        if (!b[0]) continue;
        for (u32 n = 2; n < 7; n++) if (n != 4 && b[n] > 18) return 0;
        u8 *d = r->key.blend[i];
        d[0] = 1; d[1] = (u8)b[1]; d[2] = factor[b[2]]; d[3] = factor[b[3]]; d[4] = (u8)b[4];   /* (the operations have the same numbers) */
        d[5] = (u8)alpha_factor(factor[b[5]]); d[6] = (u8)alpha_factor(factor[b[6]]);
    }
    switch (w[26]) {
    case 0: break;
    case 124: r->key.depth = (u16)MTLPixelFormatDepth16Unorm; break;
    case 126: r->key.depth = (u16)MTLPixelFormatDepth32Float; break;
    case 129: case 130: r->key.depth = r->key.stencil = (u16)MTLPixelFormatDepth32Float_Stencil8; break;
    default: return 0;
    }
    return 1;
}

static WarmGroup *warm_group(u32 kind, u64 key, u64 key2) {
    for (u32 g = WG_FIGHTER; g < warm_ngroups; g++) if (warm_groups[g].kind == kind && warm_groups[g].key == key && warm_groups[g].key2 == key2) return &warm_groups[g];
    if (warm_ngroups % 256 == 0 || !warm_groups) warm_groups = realloc(warm_groups, sizeof *warm_groups * (warm_ngroups + 256));
    memset(&warm_groups[warm_ngroups], 0, sizeof *warm_groups);
    warm_groups[warm_ngroups].kind = kind; warm_groups[warm_ngroups].key = key; warm_groups[warm_ngroups].key2 = key2;
    return &warm_groups[warm_ngroups++];
}
static void group_add(WarmGroup *g, u32 i) {
    if (g->n == g->cap) g->idx = realloc(g->idx, sizeof *g->idx * (g->cap = g->cap * 2 + 64));
    g->idx[g->n++] = i;
}

typedef struct SumAt { u32 sum, at; } SumAt;
static int sum_order(const void *a, const void *b) { u32 x = ((const SumAt *)a)->sum, y = ((const SumAt *)b)->sum; return x < y ? -1 : x > y; }

typedef struct { WarmKey k; long long written; } Found;
static int newest_first(const void *a, const void *b) {
    long long x = ((const Found *)a)->written, y = ((const Found *)b)->written;
    return x < y ? 1 : x > y ? -1 : 0;
}

#define WARM_FIRST 200   /* (without media/metal_first.txt: so many of the menus' records are the first ones, in the order of their first use) */
static WarmRec *warm_rec(void) {
    static u32 cap;
    if (warm_nrecs == cap) warm_recs = realloc(warm_recs, sizeof *warm_recs * (cap = cap * 2 + 8192));
    return &warm_recs[warm_nrecs++];
}

/* (a thread of its own, at the start) the lists, the pack's index and the cache's files, then the compiler threads are woken */
static DWORD WINAPI warm_used_main(void *file);
static void ready_load(Prewarm *table);
static u32 ready_mark(Prewarm *table);
static DWORD WINAPI prewarm_main(void *unused) {
    (void)unused;
    SetThreadDescription(GetCurrentThread(), L"shader prewarm");
    warm_t0 = rt_clock_ns();
    warm_bytes0 = private_bytes();
    Prewarm *table = calloc(PREWARM_SLOTS, sizeof *table);
    if (!table) return 0;
    char path[1200];
    size_t size = 0, gsize = 0;
    for (u32 k = 0; k < WG_FIGHTER; k++) { warm_group(k, 0, 0); }

    /* the texts: the pack's, then the files the game wrote (those it used are made ready even when no list has them) */
    u32 npack = 0;
    snprintf(path, sizeof path, "%s/ahead_m%u.pack", cache_dir(), shader_msl_version());
    int fd = open(path, O_RDONLY);
    struct stat st;
    if (fd >= 0 && !fstat(fd, &st) && st.st_size > 16) {
        void *m = mmap(NULL, (size_t)st.st_size, PROT_READ, MAP_PRIVATE, fd, 0);
        if (m != MAP_FAILED) { pack_data = m; pack_size = (size_t)st.st_size; }
    }
    if (fd >= 0) close(fd);
    if (pack_data && !memcmp(pack_data, "OSMSLPK1", 8)) {   /* a count, then {key, place, size, text's size}, then the texts (xz) */
        memcpy(&npack, pack_data + 8, 4);
        if (16 + (u64)npack * 40 > pack_size || npack > PREWARM_SLOTS / 2) npack = 0;
        for (u32 i = 0; i < npack; i++) {
            const u8 *e = pack_data + 16 + (size_t)i * 40;
            WarmKey k;
            u64 at;
            u32 n[2];
            memcpy(&k, e, 24); memcpy(&at, e + 24, 8); memcpy(n, e + 32, 8);
            if (at > pack_size || n[0] > pack_size - at || !n[0] || n[1] > (64u << 20)) continue;
            Prewarm *p = prewarm_find(table, &k, 1);
            if (p) { p->state = PW_LISTED; p->at = at; p->size = n[0]; p->raw = n[1]; }
        }
    }
    Found *found = NULL;
    u32 nfound = 0, cap = 0;
    char prefix[32];
    snprintf(prefix, sizeof prefix, "m%u_", shader_msl_version());
    DIR *d = opendir(cache_dir());
    for (struct dirent *e; d && (e = readdir(d));) {
        unsigned version, vs_outputs;
        char stage_name[4];
        unsigned long long hash, tables;
        if (strncmp(e->d_name, prefix, strlen(prefix)) || sscanf(e->d_name, "m%u_%2[a-z]_%16llx_%8x_%16llx.metal", &version, stage_name, &hash, &vs_outputs, &tables) != 5) continue;
        size_t len = strlen(e->d_name);
        int stage = !strcmp(stage_name, "vs") ? SHADER_VERTEX : !strcmp(stage_name, "ps") ? SHADER_PIXEL : !strcmp(stage_name, "cs") ? SHADER_COMPUTE : -1;
        if (stage < 0 || strcmp(e->d_name + len - 6, ".metal") || nfound >= PREWARM_SLOTS / 4) continue;
        snprintf(path, sizeof path, "%s/%s", cache_dir(), e->d_name);
        if (stat(path, &st)) continue;
        WarmKey k = {hash, tables, vs_outputs, (u32)stage};
        Prewarm *p = prewarm_find(table, &k, 1);
        if (p) p->state = PW_LISTED;
        if ((long long)st.st_mtime < SHADER_CACHE_PLAYED_UNIX) continue;
        if (nfound == cap) found = realloc(found, sizeof *found * (cap = cap * 2 + 1024));
        found[nfound].k = k;
        found[nfound++].written = (long long)st.st_mtime;
    }
    if (d) closedir(d);
    if (!ready_making) ready_load(table);

    /* the shipped records whose programs' texts are there */
    u8 *list = warm_file("media/vulkan_pipelines.warm", &size), *groups = warm_file("media/vulkan_pipelines.groups", &gsize);
    u32 head[6] = {0}, nlisted = 0;
    if (list && size > 32) memcpy(head, list + 8, sizeof head);
    if (list && !memcmp(list, "OSVKWRM", 8) && head[0] == 440 && head[1] == 384 && head[4] == 1 && groups)
        for (size_t at = 32; at + 440 <= size; at += 440) {
            WarmRec r;
            nlisted++;
            if (!warm_from_vk(list + at, &r)) continue;
            if (!prewarm_find(table, &r.vs, 0) || (r.kind == 1 && r.ps.stage != ~0u && !prewarm_find(table, &r.ps, 0))) continue;
            *warm_rec() = r;
        }
    else if (list || groups) fprintf(stderr, "[gfx] prewarm: media/vulkan_pipelines.warm is not a list this build reads\n");
    free(list);
    /* what this renderer draws with and that list has not (tools/mac/metal_first.py), in this Mac's own list's form */
    OwnHead want = {"OSMTLPW", sizeof(WarmRec), OWN_LIST_VERSION};
    u8 *more = warm_file("media/metal_pipelines.more", &size);
    if (more && size >= sizeof want && !memcmp(more, &want, sizeof want))
        for (size_t at = sizeof want; at + sizeof(WarmRec) <= size; at += sizeof(WarmRec)) {
            WarmRec r;
            memcpy(&r, more + at, sizeof r);
            r.key.vs = r.key.ps = NULL;
            nlisted++;
            if (r.kind != 1 || !prewarm_find(table, &r.vs, 0) || (r.ps.stage != ~0u && !prewarm_find(table, &r.ps, 0))) continue;
            *warm_rec() = r;
        }
    else if (more) fprintf(stderr, "[gfx] prewarm: media/metal_pipelines.more is not a list this build reads\n");
    free(more);
    warm_nshipped = warm_nrecs;
    /* this Mac's own */
    snprintf(path, sizeof path, "%s/metal_pipelines.warm", cache_dir());
    u8 *own = warm_file(path, &size);
    int own_good = own && size >= sizeof want && !memcmp(own, &want, sizeof want);
    if (own_good)
        for (size_t at = sizeof want; at + sizeof(WarmRec) <= size && warm_nrecs - warm_nshipped < 8192; at += sizeof(WarmRec)) {
            WarmRec r;
            memcpy(&r, own + at, sizeof r);
            r.key.vs = r.key.ps = NULL;
            if (r.kind != 1 || !prewarm_find(table, &r.vs, 0) || (r.ps.stage != ~0u && !prewarm_find(table, &r.ps, 0))) continue;
            group_add(&warm_groups[WG_OWN], warm_nrecs);
            *warm_rec() = r;
        }
    free(own);
    FILE *of = ready_making ? NULL : fopen(path, own_good ? "ab" : "wb");
    if (of && !own_good) { fwrite(&want, sizeof want, 1, of); fflush(of); }
    /* the programs it used, newest first */
    if (found) qsort(found, nfound, sizeof *found, newest_first);
    for (u32 i = 0; i < nfound; i++) {
        WarmRec r = {.kind = 3, .vs = found[i].k};
        group_add(&warm_groups[WG_PLAYED], warm_nrecs);
        *warm_rec() = r;
    }
    free(found);

    /* the groups */
    SumAt *sums = malloc(sizeof *sums * (warm_nshipped + 1));
    u8 *any = calloc(warm_nrecs + 1, 1);
    warm_state = calloc(warm_nrecs + 1, 1);
    warm_keep = calloc(warm_nrecs + 1, 1);
    warm_archived = calloc(warm_nrecs + 1, 1);
    if (!sums || !any || !warm_state || !warm_keep || !warm_archived) return 0;
    for (u32 i = 0; i < warm_nshipped; i++) sums[i] = (SumAt){warm_recs[i].sum, i};
    qsort(sums, warm_nshipped, sizeof *sums, sum_order);
    /* (media/metal_first.txt, of the shipped records: those the way to a match draws with, and those many matches do) */
    char *first = (char *)warm_file("media/metal_first.txt", &gsize), *line_at = NULL;
    for (char *line = first ? strtok_r(first, "\r\n", &line_at) : NULL; line; line = strtok_r(NULL, "\r\n", &line_at)) {
        char *at = NULL, *kind = strtok_r(line, " ", &at);
        WarmGroup *g = !kind ? NULL : !strcmp(kind, "menus") ? &warm_groups[WG_FIRST] : !strcmp(kind, "match") || !strcmp(kind, "more") ? &warm_groups[WG_OFTEN] : NULL;
        int must = kind && !strcmp(kind, "match");
        for (char *s; g && (s = strtok_r(NULL, " ", &at));) {
            u32 sum = (u32)strtoul(s, NULL, 16), lo = 0, hi = warm_nshipped;
            while (lo < hi) { u32 mid = (lo + hi) / 2; if (sums[mid].sum < sum) lo = mid + 1; else hi = mid; }
            for (; lo < warm_nshipped && sums[lo].sum == sum; lo++) if (!any[sums[lo].at]) { group_add(g, sums[lo].at); any[sums[lo].at] = 2; }
        }
        if (must) warm_must = g->n;
    }
    for (char *line = groups ? strtok_r((char *)groups, "\r\n", &line_at) : NULL; line; line = strtok_r(NULL, "\r\n", &line_at)) {
        char *at = NULL, *kind = strtok_r(line, " ", &at), *a = NULL, *b = NULL;
        if (!kind || *kind == '#') continue;
        u32 k = !strcmp(kind, "boot") ? WG_BOOT : !strcmp(kind, "common") ? WG_COMMON : !strcmp(kind, "fighter") ? WG_FIGHTER : !strcmp(kind, "stage") ? WG_STAGE
              : !strcmp(kind, "maybe") ? WG_MAYBE : !strcmp(kind, "pair") ? WG_PAIR : ~0u;
        if (k == ~0u || (k >= WG_FIGHTER && !(a = strtok_r(NULL, " ", &at))) || (k == WG_PAIR && !(b = strtok_r(NULL, " ", &at)))) continue;
        WarmGroup *g = k < WG_FIGHTER ? &warm_groups[k] : warm_group(k, strtoull(a, NULL, 16), b ? strtoull(b, NULL, 16) : 0);
        for (char *s; (s = strtok_r(NULL, " ", &at));) {
            u32 sum = (u32)strtoul(s, NULL, 16), lo = 0, hi = warm_nshipped;
            while (lo < hi) { u32 mid = (lo + hi) / 2; if (sums[mid].sum < sum) lo = mid + 1; else hi = mid; }
            for (; lo < warm_nshipped && sums[lo].sum == sum; lo++) {
                u32 i = sums[lo].at;
                WarmGroup *to = warm_recs[i].kind == 2 ? &warm_groups[WG_COMMON] : g;   /* (a compute program: any fight's, as gpu_vk.c has it) */
                if (any[i] == 2 || (to != g && any[i])) continue;
                if (!first && k == WG_BOOT && g->n < WARM_FIRST) to = &warm_groups[WG_FIRST];
                if (!first && k == WG_COMMON) to = &warm_groups[WG_OFTEN];
                group_add(to, i);
                any[i] = 1;
            }
        }
    }
    free(groups);
    free(first);
    free(sums);
    for (u32 i = 0; i < warm_nshipped; i++) if (!any[i]) group_add(&warm_groups[WG_REST], i);
    free(any);
    made_load();
    u32 before = 0, there = ready_making ? 0 : ready_mark(table);
    for (u32 i = 0; i < warm_nshipped; i++) before += warm_state[i] == 3;
    /* (each group's compute programs first: the longest) */
    for (u32 g = 0; g < warm_ngroups; g++)
        for (u32 k = 0, to = 0; k < warm_groups[g].n; k++) {
            u32 *x = warm_groups[g].idx, i = x[k];
            if (warm_recs[i].kind != 2) continue;
            memmove(x + to + 1, x + to, (k - to) * sizeof *x);
            x[to++] = i;
        }
    fprintf(stderr, "[gfx] prewarm: %u of %u listed pipelines have their programs' text (%u in the pack): %u + %u for the menus, %u + %u for any fight, %u this Mac's own; "
            "%u programs used before; %u made at the set-up and there, %u compiled by this macOS before; %.0f ms to read\n", warm_nshipped, nlisted, npack, warm_groups[WG_FIRST].n,
            warm_groups[WG_BOOT].n, warm_groups[WG_OFTEN].n, warm_groups[WG_COMMON].n, warm_groups[WG_OWN].n, warm_groups[WG_PLAYED].n, there, before, (rt_clock_ns() - warm_t0) / 1e6);
    AcquireSRWLockExclusive(&warm_lock);
    own_file = of;
    prewarm_table = table;
    warm_left = 1;
    ReleaseSRWLockExclusive(&warm_lock);
    WakeAllConditionVariable(&jobs_cv);
    if (getenv("SSBU_WARM_USED")) CloseHandle(CreateThread(NULL, 0, warm_used_main, getenv("SSBU_WARM_USED"), 0, NULL));
    return 0;
}

/* SSBU_WARM_USED=<file>: every ten seconds the shipped records the game has drawn with, "<1 the menus, 2 a match> <sum>" a line (tools/mac/metal_first.py
 * counts them over many runs) */
static DWORD WINAPI warm_used_main(void *file) {
    for (;;) {
        Sleep(10000);
        if (!prewarm_table) continue;
        FILE *f = fopen(file, "w");
        if (!f) return 0;
        for (u32 i = 0; i < warm_nshipped; i++) {
            const WarmRec *r = &warm_recs[i];
            Prewarm *vs = prewarm_find(prewarm_table, &r->vs, 0), *ps = r->ps.stage != ~0u ? prewarm_find(prewarm_table, &r->ps, 0) : NULL;
            if (r->kind != 1) { if (vs->used) fprintf(f, "%d %x\n", vs->used, r->sum); continue; }
            PipeKey k = r->key;
            int made = 0;
            key_with_program(&k, ps ? ps->color_mask : 0, ps != NULL, ps && ps->writes_depth);
            k.vs = (Shader *)vs; k.ps = (Shader *)ps;
            AcquireSRWLockExclusive(&warm_lock);
            u32 h = key_hash(&k, sizeof k) & (WARM_PIPES - 1);
            WarmPipe *w = NULL;
            for (; warm_pipes && (w = warm_pipes[h]) && memcmp(&w->key, &k, sizeof k); h = (h + 1) & (WARM_PIPES - 1)) {}
            if (w) made = w->used;
            ReleaseSRWLockExclusive(&warm_lock);
            if (made) fprintf(f, "%d %x\n", made, r->sum);
        }
        fclose(f);
    }
}

/* ---- the waits -------------------------------------------------------------------------- */
void watchdog_pause(int on);   /* (debug_watchdog.c) */

/* (the first present) */
static void warm_gate(void) {
    const char *set = getenv("SSBU_SHADER_PREWARM_WAIT");
    double limit = set && *set ? atof(set) : 30;
    u64 t0 = rt_clock_ns();
    if (limit <= 0 || !prewarm_on) return;
    InterlockedIncrement(&warm_urgent);
    watchdog_pause(1);
    int last = -1;
    u32 n = 0, left = 0;
    while ((rt_clock_ns() - t0) / 1e9 < limit) {
        AcquireSRWLockExclusive(&warm_lock);
        int there = prewarm_table != NULL;
        n = left = 0;
        if (there) {
            const WarmGroup *b = &warm_groups[WG_FIRST];
            n = b->n;
            for (u32 k = 0; k < n; k++) left += warm_state[b->idx[k]] != 2;
        }
        ReleaseSRWLockExclusive(&warm_lock);
        if (there && !left) break;
        int pct = there && n ? (int)((n - left) * 100 / n) : 0;
        if (pct != last && (rt_clock_ns() - t0) / 1e9 > 0.3) {
            char note[64];
            snprintf(note, sizeof note, "Shaders %d%%", last = pct);
            display_loading_note(note);
        }
        Sleep(10);
    }
    display_loading_note(NULL);
    watchdog_pause(0);
    InterlockedDecrement(&warm_urgent);
    fprintf(stderr, "[gfx] shader loading: the first frame waited %.1f s for %u of the menus' pipelines (%u left)\n", (rt_clock_ns() - t0) / 1e9, n, left);
}

/* (hle_fight_test.c, as gpu_vk.c's vk_match_want, vk_match_wait and vk_warm_hint) */
void gfx_match_want(unsigned long long key, int first) {
    if (!prewarm_table) return;
    AcquireSRWLockExclusive(&warm_lock);
    LONG seq = ++warm_seq;
    if (first) { warm_match = seq; warm_loading = 1; }
    warm_left = 1;   /* (0 once the menus had all made: what was given back is to be made again, and the match waits for it) */
    for (u32 g = WG_FIGHTER; g < warm_ngroups; g++) {
        WarmGroup *w = &warm_groups[g];
        if (w->kind == WG_PAIR) {
            if (key == w->key) w->want_a = seq;
            if (w->key2 && key == w->key2) w->want_b = seq;
            if (w->want_a < warm_match || (w->key2 && w->want_b < warm_match) || w->wanted >= warm_match) continue;
        } else if (w->key != key) continue;
        w->wanted = seq;
        w->next = 0;   /* (again those made and given back) */
    }
    ReleaseSRWLockExclusive(&warm_lock);
    WakeAllConditionVariable(&jobs_cv);
}

#define MATCH_MORE_S 15   /* (what only some matches draw with - metal_first.txt's "more", and this Mac's own of every match so far:
 * 3,500 after some sixty - is waited for no longer than that) */
void (*gfx_wait_hook)(void);   /* (online: the other games hear this one is still loading) */
void gfx_match_wait(void) {
    const char *set = getenv("SSBU_SHADER_MATCH_WAIT");
    double limit = set && *set ? atof(set) : 30;
    if (!prewarm_table || limit <= 0) return;
    u64 t0 = rt_clock_ns(), alone = 0;
    u32 before = 0, left = 0, compute = 0;
    for (int waited = 0;; waited++) {
        AcquireSRWLockExclusive(&warm_lock);
        compute = 0;
        int more = (rt_clock_ns() - t0) / 1e9 < MATCH_MORE_S;
        left = warm_missing(&warm_groups[WG_OFTEN], more ? ~0u : warm_must, &compute) + (more ? warm_missing(&warm_groups[WG_OWN], ~0u, &compute) : 0);
        for (u32 g = WG_FIGHTER; g < warm_ngroups; g++)
            if (warm_match && warm_groups[g].wanted >= warm_match && !warm_probable(&warm_groups[g])) left += warm_missing(&warm_groups[g], ~0u, &compute);
        ReleaseSRWLockExclusive(&warm_lock);
        if (!waited) before = left;
        if (left > compute) alone = 0;
        else if (!alone) alone = rt_clock_ns();
        if (!left || (alone && (rt_clock_ns() - alone) / 1e9 > 3) || (rt_clock_ns() - t0) / 1e9 >= limit) {
            if (waited) { InterlockedDecrement(&warm_urgent); watchdog_pause(0); }
            break;
        }
        if (!waited) { watchdog_pause(1); InterlockedIncrement(&warm_urgent); WakeAllConditionVariable(&jobs_cv); }
        if (gfx_wait_hook) gfx_wait_hook();
        Sleep(10);
    }
    fprintf(stderr, "[gfx] match shaders: the match waited %.1f s for %u of its pipelines (many fights', its fighters' and stage's; %u left, %u of them compute "
            "programs); %u made so far, %u for later, memory %.0f -> %.0f MB\n", (rt_clock_ns() - t0) / 1e9, before, left, compute, warm_stat.made, warm_stat.dropped,
            warm_bytes0 / 1048576.0, private_bytes() / 1048576.0);
}

/* (hle_rb_core.c) A networked match's set-up begins, before the games agree on it: Vulkan's shader threads stop there (gpu_vk.c
 * vk_match_setup). Nothing here. */
void gfx_match_setup(void) {}
void gfx_match_refused(void) {}

void gfx_warm_hint(unsigned long long key, int pick) {
    if (!key || pick || !prewarm_table) return;
    AcquireSRWLockExclusive(&warm_lock);
    LONG seq = ++warm_seq;
    for (u32 g = WG_FIGHTER; g < warm_ngroups; g++) {
        WarmGroup *w = &warm_groups[g];
        if (w->key == key && (w->kind == WG_STAGE || (w->kind == WG_PAIR && !w->key2))) { w->likely = seq; w->next = 0; warm_left = 1; }
    }
    ReleaseSRWLockExclusive(&warm_lock);
    WakeAllConditionVariable(&jobs_cv);
}

/* (as the game ends) */
void gfx_closing(void) {
    if (!prewarm_table) return;
    made_save();
    fprintf(stderr, "[gfx] prewarm: %u pipelines and programs made ahead, %u more for Metal's cache (%u failed, %u programs without text); the game drew with %u of them, "
            "%u while they were being made, and made %u itself\n", warm_stat.made, warm_stat.dropped, warm_stat.failed, warm_stat.notext, warm_stat.taken, warm_stat.late, warm_stat.own);
}
