/* Mods put in the game that is open: the resource loader's file table and search section, as they are in memory (ARCropolis' own
 * additions in them), are written out, tools/live_table.py adds the mods' files and directories at their ends (no entry the
 * game has moves), and the game gets the longer ones at a frame's end, in no match. Then the mods' code starts as ARCropolis
 * starts it, and the select screen's tables are read again. ARCropolis, Smashline and the CSK collection are left as they are:
 * to them the new files are files the game has; the ones the game had already are given to ARCropolis as a plugin gives it
 * files, by its own callbacks.
 *
 * What can't be added so - the menus, texts, parameters and plugins read once, as the game starts - live_table.py says, before
 * anything is changed: then a second game takes the mods in (hle_swap.c, which asks here first). SSBU_OPEN_ADD=0: always that.
 *
 * How the game keeps its files (main 13.0.5, f_71037505f8 from 0x3752238 on; smash-arc's names in brackets):
 *   main+0x5332f20  the tables' keeper [FilesystemInfo]: +0 its mutex; +8, +0x18 a state per path and how many; +0x10, +0x1c per
 *                   info index; +0x40, +0x48 per directory (and shared folder); +0x78 -> {the table, the search section's own two};
 *   the table [LoadedArc]: +0x40 the file table's header, then a pointer to each of its parts, all set from the header's counts.
 * (Not an HLE of anything: named hle_ so every build's runtime file pattern takes it.) */
#define _CRT_SECURE_NO_WARNINGS
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "host.h"
#include "frame_hooks.h"
#include "swap.h"
#include "mod_switch.h"
#include "session_crypt.h"

#ifndef _WIN32
int open_add_can(void) { return 0; }
int open_add_now(void) { return 0; }
int open_add_try(const char *names, void (*progress)(float part, const char *detail)) { (void)names; (void)progress; return 0; }
#else
#define MAIN 0x7100000000ull
#define KEEPER (MAIN + 0x5332f20)
#define SERVICE (MAIN + 0x5332f28)
#define GUEST_ALLOC (MAIN + 0x392e290)   /* (align, size) */
#define GUEST_LOCK (MAIN + 0x39c1a40)
#define GUEST_UNLOCK (MAIN + 0x39c1a50)

#define SAY(...) do { fprintf(stderr, "[add] " __VA_ARGS__); fputc('\n', stderr); fflush(stderr); } while (0)

u64 open_add_next(void);
u64 rt_guest_room(u64 size);           /* (host.c) */
void fs_mod_added(const char *folder, int temporary);
const char *fs_mod_listed(int i, int *since);   /* (the i-th mods folder the game reads, NULL past the last; since: added while it is open) */
const char *fs_run_folder(void);       /* a folder of this game's own, gone after it */
int live_game(void);
int mod_share_session_on(void);        /* (hle_mod_share.c: this game begins with session copies) */
void mod_share_session_made(void);
u64 announcer_names(void);             /* (hle_announcer.c) */
void announcer_again(Cpu *c, u64 before);
int open_add_data(const char *path);   /* (hle_fs.c: the new files' data, past data.arc's end) */
int open_add_data_enc(const char *path, int encrypted);

static u64 r64(u64 a) { return *P(u64, a); }
static u32 r32(u64 a) { return *P(u32, a); }
static void w64(u64 a, u64 v) { *PW(u64, a) = v; }
static void w32(u64 a, u32 v) { *PW(u32, a) = v; }

typedef struct Part { u64 at, bytes; } Part;

/* The file table's parts in data.arc's order, from the table's pointers. */
static int table_parts(u64 t, Part *p) {
    u64 h = r64(t + 0x40), quick = r64(t + 0xB0), buckets = r64(t + 0x50);
    u32 paths = r32(h + 4), dirs = r32(h + 0xC), more = r32(h + 0x28);
    int n = 0;
#define PART(a, b) p[n++] = (Part){ (a), (b) }
    PART(h, 0x58);
    PART(r64(t + 0x48), 12ull * *P(u8, h + 0x38));
    PART(quick, 16);
    PART(r64(t + 0xB8), 12ull * r32(quick));
    PART(r64(t + 0xC0), 8ull * r32(quick + 4));
    PART(r64(t + 0xC8), 12ull * r32(quick + 4));
    PART(r64(t + 0xD0), 4ull * r32(quick + 8));
    PART(r64(t + 0xD8), 16ull * r32(quick + 12));
    PART(buckets, 8 + 8ull * r32(buckets + 4));
    PART(r64(t + 0x58), 8ull * paths);
    PART(r64(t + 0x60), 32ull * paths);
    PART(r64(t + 0x68), 8ull * r32(h + 8));
    PART(r64(t + 0x70), 8ull * dirs);
    PART(r64(t + 0x78), 0x34ull * dirs);
    PART(r64(t + 0x80), 0x1Cull * (r32(h + 0x10) + r32(h + 0x24) + r32(h + 0x40)));
    PART(r64(t + 0x88), 8ull * r32(h + 0x14));
    PART(r64(t + 0x90), 16ull * (r32(h + 0x18) + more + r32(h + 0x4C)));
    PART(r64(t + 0x98), 12ull * (r32(h + 0x1C) + more + r32(h + 0x50)));
    PART(r64(t + 0xA0), 16ull * (r32(h + 0x20) + more + r32(h + 0x54)));
    return n;
}
static const u16 PART_FIELD[] = {0x40, 0x48, 0xB0, 0xB8, 0xC0, 0xC8, 0xD0, 0xD8, 0x50, 0x58, 0x60, 0x68, 0x70, 0x78, 0x80, 0x88, 0x90, 0x98, 0xA0};

static int write_parts(const char *path, const Part *p, int n) {
    FILE *f = fopen(path, "wb");
    if (!f) return 0;
    int ok = 1;
    for (int i = 0; i < n; i++) ok &= !p[i].bytes || fwrite(G2H(p[i].at), 1, p[i].bytes, f) == p[i].bytes;
    return !fclose(f) && ok;
}

static u8 *read_file(const char *path, u64 *size) {
    FILE *f = fopen(path, "rb");
    if (!f) return NULL;
    _fseeki64(f, 0, SEEK_END);
    *size = (u64)_ftelli64(f);
    rewind(f);
    u8 *b = malloc(*size);
    if (b && fread(b, 1, *size, f) != *size) { free(b); b = NULL; }
    fclose(f);
    return b;
}

enum { NRO_MAX = 32 };
static char work[700];
static int borrowing;
static volatile LONG state;   /* 0 none, 1 made, 2 being put in, 3 in, -1 failed */
static u8 *new_table, *new_search;
static u64 table_size, search_size;
static struct { char name[200]; u8 *code; u64 size; } adds[NRO_MAX];   /* (code: the mod's plugin.nro, or NULL) */
static int adds_n;
static volatile LONG more_wait;   /* (1: the player is in a match, or between two screens; 2: the game has a fighter loaded that gets files) */

static u64 call(Cpu *c, u64 fn, u64 a, u64 b) {
    Cpu was = *c;
    c->x[0] = a; c->x[1] = b;
    rt_call(c, fn);
    u64 r = c->x[0];
    *c = was;
    return r;
}
static u64 room(Cpu *c, u64 bytes) {
    return call(c, GUEST_ALLOC, 0x10, bytes);
}

/* The states are written by the loader's threads at any time, some past the lock: they never move once the game loads. So
 * each gets room for mods to come as the game has just read its table (hle_skyline.c rt_inline_hook, after ARCropolis' own
 * hook there), and adding a mod only raises the counts: what is past them is zeros, as a file not loaded is. */
enum { ROOM_PATHS = 1 << 18, ROOM_INFOS = 1 << 18, ROOM_FOLDERS = 1 << 13 };
static u32 most_paths, most_infos, most_folders;
static u32 more_room(Cpu *c, u64 field, u64 count_field, u32 more, u32 each) {
    u32 had = r32(count_field), all = had + more;
    u64 a = room(c, (u64)all * each);
    if (!a) return had;
    u8 *to = G2W(a, (u64)all * each);
    memset(to + (u64)had * each, 0, (u64)more * each);
    memcpy(to, G2H(r64(field)), (u64)had * each);
    w64(field, a);
    return all;
}
void open_add_table_read(Cpu *c) {
    u64 keeper = r64(KEEPER);
    const char *off = getenv("SSBU_OPEN_ADD");
    if (most_paths || !keeper || !live_game() || (off && *off == '0')) return;
    most_paths = more_room(c, keeper + 8, keeper + 0x18, ROOM_PATHS, 8);
    most_infos = more_room(c, keeper + 0x10, keeper + 0x1C, ROOM_INFOS, 0x18);
    most_folders = more_room(c, keeper + 0x40, keeper + 0x48, ROOM_FOLDERS, 0x48);
}

/* The longer tables put in: 1, or 0 with nothing changed. */
static int put_in(Cpu *c) {
    u64 keeper = r64(KEEPER), pair = r64(keeper + 0x78), t = r64(pair), s = r64(pair + 8);
    ULONGLONG t0 = GetTickCount64();
    const u8 *n = new_table;
#define N32(at) (*(const u32 *)(n + (at)))
    /* each part's place, by the new counts */
    u64 at = 0x58, f[19];
    u32 more = N32(0x28);
    f[0] = 0; f[1] = at; at += 12ull * n[0x38];
    f[2] = at; u64 quick = at; at += 16;
    f[3] = at; at += 12ull * N32(quick);
    f[4] = at; at += 8ull * N32(quick + 4);
    f[5] = at; at += 12ull * N32(quick + 4);
    f[6] = at; at += 4ull * N32(quick + 8);
    f[7] = at; at += 16ull * N32(quick + 12);
    f[8] = at; at += at + 8 <= table_size ? 8 + 8ull * N32(at + 4) : 8;
    const u64 sizes[] = {8ull * N32(4), 32ull * N32(4), 8ull * N32(8), 8ull * N32(0xC), 0x34ull * N32(0xC),
        0x1Cull * (N32(0x10) + N32(0x24) + N32(0x40)), 8ull * N32(0x14), 16ull * (N32(0x18) + more + N32(0x4C)),
        12ull * (N32(0x1C) + more + N32(0x50)), 16ull * (N32(0x20) + more + N32(0x54))};
    for (int i = 0; i < 10; i++) { f[9 + i] = at; at += sizes[i]; }
    u32 new_paths = N32(4), new_infos = N32(8), new_dirs = N32(0xC), new_extra = N32(0x40), extras_at = N32(0x10) + N32(0x24);
#undef N32
    if (at != table_size) { SAY("the new file table is %llu bytes, its counts say %llu", (unsigned long long)table_size, (unsigned long long)at); return 0; }
    u32 nf = *(u32 *)(new_search + 8), ni = *(u32 *)(new_search + 12), np = *(u32 *)(new_search + 16);
    if (search_size < 0x14 + 40ull * nf + 40ull * np + 4ull * ni) { SAY("the new search section is too short"); return 0; }
    call(c, GUEST_LOCK, r64(keeper), 0);
    u64 old = r64(t + 0x40);
    u32 was_paths = r32(old + 4), was_dirs = r32(old + 0xC), was_infos = r32(old + 8);
    u32 had = r32(keeper + 0x48), folders = had + new_extra - r32(old + 0x40);   /* (its count has more than the table's folders) */
    u64 blob = 0, sb = 0;
    int ok = new_paths >= was_paths && new_infos >= was_infos && new_paths <= most_paths && new_infos <= most_infos && folders >= had && folders <= most_folders;
    if (!ok) SAY("no room for the states of these files (%u paths, %u infos, %u folders)", new_paths, new_infos, folders);
    ok = ok && (blob = rt_guest_room(table_size)) && (sb = rt_guest_room(search_size));
    if (!ok) {
        call(c, GUEST_UNLOCK, r64(keeper), 0);
        return 0;
    }
    memcpy(G2W(blob, table_size), new_table, table_size);
    memcpy(G2W(sb, search_size), new_search, search_size);
    /* (the new tables hold all the old ones do, each entry where it was: a thread that reads one old and one new is right) */
    for (int i = 1; i < 19; i++) if (i != 8 && i != 9) w64(t + PART_FIELD[i], blob + f[i]);
    w64(t + PART_FIELD[8], blob + f[8]);
    w64(t + PART_FIELD[9], blob + f[9]);
    w64(t + PART_FIELD[0], blob);
    /* (the extra section, +0xE0 on, stays where it is: it names entries by number) */
    if (r64(t + 0xF0)) w64(t + 0xF0, blob + f[14] + 0x1Cull * extras_at);
    /* the search section */
    u64 sf[5] = {sb + 0x14, sb + 0x14 + 8ull * nf, sb + 0x14 + 40ull * nf, sb + 0x14 + 40ull * nf + 8ull * np, sb + 0x14 + 40ull * nf + 8ull * np + 4ull * ni};
    w64(s, sb);
    w64(s + 8, sb + 8);
    for (int i = 0; i < 5; i++) w64(s + 0x10 + 8 * i, sf[i]);
    w32(keeper + 0x18, new_paths);
    w32(keeper + 0x1C, new_infos);
    w32(keeper + 0x48, folders);
    call(c, GUEST_UNLOCK, r64(keeper), 0);
    SAY("in: paths %u -> %u, directories %u -> %u, folders %u -> %u, %llu ms", was_paths, new_paths, was_dirs, new_dirs, had, folders, GetTickCount64() - t0);
    return 1;
}

/* Whether the game has read its table (its states are made last). */
static int ready(void) {
    u64 keeper = r64(KEEPER), pair = keeper ? r64(keeper + 0x78) : 0, t = pair ? r64(pair) : 0, s = pair ? r64(pair + 8) : 0;
    return t && r64(t + 0x40) && s && r64(s + 8) && r64(keeper + 0x40) && r64(keeper + 8) && r64(keeper + 0x10);
}

/* The mod's own code (plugin.nro): loaded as ARCropolis loads the mods' when the game starts - the game's module loader, then
 * its main - and then told that the mods are mounted, which the others were told long ago (arcrop_register_event_callback:
 * a character's row, its sounds, are added there). */
static struct { u32 event; u64 fn; } told[32];
static int told_n, telling;
static u64 register_event;
static void on_register_event(Cpu *c) {
    if (telling && told_n < 32) { told[told_n].event = (u32)c->x[0]; told[told_n++].fn = c->x[1]; }
    rt_call(c, register_event);
}
static int run_code(Cpu *c, const u8 *nro, u64 nro_size) {
    ULONGLONG t0 = GetTickCount64();
    u64 image = call(c, GUEST_ALLOC, 0x1000, (nro_size + 0xFFF) & ~0xFFFull), module = room(c, 0x100), out = module + 0x80, bss = 0;
    if (!image || !module) return 0;
    memcpy(G2W(image, nro_size), nro, nro_size);
    memset(G2W(module, 0x100), 0, 0x100);
    Cpu was = *c;
    rt_callsym(c, "_ZN2nn2ro13GetBufferSizeEPmPKv", 2, out, image);
    u64 size = r64(out);
    *c = was;
    if (size && !(bss = call(c, GUEST_ALLOC, 0x1000, size))) return 0;
    if (size) memset(G2W(bss, size), 0, size);
    u32 r = (u32)rt_callsym(c, "_ZN2nn2ro10LoadModuleEPNS0_6ModuleEPKvPvmi", 5, module, image, bss, size, 1ull);
    *c = was;
    w64(out, 0);
    if (!r) r = (u32)rt_callsym(c, "_ZN2nn2ro18LookupModuleSymbolEPmPKNS0_6ModuleEPKc", 3, out, module, rt_guest_copy("main", 5));
    *c = was;
    u64 start = r64(out);
    if (r || !start) { SAY("the mod's code could not be loaded (%#x)", r); return 0; }
    if (!register_event) {
        u64 at = rt_symbol("arcrop_register_event_callback");
        if (at) register_event = rt_hook_function(at, rt_native(on_register_event, "arcrop_register_event_callback"));
    }
    telling = 1;
    call(c, start, 0, 0);
    telling = 0;
    ULONGLONG t1 = GetTickCount64();
    for (int i = 0; i < told_n; i++) call(c, told[i].fn, told[i].event, 0);
    SAY("the mod's code runs: loaded and started in %llu ms, %d calls to say the mods are mounted in %llu ms", t1 - t0, told_n, GetTickCount64() - t1);
    told_n = 0;
    return 1;
}

/* The select screen's tables (ui/param/database: characters, series, layouts, ...). The game reads them once, as it starts
 * (f_710326f040: x19 + 8 * n is the n-th's object, its method at +0x20 reads it; the file stays loaded), and a read empties
 * the table first. The CSK collection adds the plugins' rows in that read: a hook at the object's call says which table it is,
 * one in the prc reader (0x3720d7c) gives a table made of the game's and the rows. A character added later is in its list
 * too, so the tables it hooks are read again, the same way. */
#define TABLE_FIRST (MAIN + 0x326f094)   /* (the first object's five instructions; its call is the last) */
#define TABLE_OF_FILE (MAIN + 0x3269ba0)
#define CHARA_TABLE 0x2100e411d9ull    /* hash40 of ui/param/database/ui_chara_db.prc, */
#define LAYOUT_TABLE 0x224a8bd413ull   /* ... ui_layout_db.prc: what a character adds to */
void csk_give_again(Cpu *c);   /* (hle_skyline.c) */
int rt_inline_hooked(u64 at);
void rt_inline_hook(Cpu *c, u64 at);
static u64 ui_tables;
static int reading_again;
void open_add_ui_tables(u64 tables) { if (!reading_again) ui_tables = tables; }

/* Where a prc's parameters end. */
static u64 prc_end(u64 refs, u64 at, int deep) {
    static const u8 SIZE[] = {0, 1, 1, 1, 2, 2, 4, 4, 4, 4, 4};
    u8 type = *P(u8, at);
    if (type - 1u < 10) return at + 1 + SIZE[type];
    if (type - 11u > 1 || deep > 32) return at + 1;
    u32 n = r32(at + 1);
    u64 end = at + (type == 11 ? 5 + 4ull * n : 9), entries = type == 11 ? at + 5 : refs + r32(at + 5);
    for (u32 i = 0; i < n; i++) {
        u64 e = prc_end(refs, at + r32(type == 11 ? entries + 4ull * i : entries + 8ull * i + 4), deep + 1);
        if (e > end) end = e;
    }
    return end;
}
#define PRC_MAGIC 0x6e626f6361726170ull   /* "paracobn" */
/* The CSK collection puts each table it makes after the ones before and gives the first: the last is the new one. */
u64 open_add_newest(u64 prc) {
    if (!reading_again || r64(prc) != PRC_MAGIC) return prc;
    for (;;) {
        u64 refs = prc + 16 + r32(prc + 8), end = prc_end(refs, refs + r32(prc + 12), 0);
        if (r64(end) != PRC_MAGIC) return prc;
        prc = end;
    }
}
static void read_tables_again(Cpu *c) {
    if (!ui_tables) return;
    Cpu was = *c;
    ULONGLONG t0 = GetTickCount64();
    csk_give_again(c);
    reading_again = 1;
    for (int n = 1; n <= 0x29; n++) {
        u64 first = TABLE_FIRST + 20ull * (n - 1), object = r64(ui_tables + 8ull * n), hooked = 0;
        for (u64 a = first; a < first + 20; a += 4) if (rt_inline_hooked(a)) hooked = a;
        if (!hooked) continue;
        u64 table = r64(r64(object + 8) + 8), rows = r64(table + 0x70), path = r64(table + 8) & 0xFFFFFFFFFFull;
        if (path != CHARA_TABLE && path != LAYOUT_TABLE) continue;
        c->x[19] = ui_tables;
        c->x[0] = object;
        rt_inline_hook(c, hooked);
        *c = was;
        u32 file = r32(table + 0x10);
        call(c, TABLE_OF_FILE, table, r64(ui_tables));
        SAY("table %d (%llx) read again: %llu -> %llu rows, file %x -> %x", n, (unsigned long long)(r64(table + 8) & 0xFFFFFFFFFFull),
                (unsigned long long)rows, (unsigned long long)r64(table + 0x70), file, r32(table + 0x10));
    }
    reading_again = 0;
    *c = was;
    SAY("the select screen's tables: %llu ms", GetTickCount64() - t0);
}

/* A mod's texts (.xmsbt: a name on the select screen, a tip): every text the game shows is asked for by its label in one
 * place (main+0x440, libms' LMS_GetTextByLabel: the open .msbt, the label), so the mods' labels are answered there. The
 * .msbt files stay as they are, whichever is open or comes later. */
#define TEXT_BY_LABEL (MAIN + 0x440)
typedef struct Text { const char *label; u64 at; } Text;
static Text *texts;   /* (by label) */
static u32 text_n;
static u64 text_original;
static SRWLOCK text_lock = SRWLOCK_INIT;
static int by_label(const void *a, const void *b) { return strcmp(((const Text *)a)->label, ((const Text *)b)->label); }
static void text_by_label(Cpu *c) {
    Text key = {P(const char, c->x[1]), 0}, *t;
    AcquireSRWLockShared(&text_lock);
    t = bsearch(&key, texts, text_n, sizeof *texts, by_label);
    u64 at = t ? t->at : 0;
    ReleaseSRWLockShared(&text_lock);
    if (at) { c->x[0] = at; return; }
    u64 original;
    while (!(original = __atomic_load_n(&text_original, __ATOMIC_ACQUIRE))) Sleep(0);   /* (another thread, as the hook is just made) */
    rt_call(c, original);
}
static int add_texts(Cpu *c) {
    char path[700];
    u64 size = 0;
    snprintf(path, sizeof path, "%s/new_texts.bin", work);
    u8 *b = read_file(path, &size);   /* (label, 0, u32 size, the text; kept: the labels are used where they are) */
    if (!b || !size) { free(b); return 1; }
    u64 base = room(c, size * 2);
    if (!base) { free(b); return 0; }
    u8 *to = G2W(base, size * 2);
    u32 n = 0, more = 0, used = 0;
    for (u64 at = 0; at < size; more++) { at += strlen((char *)b + at) + 1; at += 4 + *(u32 *)(b + at); }
    AcquireSRWLockExclusive(&text_lock);
    Text *all = malloc((text_n + more) * sizeof *all);
    for (u64 at = 0; at < size;) {
        const char *label = (char *)b + at;
        at += strlen(label) + 1;
        u32 bytes = *(u32 *)(b + at);
        memcpy(to + used, b + at + 4, bytes);
        all[n++] = (Text){label, base + used};
        used += (bytes + 1) & ~1u;
        at += 4 + bytes;
    }
    for (u32 i = 0; i < text_n; i++) {   /* (a label two mods set: the later's) */
        u32 k = 0;
        while (k < more && strcmp(all[k].label, texts[i].label)) k++;
        if (k == more) all[n++] = texts[i];
    }
    qsort(all, n, sizeof *all, by_label);
    free(texts);
    texts = all; text_n = n;
    ReleaseSRWLockExclusive(&text_lock);
    if (!text_original) __atomic_store_n(&text_original, rt_hook_function(TEXT_BY_LABEL, rt_native(text_by_label, "the mods' texts by label")), __ATOMIC_RELEASE);
    SAY("%u texts%s", more, text_original ? "" : ": the game's own could not be hooked");
    return 1;
}

/* The files the game has that a mod replaces: given to ARCropolis as a plugin gives it files, by callbacks (its own table of
 * which file is whose was made as the game started). Read from the mod as the game asks for them; a later mod's wins. */
typedef struct Read { u64 hash, size; char *at; int encrypted; } Read;
static Read *file_reads;
static int file_reads_n;
static SRWLOCK read_lock = SRWLOCK_INIT;
static int read_of(u64 hash, char *at, size_t n, u64 *size, int *encrypted) {
    int found = 0;
    hash &= 0xFFFFFFFFFFull;
    AcquireSRWLockShared(&read_lock);
    for (int i = file_reads_n; i-- > 0 && !found;)
        if (file_reads[i].hash == hash) {
            snprintf(at, n, "%s", file_reads[i].at);
            *size = file_reads[i].size;
            if (encrypted) *encrypted = file_reads[i].encrypted;
            found = 1;
        }
    ReleaseSRWLockShared(&read_lock);
    return found;
}
static void on_file(Cpu *c) {   /* (hash, out, most, *size) -> bool */
    char at[1200];
    u64 size, out = c->x[1], most = c->x[2], told_size = c->x[3];
    int enc = 0;
    c->x[0] = c->x[0] & 0xFFFFFFFFFFull;
    int ok = read_of(c->x[0], at, sizeof at, &size, &enc);
    u8 *b = ok ? read_file(at, &size) : NULL;
    if (b && enc && !session_crypt_xor(b, size, 0)) { free(b); b = NULL; }
    if (b && size <= most) { memcpy(G2W(out, size), b, size); w64(told_size, size); }
    else { ok = 0; SAY("%s could not be given to the game", ok ? at : "a file"); }
    free(b);
    static volatile LONG said;
    if (ok && InterlockedIncrement(&said) <= 20) SAY("given to the game: %s", enc ? "<session>" : at);
    c->x[0] = ok;
}
static void on_music(Cpu *c) {   /* (hash, char *path, *size) -> bool */
    char at[1200];
    u64 size, out = c->x[1], told_size = c->x[2];
    if (!read_of(c->x[0], at, sizeof at, &size, NULL)) { c->x[0] = 0; return; }
    memcpy(G2W(out, strlen(at) + 1), at, strlen(at) + 1);
    SAY("music: %s", at);
    w64(told_size, size);
    c->x[0] = 1;
}
static int add_reads(Cpu *c) {
    char path[800], line[1400];
    int files = 0, music = 0;
    snprintf(path, sizeof path, "%s/new_reads.txt", work);
    FILE *f = fopen(path, "r");
    Cpu was = *c;
    while (f && fgets(line, sizeof line, f)) {
        char kind;
        unsigned long long hash, size;
        int at = 0;
        line[strcspn(line, "\r\n")] = 0;
        if (sscanf(line, "%c %llx %llu %n", &kind, &hash, &size, &at) != 3 || !at) continue;
        AcquireSRWLockExclusive(&read_lock);
        if (!(file_reads_n & 63)) {
            Read *more = realloc(file_reads, (file_reads_n + 64) * sizeof *file_reads);
            if (more) file_reads = more;
            else at = 0;
        }
        if (at) file_reads[file_reads_n++] = (Read){hash, size, _strdup(line + at), kind == 'e'};
        ReleaseSRWLockExclusive(&read_lock);
        if (!at) { fclose(f); return 0; }
        if (kind == 'm') { rt_callsym(c, "arcrop_register_callback_with_path", 2, (u64)hash, rt_native(on_music, "a new mod's music")); music++; }
        else { rt_callsym(c, "arcrop_register_callback", 3, (u64)hash, (u64)size, rt_native(on_file, "a new mod's file")); files++; }
        *c = was;
    }
    if (f) fclose(f);
    if (files + music) SAY("%d files and %d tunes of the game's replaced", files, music);
    return 1;
}

/* The game's own directories that got files (a fighter's "cmn"): one that is loaded - its fighter picked, or still there from
 * the last match - keeps the files it was loaded with, so the new ones wait until it is let go. */
static u32 wait_for[256];
static u8 wait_file[256];   /* (a file's number, not a directory's: what a mode reads as the player goes into it) */
static int wait_n;
static int read_waits(void) {
    char path[800];
    snprintf(path, sizeof path, "%s/new_wait.txt", work);
    FILE *f = fopen(path, "r");
    wait_n = 0;
    char line[40];
    while (f && wait_n < 256 && fgets(line, sizeof line, f)) {
        wait_file[wait_n] = *line == 'f';
        if (sscanf(line + 2 * wait_file[wait_n], "%u", &wait_for[wait_n]) == 1) wait_n++;
    }
    int ok = f != NULL && wait_n < 256;
    if (f) fclose(f);
    return ok;
}
static int file_held(u64 keeper, u32 file) {   /* (a file's state: which data it has, and whether any; the data's: where, how many hold it) */
    if (file >= r32(keeper + 0x18)) return 0;
    u64 at = r64(keeper + 8) + 8ull * file;
    u32 data = r32(at);
    return (*P(u8, at + 4) & 1) && data < r32(keeper + 0x1C) && r32(r64(keeper + 0x10) + 0x18ull * data + 8);
}
static int in_use(void) {   /* (a directory's state: a u32, then how many hold it) */
    static u32 said;
    u64 keeper = r64(KEEPER), states = r64(keeper + 0x40);
    for (int i = 0; i < wait_n; i++)
        if (wait_file[i]) {
            if (!file_held(keeper, wait_for[i])) continue;
            if (said != wait_for[i]) SAY("waits: the game has file %u loaded", said = wait_for[i]);
            return 1;
        } else if (wait_for[i] < r32(keeper + 0x48) && r32(states + 0x48ull * wait_for[i] + 4)) {
            if (said != wait_for[i]) SAY("waits: the game has directory %u loaded", said = wait_for[i]);
            return 1;
        }
    return 0;
}

/* One step a frame, so that the picture stands still for as short as can be. */
static void frame_end(Cpu *c, const u64 args[8], void *unused) {
    (void)args; (void)unused;
    static int step;
    static u64 names;
    if (state == 1) {
        more_wait = !ready() || !swap_may_go() ? 1 : in_use() ? 2 : 0;
        if (more_wait) return;
        step = 0;
        InterlockedExchange(&state, 2);
        return;
    }
    if (state != 2) return;
    const int BEFORE = 4;   /* (frames that show the bar as it will stand) */
    int ok = 1, k = step++ - BEFORE;
    if (k < 0) return;
    if (k == 0) {
        if (!swap_may_go() || in_use()) { InterlockedExchange(&state, 1); return; }
        char path[800];
        snprintf(path, sizeof path, "%s/new_data.bin", work);
        ok = open_add_data_enc(path, borrowing) && put_in(c);
        for (int i = 0; ok && i < adds_n; i++) fs_mod_added(adds[i].name, borrowing);
        ok = ok && add_texts(c) && add_reads(c);
        names = announcer_names();
    } else if (k <= adds_n) {
        if (adds[k - 1].code) ok = run_code(c, adds[k - 1].code, adds[k - 1].size);
    } else {
        for (int i = 0; i < adds_n; i++) if (adds[i].code) { read_tables_again(c); announcer_again(c, names); break; }
        InterlockedExchange(&state, 3);
    }
    if (!ok) InterlockedExchange(&state, -1);
}

int open_add_now(void) { return state == 2; }

int open_add_can(void) {
    return most_paths && (!swap_waiting() || mod_share_session_on()) && rt_symbol("arcrop_register_callback") && rt_code_patches_on() > 0;
}

/* A game that starts can take one now: its tables are read, and the mods it starts with are in them. */
int open_add_ready(void) { return open_add_can() && ready() && (swap_waiting() ? swap_at_save() : swap_may_go()); }

static void (*say_part)(float part, const char *detail);
static void tool_goes_on(unsigned ms) {   /* (about ten seconds a moveset; the bar never says it is done before it is) */
    float x = (float)ms / (8000.0f * (float)(adds_n ? adds_n : 1));
    say_part(0.05f + 0.75f * (x < 0.8f ? x : 1 - 0.16f / x), "You can keep playing while it goes on.");
}

/* The tables, with the mods' files added: 1 made, 0 they need a new game. */
static int make(const char *names) {
    u64 keeper = r64(KEEPER), pair = r64(keeper + 0x78), table = r64(pair), s = r64(pair + 8), head = r64(s + 8) - 8;
    Part p[24], q[] = {{head, 0x14}, {r64(s + 0x10), 8ull * r32(head + 8)}, {r64(s + 0x18), 32ull * r32(head + 8)}, {r64(s + 0x20), 8ull * r32(head + 16)},
                       {r64(s + 0x28), 4ull * r32(head + 12)}, {r64(s + 0x30), 32ull * r32(head + 16)}};   /* (the size, then the counts: folders, indices, paths) */
    char path[800], args[1000];
    const char *name;
    int since;
    snprintf(path, sizeof path, "%s/mods.txt", work);
    FILE *f = fopen(path, "w");
    if (!f) return 0;
    for (int i = 0; (name = fs_mod_listed(i, &since)); i++) fprintf(f, "%c %s\n", since ? 'l' : 's', name);
    adds_n = 0;
    for (const char *n = names; *n;) {
        size_t l = strcspn(n, "\n");
        if (adds_n == NRO_MAX || l >= sizeof adds->name) { fclose(f); return 0; }
        if (l) snprintf(adds[adds_n++].name, sizeof adds->name, "%.*s", (int)l, n);
        if (l) fprintf(f, "n %.*s\n", (int)l, n);
        n += l + (n[l] == '\n');
    }
    if (fclose(f) || !adds_n) return 0;
    snprintf(path, sizeof path, "%s/table.bin", work);
    int ok = write_parts(path, p, table_parts(table, p));
    snprintf(path, sizeof path, "%s/search.bin", work);
    ok = ok && write_parts(path, q, 6);
    if (!ok) { SAY("the tables could not be written to %s", work); return 0; }
    snprintf(args, sizeof args, "\"%s\" \"%s\" %llu %llu", mods_root(), work, (unsigned long long)open_add_next(), (unsigned long long)r64(table + 0x10));
    if (mods_run_script("live_table.py", args, 10 * 60 * 1000, tool_goes_on)) return 0;
    snprintf(path, sizeof path, "%s/new_table.bin", work);
    if (!(new_table = read_file(path, &table_size)) || table_size < 0x100) return 0;
    snprintf(path, sizeof path, "%s/new_search.bin", work);
    if (!(new_search = read_file(path, &search_size)) || search_size < 0x14) return 0;
    if (!read_waits()) return 0;
    for (int i = 0; i < adds_n; i++) {
        if (borrowing) session_borrow_file(path, sizeof path, fs_run_folder(), adds[i].name, "plugin.nro");
        else snprintf(path, sizeof path, "%s/mods/%s/plugin.nro", mods_root(), adds[i].name);
        adds[i].code = read_file(path, &adds[i].size);
        if (!adds[i].code && GetFileAttributesA(path) != INVALID_FILE_ATTRIBUTES) return 0;
        if (borrowing && adds[i].code && !session_crypt_xor(adds[i].code, adds[i].size, 0)) return 0;
    }
    return 1;
}

/* (one at a time: hle_swap.c's thread) names: the mods folders, a line each. */
int open_add_try(const char *names, void (*progress)(float part, const char *detail)) {
    static int tries;
    const char *run = fs_run_folder();
    if (!open_add_can() || !run || !ready()) return 0;
    say_part = progress;
    progress(0.02f, "You can keep playing while it goes on.");
    char session_dir_path[1200], session_meta[1300];
    session_borrow_dir(session_dir_path, sizeof session_dir_path, run, names);
    snprintf(session_meta, sizeof session_meta, "%s/m.dat", session_dir_path);
    DWORD attr = GetFileAttributesA(session_meta);
    borrowing = attr != INVALID_FILE_ATTRIBUTES && !(attr & FILE_ATTRIBUTE_REPARSE_POINT);
    if (snprintf(work,sizeof work,"%s/%sadd%d",run,borrowing ? "borrowed/" : "",++tries) >= (int)sizeof work ||
        !CreateDirectoryA(work,NULL)) return 0;
    ULONGLONG t0 = GetTickCount64();
    int made = make(names);
    SAY("%s in %.1f s", made ? "the longer tables are made" : "not in the open game: looked", (double)(GetTickCount64() - t0) / 1000);
    if (made) {
        InterlockedExchange(&state, 1);
        mod_share_session_made();
        while (state == 1 || state == 2) {
            progress(0.85f, more_wait == 2 ? "Almost there! It goes on once you leave the fighter select screen."
                          : more_wait ? "Almost there! It goes on once you are back in the menus." : "One moment...");
            Sleep(30);
        }
    }
    int ok = made && state == 3;
    for (int i = 0; i < adds_n; i++) { free(adds[i].code); adds[i].code = NULL; }
    free(new_table); free(new_search);
    new_table = new_search = NULL;
    char path[800];
    static const char *const DONE[] = {"table.bin", "search.bin", "new_table.bin", "new_search.bin", "new_texts.bin",
                                       "mods.txt", "new_reads.txt", "new_wait.txt", "new_files.txt"};   /* (some 100 MB + temp metadata) */
    for (size_t i = 0; i < sizeof DONE / sizeof *DONE; i++) { snprintf(path, sizeof path, "%s/%s", work, DONE[i]); DeleteFileA(path); }
    if (!ok) { snprintf(path, sizeof path, "%s/new_data.bin", work); DeleteFileA(path); }   /* (stays where the game has it open) */
    InterlockedExchange(&state, 0);
    return ok;
}

__attribute__((constructor)) static void open_add_start(void) { frame_hook_add(FRAME_HOOK_END, 500, NULL, frame_end, NULL); }
#endif
