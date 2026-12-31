/* Every listed pipeline made at the set-up, and all of them there before the menu (gpu_metal.m includes this once, after
 * gpu_metal_warm.h).
 *
 * ssbu --warm-shaders <shader cache>, which the set-up runs, compiles what the lists name and keeps it in the shader cache as
 * Metal's binary archives, metal_ready_<nn>.marc, each with an index of ours beside it (.idx: the programs in it, with their
 * targets, and the pipelines). An archive holds the programs as Metal reads them (a library of its own: newLibraryWithURL opens
 * it) and the GPU's code of the pipelines, so a start compiles nothing: it opens the archives and makes every pipeline from them
 * (under 0.1 ms each), and nothing is left to make or to load in a match. Metal's own cache is not needed for these: that one
 * is found again only by a program whose path is as long as before, and macOS may empty it.
 *
 * As Metal writes an archive, five sevenths of it are the programs' code before the GPU's own (AIR), there twice, which nothing
 * reads once the pipelines are made: it is emptied (ready_slim) and the file stored compressed (tools/mac/fscomp.c), 73 MB to some 6
 * for 512 pipelines. Each archive is opened and all its pipelines made from it before it counts; one that fails so stays as Metal
 * wrote it. A pipeline that no archive has, of programs that one has, is made from the texts (warm_from_text).
 *
 * An archive is good for one macOS build, GPU and translator (the index says which); others are made anew. Each holds some
 * hundreds of pipelines and counts once its index is there, so a set-up cut short goes on after the last one, and an update makes
 * only what its lists have more. Without archives all is as gpu_metal_warm.h has it: made behind the menus.
 *
 * SSBU_METAL_READY=0: the archives are not read. SSBU_READY_CHUNK=<n>: pipelines an archive. SSBU_READY_MOST=<n>: --warm-shaders
 * makes that many and ends (tests). */
#include <dirent.h>
#include <dispatch/dispatch.h>
#include <os/lock.h>
#include <removefile.h>
#include <sys/file.h>

#define FSCOMP_PART
#define fail fscomp_fail
#define flush fscomp_flush
#define one fscomp_one
#include "../../tools/mac/fscomp.c"
#undef fail
#undef flush
#undef one
#undef BLK
#undef MIN_SIZE
#undef MAX_SIZE

typedef struct ReadyHead { char magic[8]; u32 nprog, npipe, rec, pad; char system[112]; } ReadyHead;
typedef struct ReadyProg { WarmKey k; u32 mask, depth; } ReadyProg;
typedef struct ReadyPipe { u32 vs, ps; WarmRec r; } ReadyPipe;   /* (its programs: places in the index; ~0: none) */
#define READY_MAX 1000
static u32 ready_made, ready_programs, ready_archives, ready_missed;

static void ready_path(char *path, size_t n, u32 i, const char *ending) { snprintf(path, n, "%s/metal_ready_%02u.%s", cache_dir(), i, ending); }
static NSString *ready_name(const WarmKey *k) {   /* (a program's entry point: a library has one of each name) */
    return [NSString stringWithFormat:@"%s_%016llx_%08x_%016llx", k->stage == SHADER_VERTEX ? "vs" : k->stage == SHADER_PIXEL ? "ps" : "cs",
            (unsigned long long)k->hash, k->vs_outputs, (unsigned long long)k->table_hash];
}
static void ready_head(ReadyHead *h, u32 nprog, u32 npipe) {
    memset(h, 0, sizeof *h);
    memcpy(h->magic, "OSMTLRD2", 8);
    h->nprog = nprog; h->npipe = npipe; h->rec = sizeof(ReadyPipe);
    metal_system(h->system, sizeof h->system);
}
/* An archive's index, or NULL: none, another macOS's, cut short */
static ReadyHead *ready_index(u32 i, const ReadyProg **progs, const ReadyPipe **pipes) {
    char path[1200];
    size_t size = 0;
    ready_path(path, sizeof path, i, "idx");
    ReadyHead *h = (ReadyHead *)warm_file(path, &size), want;
    if (!h) return NULL;
    ready_head(&want, 0, 0);
    if (size >= sizeof *h) { want.nprog = h->nprog; want.npipe = h->npipe; }
    if (size < sizeof *h || memcmp(h, &want, sizeof want) || size != sizeof *h + (u64)h->nprog * sizeof(ReadyProg) + (u64)h->npipe * sizeof(ReadyPipe)) { free(h); return NULL; }
    *progs = (const ReadyProg *)(h + 1);
    *pipes = (const ReadyPipe *)(*progs + h->nprog);
    for (u32 n = 0; n < h->npipe; n++) if ((*pipes)[n].vs >= h->nprog || ((*pipes)[n].ps != ~0u && (*pipes)[n].ps >= h->nprog)) { free(h); return NULL; }
    return h;
}
static id<MTLFunction> ready_function(id<MTLLibrary> lib, const WarmKey *k, NSString *name) {
    if (k->stage != SHADER_PIXEL) return [lib newFunctionWithName:name];
    MTLFunctionConstantValues *cv = [MTLFunctionConstantValues new];
    u32 types = 0;
    [cv setConstantValue:&types type:MTLDataTypeUInt atIndex:SHADER_MSL_RT_TYPES];
    return [lib newFunctionWithName:name constantValues:cv error:nil];
}

/* One archive opened: its programs and pipelines among those made ahead, to stay. 0: it is not to be had. A pipeline is made of the
 * archive's own functions, also where another archive has the program too: with one's function asked of the other's code on two threads
 * Apple's driver stopped the program at every start (macOS 27.2, AGX's lock for a function's variants; --warm-shaders check). */
static int ready_open(Prewarm *table, u32 i) {
    const ReadyProg *progs;
    const ReadyPipe *pipes;
    ReadyHead *h = ready_index(i, &progs, &pipes);
    if (!h) return 0;
    char path[1200];
    ready_path(path, sizeof path, i, "marc");
    NSURL *url = [NSURL fileURLWithPath:@(path)];
    NSError *err = nil;
    MTLBinaryArchiveDescriptor *d = [MTLBinaryArchiveDescriptor new];
    d.url = url;
    /* One archive at a time: Metal grows blocks of up to 125 MB for each it opens, 0.35 GB in all, and malloc keeps them (macOS 27.2). Opened
     * together, two threads had such a set each, and the game some 0.35 GB more for the whole run. The pipelines are made side by side. */
    static os_unfair_lock one_at_a_time = OS_UNFAIR_LOCK_INIT;
    os_unfair_lock_lock(&one_at_a_time);
    id<MTLBinaryArchive> archive = [dev newBinaryArchiveWithDescriptor:d error:&err];
    os_unfair_lock_unlock(&one_at_a_time);
    id<MTLLibrary> lib = archive ? [dev newLibraryWithURL:url error:&err] : nil;
    if (!lib) {
        fprintf(stderr, "[gfx] %s: %s\n", path, first_error(err));
        free(h);
        return 0;
    }
    NSArray *from = @[archive];
    Prewarm **own = calloc(h->nprog + 1, sizeof *own);
    NSMutableArray *fns = [NSMutableArray arrayWithCapacity:h->nprog], *names = [NSMutableArray arrayWithCapacity:h->nprog];
    for (u32 n = 0; n < h->nprog; n++) {
        WarmKey k = progs[n].k;
        NSString *name = ready_name(&k);
        id<MTLFunction> fn = ready_function(lib, &k, name);
        id<MTLComputePipelineState> cs = nil;
        if (fn && k.stage == SHADER_COMPUTE) {
            MTLComputePipelineDescriptor *c = [MTLComputePipelineDescriptor new];
            c.computeFunction = fn;
            c.binaryArchives = from;
            cs = [dev newComputePipelineStateWithDescriptor:c options:MTLPipelineOptionFailOnBinaryArchiveMiss reflection:nil error:&err];
            if (!cs) fn = nil;
        }
        [fns addObject:fn ? (id)fn : [NSNull null]];
        [names addObject:name];
        if (!fn) continue;
        AcquireSRWLockExclusive(&warm_lock);
        Prewarm *p = prewarm_find(table, &k, 0);   /* (one without its text is the game's: a pipeline no archive has would want it) */
        if (p && p->state != PW_READY) {
            p->cs = cs; p->entry = name;   /* (the function itself goes with the archive: its pipelines are all made here) */
            p->color_mask = progs[n].mask; p->writes_depth = (u8)progs[n].depth;
            p->keep = 1;
            p->state = PW_READY;
            ready_programs++;
        }
        own[n] = p;
        ReleaseSRWLockExclusive(&warm_lock);
    }
    struct Compiler me = {0};
    for (u32 n = 0; n < h->npipe; n++) @autoreleasepool {
        PipeKey k = pipes[n].r.key;
        int mine = 0;
        Prewarm *vs = own[pipes[n].vs], *ps = pipes[n].ps != ~0u ? own[pipes[n].ps] : NULL;
        if (pipes[n].r.kind != 1 || !vs || (pipes[n].ps != ~0u && !ps)) continue;
        k.vs = (Shader *)vs; k.ps = (Shader *)ps;
        AcquireSRWLockExclusive(&warm_lock);
        WarmPipe *w = warm_pipe(&k, &mine);
        ReleaseSRWLockExclusive(&warm_lock);
        if (!w || !mine) continue;
        id<MTLRenderPipelineState> pso = make_pso(&me, &k, fns[pipes[n].vs], ps ? lib : nil, ps ? names[pipes[n].ps] : nil, "ready", "ready", from);
        AcquireSRWLockExclusive(&warm_lock);
        w->pso = pso;
        w->state = pso ? WP_READY : WP_CACHED;   /* (not in it after all: to be made as without archives) */
        if (pso) ready_made++; else ready_missed++;
        ReleaseSRWLockExclusive(&warm_lock);
    }
    free(own);
    free(h);
    return 1;
}

/* (gpu_metal_warm.h's thread, before the lists) */
static void ready_load(Prewarm *table) {
    const char *e = getenv("SSBU_METAL_READY");
    if (e && *e == '0') return;
    u64 t0 = rt_clock_ns(), bytes = private_bytes();
    u32 n = 0;
    char path[1200];
    struct stat st;
    for (ready_path(path, sizeof path, 0, "idx"); n < READY_MAX && !stat(path, &st); ready_path(path, sizeof path, n, "idx")) n++;
    if (!n) return;
    __block volatile LONG good = 0;
    dispatch_apply(n, dispatch_get_global_queue(QOS_CLASS_USER_INITIATED, 0), ^(size_t i) { @autoreleasepool { if (ready_open(table, (u32)i)) InterlockedIncrement(&good); } });
    ready_archives = (u32)good;
    fprintf(stderr, "[gfx] shaders made at the set-up: %u pipelines and %u programs from %u of %u archives in %.2f s (%u could not be made), memory %.0f -> %.0f MB, %.0f MB the GPU's\n",
            ready_made, ready_programs, ready_archives, n, (rt_clock_ns() - t0) / 1e9, ready_missed, bytes / 1048576.0, private_bytes() / 1048576.0, dev.currentAllocatedSize / 1048576.0);
}
/* (once the lists are read) the records those archives have are made, and there */
static u32 ready_mark(Prewarm *table) {
    u32 n = 0;
    for (u32 i = 0; i < warm_nrecs; i++) {
        const WarmRec *r = &warm_recs[i];
        Prewarm *vs = prewarm_find(table, &r->vs, 0), *ps = r->kind == 1 && r->ps.stage != ~0u ? prewarm_find(table, &r->ps, 0) : NULL;
        if (!vs || !vs->entry || (r->kind == 1 && r->ps.stage != ~0u && (!ps || !ps->entry))) continue;
        if (r->kind == 1) {
            PipeKey k = r->key;
            key_with_program(&k, ps ? ps->color_mask : 0, ps != NULL, ps && ps->writes_depth);
            k.vs = (Shader *)vs; k.ps = (Shader *)ps;
            WarmPipe *w = warm_find(&k);
            if (!w || w->state != WP_READY) continue;
        }
        warm_state[i] = 2;
        warm_archived[i] = 1;
        n++;
    }
    return n;
}

/* ---- ssbu --warm-shaders ------------------------------------------------------------------ */
/* A program of the lists: its text compiled once, kept until the last pipeline of it is made (many are in several archives) */
typedef struct ReadyProgram { Prewarm *p; id<MTLLibrary> lib; id<MTLFunction> fn; u32 mask, depth, uses; LONG state; } ReadyProgram;   /* 0 to make, 1 being made, 2 there, 3 failed */
/* An archive being made. The threads go on to the next one while the last pipelines of this one are made and its file is written, at most
 * READY_OPEN at a time: with one after the other the processors stood still a quarter of the time. */
#define READY_OPEN 3
static u32 ready_most_open = READY_OPEN;   /* (SSBU_READY_OPEN=1: one after the other, to compare) */
typedef struct ReadyBatch { id<MTLBinaryArchive> archive; WarmRec *recs; u8 *good; u32 n, next, slot; LONG left; struct timespec since; } ReadyBatch;
static struct {
    ReadyProgram *progs;   /* (by its place in the table of programs) */
    const WarmRec *todo; u32 n, at, chunk;
    ReadyBatch open[READY_OPEN], *now;   /* (recs NULL: free) */
    u32 have, done; int code; u64 t0, told;   /* (done: tried, an archive's file or not. told: when the last line said so) */
    volatile LONG64 text_ns, gpu_ns, file_ns;
    pthread_mutex_t lock; pthread_cond_t there;
} ready_job = {.lock = PTHREAD_MUTEX_INITIALIZER, .there = PTHREAD_COND_INITIALIZER};

/* Metal builds each archive in a folder of its own among this program's caches (com.apple.gpuarchiver/gpuarchiver-<...>, some 30 MB) and
 * leaves it there for good, 1 GB for the whole list: those of the archives written are taken away, and at the start those of a set-up
 * cut short. Only in the app's own caches (without a bundle they are every program's), and by one program at a time. */
static char ready_leftover[1100];
static int ready_leftover_before(const struct stat *st, const struct timespec *t) {
    return st->st_birthtimespec.tv_sec < t->tv_sec || (st->st_birthtimespec.tv_sec == t->tv_sec && st->st_birthtimespec.tv_nsec < t->tv_nsec);
}
static void ready_sweep(struct timespec before) {   /* (made before then: an archive's folder comes after its start) */
    DIR *d = *ready_leftover ? opendir(ready_leftover) : NULL;
    if (!d) return;
    char path[1400];
    struct stat st;
    for (struct dirent *e; (e = readdir(d));) {
        if (strncmp(e->d_name, "gpuarchiver-", 12)) continue;
        snprintf(path, sizeof path, "%s/%s", ready_leftover, e->d_name);
        if (!lstat(path, &st) && S_ISDIR(st.st_mode) && ready_leftover_before(&st, &before)) removefile(path, NULL, REMOVEFILE_RECURSIVE);
    }
    closedir(d);
}
static struct timespec ready_now(void) { struct timespec t; clock_gettime(CLOCK_REALTIME, &t); return t; }
static void ready_sweep_begin(void) {
    char caches[700], lock[1200];
    NSString *app = NSBundle.mainBundle.bundleIdentifier;
    size_t n = confstr(_CS_DARWIN_USER_CACHE_DIR, caches, sizeof caches);
    if (!app.length || !n || n > sizeof caches) return;
    snprintf(ready_leftover, sizeof ready_leftover, "%s%s/com.apple.gpuarchiver", caches, app.UTF8String);
    [NSFileManager.defaultManager createDirectoryAtPath:@(ready_leftover) withIntermediateDirectories:YES attributes:nil error:nil];
    snprintf(lock, sizeof lock, "%s/opensmash.lock", ready_leftover);
    int fd = open(lock, O_CREAT | O_RDWR | O_CLOEXEC, 0644);   /* (held to the program's end) */
    if (fd < 0 || flock(fd, LOCK_EX | LOCK_NB)) { *ready_leftover = 0; if (fd >= 0) close(fd); return; }
    ready_sweep(ready_now());
}

static ReadyProgram *ready_program(const WarmKey *k) {
    Prewarm *p = prewarm_find(prewarm_table, k, 0);
    if (!p) return NULL;
    ReadyProgram *r = &ready_job.progs[p - prewarm_table];
    r->p = p;
    return r;
}
static ReadyProgram *ready_pixel(const WarmRec *r) { return r->kind == 1 && r->ps.stage != ~0u ? ready_program(&r->ps) : NULL; }
static void ready_used(ReadyProgram *r) {
    if (!r) return;
    pthread_mutex_lock(&ready_job.lock);
    if (!--r->uses) { r->lib = nil; r->fn = nil; }
    pthread_mutex_unlock(&ready_job.lock);
}
static int ready_compile(ReadyProgram *r) {
    pthread_mutex_lock(&ready_job.lock);
    while (r->state == 1) pthread_cond_wait(&ready_job.there, &ready_job.lock);
    LONG was = r->state;
    if (!was) r->state = 1;
    pthread_mutex_unlock(&ready_job.lock);
    if (was) return was == 2;
    NSString *name = ready_name(&r->p->k);
    char *msl = prewarm_text(r->p);
    id<MTLLibrary> lib = nil;
    NSError *err = nil;
    if (msl) {
        MTLCompileOptions *o = [msl_options() copy];
        o.preprocessorMacros = @{r->p->k.stage == SHADER_VERTEX ? @"vs_main" : r->p->k.stage == SHADER_PIXEL ? @"ps_main" : @"cs_main": name};
        u64 t0 = rt_clock_ns();
        lib = [dev newLibraryWithSource:@(msl) options:o error:&err];
        InterlockedExchangeAdd64(&ready_job.text_ns, (LONG64)(rt_clock_ns() - t0));
        if (r->p->k.stage == SHADER_PIXEL) program_targets(msl, &r->mask, &r->depth);
    }
    id<MTLFunction> fn = lib ? ready_function(lib, &r->p->k, name) : nil;
    if (!fn) fprintf(stderr, "[gfx] %s: %s\n", name.UTF8String, msl ? first_error(err) : "no text");
    free(msl);
    pthread_mutex_lock(&ready_job.lock);
    r->lib = lib; r->fn = fn;
    r->state = fn ? 2 : 3;
    pthread_cond_broadcast(&ready_job.there);
    pthread_mutex_unlock(&ready_job.lock);
    return fn != nil;
}
static void ready_one(ReadyBatch *b, u32 i) {
    WarmRec *r = &b->recs[i];
    ReadyProgram *vs = ready_program(&r->vs), *ps = ready_pixel(r);
    NSError *err = nil;
    if (vs && ready_compile(vs) && (!ps || ready_compile(ps))) {
        u64 t0 = rt_clock_ns();
        if (r->kind == 2) {
            MTLComputePipelineDescriptor *c = [MTLComputePipelineDescriptor new];
            c.computeFunction = vs->fn;
            b->good[i] = [b->archive addComputePipelineFunctionsWithDescriptor:c error:&err];
        } else {
            key_with_program(&r->key, ps ? ps->mask : 0, ps != NULL, ps && ps->depth);
            MTLRenderPipelineDescriptor *d = pso_descriptor(&r->key, vs->fn, ps ? ps->lib : nil, ps ? ready_name(&ps->p->k) : nil, "ready", "ready");
            b->good[i] = d && [b->archive addRenderPipelineFunctionsWithDescriptor:d error:&err];
        }
        InterlockedExchangeAdd64(&ready_job.gpu_ns, (LONG64)(rt_clock_ns() - t0));
        if (!b->good[i]) fprintf(stderr, "[gfx] %s: not made ahead: %s\n", ready_name(&r->vs).UTF8String, first_error(err));
    }
    ready_used(vs);
    ready_used(ps);
}
static int ready_put(const char *path, const void *a, size_t na, const void *b, size_t nb, const void *c, size_t nc) {   /* (whole and on the disk, or not at all) */
    char tmp[1300];
    snprintf(tmp, sizeof tmp, "%s.tmp", path);
    FILE *f = fopen(tmp, "wb");
    if (!f) return 0;
    int ok = fwrite(a, 1, na, f) == na && fwrite(b, 1, nb, f) == nb && fwrite(c, 1, nc, f) == nc;
    ok = ok && !fflush(f) && fcntl(fileno(f), F_FULLFSYNC) != -1;
    if (fclose(f) || !ok || rename(tmp, path)) { unlink(tmp); return 0; }
    return 1;
}
/* The AIR in an archive emptied: a file for two machines, the first Metal's libraries (the programs by name), the second the GPU
 * (Mach-O, with a section __metallib that is the same library again). A library's head says where its functions' code is. 0: not such
 * a file, left as it is. */
static int ready_empty(u8 *f, u64 size, u64 lib, u64 n) {
    u64 at, len;
    if (n < 88 || lib > size || n > size - lib || memcmp(f + lib, "MTLB", 4)) return 0;
    memcpy(&at, f + lib + 72, 8); memcpy(&len, f + lib + 80, 8);
    if (at > n || len > n - at) return 0;
    memset(f + lib + at, 0, len);
    return 1;
}
static u32 be32(const u8 *p) { return (u32)p[0] << 24 | (u32)p[1] << 16 | (u32)p[2] << 8 | p[3]; }
static int ready_slim(const char *path) {
    int fd = open(path, O_RDWR), done = 0;
    struct stat st;
    if (fd < 0) return 0;
    if (!fstat(fd, &st) && st.st_size > 4096) {
        u64 size = (u64)st.st_size;
        u8 *f = mmap(NULL, size, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
        if (f != MAP_FAILED) {
            u32 n = be32(f) == 0xcbfebabe ? be32(f + 4) : 0;
            for (u32 i = 0; i < n && i < 8; i++) {
                const u8 *a = f + 8 + i * 20;
                u64 off = be32(a + 8), len = be32(a + 12);
                if (off > size || len > size - off || len < 32) continue;
                if (!memcmp(f + off, "MTLB", 4)) done += ready_empty(f, size, off, len);
                else if (*(const u32 *)(f + off) == 0xfeedfacf) {
                    u32 ncmds = *(const u32 *)(f + off + 16);
                    for (u64 p = off + 32, c = 0; c < ncmds && p + 72 <= off + len; c++) {
                        u32 cmd = *(const u32 *)(f + p), sz = *(const u32 *)(f + p + 4), ns = *(const u32 *)(f + p + 64);
                        for (u64 q = p + 72, k = 0; cmd == 0x19 && k < ns && q + 80 <= off + len; k++, q += 80)
                            if (!strncmp((const char *)f + q, "__metallib", 16)) done += ready_empty(f, size, off + *(const u32 *)(f + q + 48), *(const u64 *)(f + q + 40));
                        if (sz < 8) break;
                        p += sz;
                    }
                }
            }
            munmap(f, size);
        }
    }
    close(fd);
    return done;
}
/* every pipeline of an archive's file made from it: 1 */
static int ready_check(const char *path, const ReadyProg *progs, const ReadyPipe *pipes, u32 nr) {
    NSURL *url = [NSURL fileURLWithPath:@(path)];
    MTLBinaryArchiveDescriptor *d = [MTLBinaryArchiveDescriptor new];
    d.url = url;
    id<MTLBinaryArchive> archive = [dev newBinaryArchiveWithDescriptor:d error:nil];
    id<MTLLibrary> lib = archive ? [dev newLibraryWithURL:url error:nil] : nil;
    if (!lib) return 0;
    struct Compiler me = {0};
    NSArray *from = @[archive];
    for (u32 i = 0; i < nr; i++) @autoreleasepool {
        id<MTLFunction> fn = ready_function(lib, &progs[pipes[i].vs].k, ready_name(&progs[pipes[i].vs].k));
        if (!fn) return 0;
        if (pipes[i].r.kind == 2) {
            MTLComputePipelineDescriptor *c = [MTLComputePipelineDescriptor new];
            c.computeFunction = fn;
            c.binaryArchives = from;
            if (![dev newComputePipelineStateWithDescriptor:c options:MTLPipelineOptionFailOnBinaryArchiveMiss reflection:nil error:nil]) return 0;
        } else if (!make_pso(&me, &pipes[i].r.key, fn, pipes[i].ps != ~0u ? lib : nil, pipes[i].ps != ~0u ? ready_name(&progs[pipes[i].ps].k) : nil, "ready", "ready", from)) return 0;
    }
    return 1;
}
static int ready_write(id<MTLBinaryArchive> archive, const char *path, NSError **err) {   /* (Metal writes it whole, but not over another) */
    unlink(path);
    return [archive serializeToURL:[NSURL fileURLWithPath:@(path)] error:err];
}
static void ready_slot(char *path, size_t n, u32 slot) { snprintf(path, n, "%s/metal_ready_%u.tmp", cache_dir(), slot); }
static int ready_slot_of(NSDictionary *places, const ReadyProgram *p) { return [places[@((uintptr_t)p)] intValue]; }
/* (lock held) How far it is. tools/mac/shader_state.py ends a pass that says nothing new for 2 minutes, so it is said as the pipelines are
 * made, not at each archive's end alone: on a slow Mac the first of those comes late. */
static void ready_tell(void) {
    ready_job.told = rt_clock_ns();
    if (!ready_job.done) return;
    double s = (ready_job.told - ready_job.t0) / 1e9, left = s / ready_job.done * (ready_job.n - ready_job.done);
    if (ready_job.done < ready_job.n && (s < 10 || ready_job.done < 100))   /* (the first one after 3 s: "about 1000 min") */
        printf("shaders: %u of %u (%u %%), estimating the time left\n", ready_job.done, ready_job.n, (u32)((u64)ready_job.done * 100 / ready_job.n));
    else if (left < 60) printf("shaders: %u of %u (%u %%), under a minute left\n", ready_job.done, ready_job.n, (u32)((u64)ready_job.done * 100 / ready_job.n));
    else printf("shaders: %u of %u (%u %%), about %.0f min left\n", ready_job.done, ready_job.n, (u32)((u64)ready_job.done * 100 / ready_job.n), left / 60);
    fflush(stdout);
}
/* (its last pipeline is made) an archive's file, and its number once the file is good: the numbers have no gap, whichever is ready first */
static void ready_finish(ReadyBatch *b) {
    u64 t0 = rt_clock_ns();
    NSError *err = nil;
    u32 np = 0, nr = 0, nf = 0;
    ReadyProg *progs = calloc(b->n * 2 + 1, sizeof *progs);
    ReadyPipe *pipes = calloc(b->n + 1, sizeof *pipes);
    NSMutableDictionary *places = [NSMutableDictionary dictionary];
    for (u32 i = 0; i < b->n; i++) {
        const WarmRec *r = &b->recs[i];
        if (!b->good[i]) { nf++; continue; }
        ReadyProgram *of[2] = {ready_program(&r->vs), ready_pixel(r)};
        for (int s = 0; s < 2; s++)
            if (of[s] && !places[@((uintptr_t)of[s])]) {
                places[@((uintptr_t)of[s])] = @(np);
                progs[np++] = (ReadyProg){of[s]->p->k, of[s]->mask, of[s]->depth};
            }
        pipes[nr++] = (ReadyPipe){(u32)ready_slot_of(places, of[0]), of[1] ? (u32)ready_slot_of(places, of[1]) : ~0u, *r};
    }
    char tmp[1200], path[1200];
    ready_slot(tmp, sizeof tmp, b->slot);
    int ok = nr && ready_write(b->archive, tmp, &err);
    if (ok && !(ready_slim(tmp) && ready_check(tmp, progs, pipes, nr))) {
        static volatile LONG said;
        if (!InterlockedExchange(&said, 1)) fprintf(stderr, "[gfx] %s: larger than it need be: this macOS does not take it without its AIR\n", tmp);
        ok = ready_write(b->archive, tmp, &err) && ready_check(tmp, progs, pipes, nr);
    }
    if (ok) {   /* (stored compressed, or as it is when that fails; on the disk before the index says it is there) */
        fscomp_one(tmp, 12, COMPRESSION_LZFSE, 0xFF);
        int fd = open(tmp, O_RDONLY);
        ok = fd >= 0 && fcntl(fd, F_FULLFSYNC) != -1;
        if (fd >= 0) close(fd);
    }
    ReadyHead h;
    ready_head(&h, np, nr);
    pthread_mutex_lock(&ready_job.lock);
    if (ok) {
        ready_path(path, sizeof path, ready_job.have, "marc");
        ok = !rename(tmp, path);
        ready_path(path, sizeof path, ready_job.have, "idx");
        ok = ok && ready_put(path, &h, sizeof h, progs, np * sizeof *progs, pipes, nr * sizeof *pipes);
    }
    if (ok) ready_job.have++;
    else if (nr) { ready_job.code = 1; fprintf(stderr, "[gfx] %s could not be made: %s\n", tmp, err ? first_error(err) : strerror(errno)); }
    if (!ok) unlink(tmp);
    ready_missed += nf;
    ready_job.file_ns += (LONG64)(rt_clock_ns() - t0);
    ready_tell();
    b->archive = nil;
    free(b->recs); free(b->good);
    b->recs = NULL;
    struct timespec oldest = ready_now();   /* (the archives still being made) */
    for (u32 k = 0; k < READY_OPEN; k++)
        if (ready_job.open[k].recs && (ready_job.open[k].since.tv_sec < oldest.tv_sec || (ready_job.open[k].since.tv_sec == oldest.tv_sec && ready_job.open[k].since.tv_nsec < oldest.tv_nsec)))
            oldest = ready_job.open[k].since;
    pthread_cond_broadcast(&ready_job.there);
    pthread_mutex_unlock(&ready_job.lock);
    ready_sweep(oldest);
    free(progs); free(pipes);
}
/* (lock held) the next pipeline to make, of the archive under way or a new one; NULL: there is none */
static ReadyBatch *ready_next(u32 *i) {
    for (;;) {
        ReadyBatch *b = ready_job.now;
        if (b && b->next < b->n) { *i = b->next++; return b; }
        ready_job.now = NULL;
        if (ready_job.code || ready_job.at >= ready_job.n || ready_job.have + READY_OPEN >= READY_MAX) return NULL;
        for (u32 k = 0; k < ready_most_open && !ready_job.now; k++) if (!ready_job.open[k].recs) ready_job.now = b = &ready_job.open[k];
        if (!ready_job.now) { pthread_cond_wait(&ready_job.there, &ready_job.lock); continue; }
        NSError *err = nil;
        u32 n = ready_job.n - ready_job.at < ready_job.chunk ? ready_job.n - ready_job.at : ready_job.chunk;
        b->since = ready_now();
        b->archive = [dev newBinaryArchiveWithDescriptor:[MTLBinaryArchiveDescriptor new] error:&err];
        if (!b->archive) { fprintf(stderr, "[gfx] no binary archive: %s\n", first_error(err)); ready_job.code = 1; ready_job.now = NULL; return NULL; }
        b->recs = malloc(sizeof *b->recs * n);
        memcpy(b->recs, ready_job.todo + ready_job.at, sizeof *b->recs * n);
        b->good = calloc(n, 1);
        b->n = n; b->next = 0; b->left = (LONG)n; b->slot = (u32)(b - ready_job.open);
        ready_job.at += n;
    }
}
static void *ready_thread(void *unused) {
    (void)unused;
    for (;;) @autoreleasepool {
        u32 i = 0;
        pthread_mutex_lock(&ready_job.lock);
        ReadyBatch *b = ready_next(&i);
        pthread_mutex_unlock(&ready_job.lock);
        if (!b) return NULL;
        ready_one(b, i);
        pthread_mutex_lock(&ready_job.lock);
        ready_job.done++;
        if (rt_clock_ns() - ready_job.told >= 5000000000ull) ready_tell();
        pthread_mutex_unlock(&ready_job.lock);
        if (!InterlockedDecrement(&b->left)) ready_finish(b);
    }
}
/* recs[0..n), an archive for each `chunk` of them, after the `have` there are. 0: all that can be made is there */
static int ready_archives_made(const WarmRec *recs, u32 n, u32 chunk, u32 threads, u32 have) {
    char path[1200];
    for (u32 k = 0; k < READY_OPEN; k++) { ready_slot(path, sizeof path, k); unlink(path); }   /* (of a set-up cut short) */
    ready_job.progs = calloc(PREWARM_SLOTS, sizeof *ready_job.progs);
    ready_job.todo = recs; ready_job.n = n; ready_job.chunk = chunk; ready_job.have = have;
    for (u32 i = 0; i < n; i++) {
        ReadyProgram *of[2] = {ready_program(&recs[i].vs), ready_pixel(&recs[i])};
        for (int s = 0; s < 2; s++) if (of[s]) of[s]->uses++;
    }
    ready_sweep_begin();
    fscomp_flush = 1;
    const char *e = getenv("SSBU_READY_OPEN");
    if (e && *e >= '1' && *e <= '0' + READY_OPEN) ready_most_open = (u32)(*e - '0');
    pthread_t th[64];
    pthread_attr_t attr;
    pthread_attr_init(&attr);
    pthread_attr_set_qos_class_np(&attr, QOS_CLASS_USER_INITIATED, 0);
    u32 started = 0;
    for (; started < threads && started < 64; started++) if (pthread_create(&th[started], &attr, ready_thread, NULL)) break;
    if (!started) ready_thread(NULL);
    for (u32 i = 0; i < started; i++) pthread_join(th[i], NULL);
    ready_sweep(ready_now());
    return ready_job.code;
}

/* the same pipeline once; from the first the menus and any fight need on, those of one pixel program one after the other: an
 * archive has each program it draws with */
typedef struct ReadyOrder { u32 late, at; WarmRec r; } ReadyOrder;
static int ready_same(const void *a, const void *b) {
    const ReadyOrder *x = a, *y = b;
    int c = memcmp(&x->r.ps, &y->r.ps, sizeof x->r.ps);
    if (!c) c = memcmp(&x->r.vs, &y->r.vs, sizeof x->r.vs);
    if (!c) c = memcmp(&x->r.key, &y->r.key, sizeof x->r.key);
    return c ? c : x->at < y->at ? -1 : 1;
}
static int ready_order(const void *a, const void *b) {
    const ReadyOrder *x = a, *y = b;
    return x->late != y->late ? (x->late < y->late ? -1 : 1) : ready_same(a, b);
}
static u32 ready_unique(WarmRec *recs, u32 n, u32 early) {
    ReadyOrder *o = malloc(sizeof *o * (n + 1));
    for (u32 i = 0; i < n; i++) { o[i] = (ReadyOrder){i >= early, i, recs[i]}; o[i].r.sum = 0; }
    qsort(o, n, sizeof *o, ready_same);
    u32 m = 0;
    for (u32 i = 0; i < n; i++) {
        if (m && !memcmp(&o[m - 1].r, &o[i].r, sizeof o->r)) o[m - 1].late &= o[i].late;
        else o[m++] = o[i];
    }
    qsort(o, m, sizeof *o, ready_order);
    for (u32 i = 0; i < m; i++) recs[i] = o[i].r;
    free(o);
    return m;
}

static int ready_opens(const char *path) {
    MTLBinaryArchiveDescriptor *d = [MTLBinaryArchiveDescriptor new];
    d.url = [NSURL fileURLWithPath:@(path)];
    return [dev newBinaryArchiveWithDescriptor:d error:nil] && [dev newLibraryWithURL:d.url error:nil];
}
/* ssbu --warm-shaders <shader cache> check: all archives opened and their pipelines made as a start does it, on all processors at
 * once, in a process of its own: what would stop a start stops this one. 0: all are there. */
static int ready_all(void) {
    prewarm_main(NULL);
    printf("shaders: %u pipelines and %u programs from %u archives open, %u not\n", ready_made, ready_programs, ready_archives, ready_missed);
    fflush(stdout);
    return ready_made && !ready_missed ? 0 : 1;
}

/* Exit code 0: all is made. 1: something went wrong (what is made stays). 2: no Metal, or no texts. */
int gfx_warm_shaders_main(const char *dir, const char *arg) {
    setenv("SSBU_SHADER_CACHE", dir, 1);
    const char *most_ = getenv("SSBU_READY_MOST"), *chunk_ = getenv("SSBU_READY_CHUNK");
    u32 most = most_ && *most_ ? (u32)atoi(most_) : ~0u, chunk = chunk_ && atoi(chunk_) > 0 ? (u32)atoi(chunk_) : 512, threads = (u32)[NSProcessInfo processInfo].activeProcessorCount;
    if (getenv("SSBU_WARM_THREADS")) threads = (u32)atoi(getenv("SSBU_WARM_THREADS"));
    if (threads < 1) threads = 1;
    int again = arg && !strcmp(arg, "rewarm"), code = 0;
    @autoreleasepool {
        dev = MTLCreateSystemDefaultDevice();
        if (!dev || ![dev supportsFamily:MTLGPUFamilyMetal3]) { fprintf(stderr, "no Metal 3 GPU\n"); return 2; }
        if (@available(macOS 13.3, *)) dev.shouldMaximizeConcurrentCompilation = YES;
        if (arg && !strcmp(arg, "check")) return ready_all();
        u64 t0 = rt_clock_ns();
        /* (two set-ups at once: the second waits, and finds all made) */
        char lock[1200];
        snprintf(lock, sizeof lock, "%s/metal_ready.lock", cache_dir());
        int held = open(lock, O_RDWR | O_CREAT | O_CLOEXEC, 0644);
        if (held >= 0) flock(held, LOCK_EX);
        ready_making = 1;
        prewarm_main(NULL);
        if (!prewarm_table || !warm_nrecs) { fprintf(stderr, "no shader texts in %s\n", dir); return 2; }
        /* the archives there are, one after the other from 0; the rest goes */
        u32 have = 0, in = 0;
        char path[1200];
        struct stat st;
        for (u32 i = 0; i < READY_MAX; i++) {
            const ReadyProg *progs;
            const ReadyPipe *pipes;
            char marc[1200];
            ready_path(path, sizeof path, i, "idx");
            ready_path(marc, sizeof marc, i, "marc");
            ReadyHead *h = again || have != i || stat(marc, &st) ? NULL : ready_index(i, &progs, &pipes);
            if (h && !ready_opens(marc)) { free(h); h = NULL; }
            if (!h) { unlink(path); unlink(marc); continue; }
            have++;
            for (u32 n = 0; n < h->nprog; n++) {
                Prewarm *p = prewarm_find(prewarm_table, &progs[n].k, 0);
                if (p) { p->color_mask = progs[n].mask; p->writes_depth = (u8)progs[n].depth; p->entry = @""; }   /* (known; its text is needed for more pipelines of it) */
            }
            for (u32 n = 0; n < h->npipe; n++) {
                PipeKey k = pipes[n].r.key;
                int made = 0;
                k.vs = (Shader *)prewarm_find(prewarm_table, &pipes[n].r.vs, 0);
                k.ps = pipes[n].r.kind == 1 && pipes[n].r.ps.stage != ~0u ? (Shader *)prewarm_find(prewarm_table, &pipes[n].r.ps, 0) : NULL;
                WarmPipe *w = k.vs ? warm_pipe(&k, &made) : NULL;
                if (w) w->state = WP_READY;
            }
            in += h->npipe;
            free(h);
        }
        /* what is still to be made, a list's order kept: the menus', any fight's, the fighters' and stages', the rest */
        if (have) ready_mark(prewarm_table);
        WarmRec *todo = malloc(sizeof *todo * (warm_nrecs + 1));
        u32 n = 0, early = 0;
        for (u32 g = 0; g < warm_ngroups; g++) {
            if (g == WG_FIGHTER) early = n;
            u32 kind = warm_groups[g].kind;
            if (kind == WG_PLAYED || kind == WG_REST) continue;
            for (u32 k = 0; k < warm_groups[g].n; k++) {
                u32 i = warm_groups[g].idx[k];
                if (warm_state[i] == 2 || warm_recs[i].kind == 3) continue;
                warm_state[i] = 2;
                todo[n++] = warm_recs[i];
            }
        }
        for (u32 k = 0; k < warm_groups[WG_REST].n; k++) {
            u32 i = warm_groups[WG_REST].idx[k];
            if (warm_state[i] != 2 && warm_recs[i].kind != 3) { warm_state[i] = 2; todo[n++] = warm_recs[i]; }
        }
        if (warm_ngroups <= WG_FIGHTER) early = n;
        n = ready_unique(todo, n, early);
        if (getenv("SSBU_READY_SKIP")) { u32 k = (u32)atoi(getenv("SSBU_READY_SKIP")); k = k < n ? k : n; memmove(todo, todo + k, sizeof *todo * (n -= k)); }
        printf("shaders: %u pipelines are there, %u to make, %u threads\n", in, n, threads);
        if (n > most) n = most;
        fflush(stdout);
        ready_job.t0 = t0;
        if (n) { code = ready_archives_made(todo, n, chunk, threads, have); have = ready_job.have; }
        printf("shaders: %s in %.0f s, %u archives, %u not made\n", code ? "stopped" : "all made", (rt_clock_ns() - t0) / 1e9, have, ready_missed);
        if (n) fprintf(stderr, "[gfx] the threads' time: %.0f s the programs' texts, %.0f s the pipelines, %.0f s the files\n", ready_job.text_ns / 1e9, ready_job.gpu_ns / 1e9, ready_job.file_ns / 1e9);
        free(todo);
        /* (what Metal kept of all this in its own cache for this program, up to 2 GB: the archives have it) */
        char user[1024];
        NSString *us = [NSBundle mainBundle].bundleIdentifier;
        if (n && !code && us.length && confstr(_CS_DARWIN_USER_CACHE_DIR, user, sizeof user)) [[NSFileManager defaultManager] removeItemAtPath:[NSString stringWithFormat:@"%s/%@/com.apple.metal", user, us] error:nil];
    }
    fflush(stdout);
    return code;
}
