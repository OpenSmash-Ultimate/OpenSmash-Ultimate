/* A mod's files added to a game that is already open: the resource loader's file table and search section, as they are in
 * memory (ARCropolis' own additions in them), are written out, tools/live_table.py adds the mod's files and directories at
 * their ends (no entry the game has moves), and the game gets the longer ones at a frame's end.
 * ARCropolis, Smashline and the CSK collection are left as they are: to them the new files are files the game has.
 *
 * How the game keeps them (main 13.0.5, f_71037505f8 from 0x3752238 on; smash-arc's names in brackets):
 *   main+0x5332f20  the tables' keeper [FilesystemInfo]: +0 its mutex; +8, +0x18 a state per path and how many; +0x10, +0x1c per
 *                   info index; +0x40, +0x48 per folder; +0x78 -> {the table, the search section's own two};
 *   the table [LoadedArc]: +0x40 the file table's header, then a pointer to each of its parts, all set from the header's counts.
 * *
 * SSBU_ADD_MOD=<folder>: that mod, SSBU_ADD_AT seconds after the start (test aid, while this is being made). */
#define _CRT_SECURE_NO_WARNINGS
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "host.h"
#include "frame_hooks.h"

#ifdef _WIN32
#define MAIN 0x7100000000ull
#define KEEPER (MAIN + 0x5332f20)
#define SERVICE (MAIN + 0x5332f28)
#define GUEST_ALLOC (MAIN + 0x392e290)   /* (align, size) */
#define GUEST_LOCK (MAIN + 0x39c1a40)
#define GUEST_UNLOCK (MAIN + 0x39c1a50)

u64 open_add_next(void);
void fs_mod_added(const char *folder);
void game_scene(char name[32]);        /* (gpu_news.c) */
int open_add_data(const char *path);   /* (hle_fs.c: the new files' data, past data.arc's end) */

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

static char work[600];
static int on;
static LONG state;   /* 0 waiting, 1 being made, 2 made, 3 in, -1 failed */
static u8 *new_table, *new_search, *nro;   /* (nro: the mod's own code) */
static u64 table_size, search_size, nro_size;

static DWORD WINAPI make(void *mod) {
    u64 keeper = r64(KEEPER), pair = r64(keeper + 0x78), table = r64(pair), s = r64(pair + 8), head;
    Part p[24];
    char path[700], line[2400];
    ULONGLONG t0 = GetTickCount64();
    int n = table_parts(table, p);
    snprintf(path, sizeof path, "%s/table.bin", work);
    int ok = write_parts(path, p, n);
    head = r64(s + 8) - 8;   /* (the size, then the counts: folders, indices, paths) */
    Part q[] = {{head, 0x14}, {r64(s + 0x10), 8ull * r32(head + 8)}, {r64(s + 0x18), 32ull * r32(head + 8)}, {r64(s + 0x20), 8ull * r32(head + 16)},
                {r64(s + 0x28), 4ull * r32(head + 12)}, {r64(s + 0x30), 32ull * r32(head + 16)}};
    snprintf(path, sizeof path, "%s/search.bin", work);
    ok &= write_parts(path, q, 6);
    if (ok) {
        const char *py = getenv("SSBU_ADD_PYTHON"), *tool = getenv("SSBU_ADD_TOOL");
        snprintf(line, sizeof line, "\"%s\" \"%s\" \"%s\" \"%s\" %llu %llu", py, tool, work, (const char *)mod,
                 (unsigned long long)open_add_next(), (unsigned long long)r64(table + 0x10));
        STARTUPINFOA si = {.cb = sizeof si, .dwFlags = STARTF_USESTDHANDLES, .hStdError = GetStdHandle(STD_ERROR_HANDLE), .hStdOutput = GetStdHandle(STD_ERROR_HANDLE)};
        PROCESS_INFORMATION pi;
        DWORD code = 1;
        if (CreateProcessA(NULL, line, NULL, NULL, TRUE, CREATE_NO_WINDOW, NULL, NULL, &si, &pi)) {
            WaitForSingleObject(pi.hProcess, INFINITE);
            GetExitCodeProcess(pi.hProcess, &code);
            CloseHandle(pi.hProcess); CloseHandle(pi.hThread);
        }
        ok = !code;
    }
    snprintf(path, sizeof path, "%s/new_table.bin", work);
    ok = ok && (new_table = read_file(path, &table_size)) != NULL;
    snprintf(path, sizeof path, "%s/new_search.bin", work);
    ok = ok && (new_search = read_file(path, &search_size)) != NULL;
    snprintf(path, sizeof path, "%s/plugin.nro", (const char *)mod);
    if (!getenv("SSBU_ADD_FILES_ONLY")) nro = read_file(path, &nro_size);
    fprintf(stderr, "[add] %s in %llu ms\n", ok ? "the new table is made" : "the new table could not be made", GetTickCount64() - t0);
    InterlockedExchange(&state, ok ? 2 : -1);
    return 0;
}

static u64 call(Cpu *c, u64 fn, u64 a, u64 b) {
    Cpu was = *c;
    c->x[0] = a; c->x[1] = b;
    rt_call(c, fn);
    u64 r = c->x[0];
    *c = was;
    return r;
}
static u64 room(Cpu *c, u64 bytes) {
    u64 a = call(c, GUEST_ALLOC, 0x10, bytes);
    if (!a) rt_fatal("no room for a mod's files (%llu bytes)", (unsigned long long)bytes);
    return a;
}

/* The states are written by the loader's threads at any time, some past the lock: they never move once the game loads. So
 * each gets room for mods to come as the game has just read its table (hle_skyline.c rt_inline_hook, after ARCropolis' own
 * hook there), and adding a mod only raises the counts: what is past them is zeros, as a file not loaded is. */
enum { ROOM_PATHS = 1 << 18, ROOM_INFOS = 1 << 18, ROOM_FOLDERS = 1 << 13 };
static u32 most_paths, most_infos, most_folders;
static u32 more_room(Cpu *c, u64 field, u64 count_field, u32 more, u32 each) {
    u32 had = r32(count_field), all = had + more;
    u64 a = room(c, (u64)all * each);
    u8 *to = G2W(a, (u64)all * each);
    memset(to + (u64)had * each, 0, (u64)more * each);
    memcpy(to, G2H(r64(field)), (u64)had * each);
    w64(field, a);
    return all;
}
void open_add_table_read(Cpu *c) {
    u64 keeper = r64(KEEPER);
    if (!on || most_paths || !keeper) return;
    most_paths = more_room(c, keeper + 8, keeper + 0x18, ROOM_PATHS, 8);
    most_infos = more_room(c, keeper + 0x10, keeper + 0x1C, ROOM_INFOS, 0x18);
    most_folders = more_room(c, keeper + 0x40, keeper + 0x48, ROOM_FOLDERS, 0x48);
}

static void put_in(Cpu *c) {
    u64 keeper = r64(KEEPER), pair = r64(keeper + 0x78), t = r64(pair), s = r64(pair + 8);
    call(c, GUEST_LOCK, r64(keeper), 0);
    ULONGLONG t0 = GetTickCount64();
    u64 blob = room(c, table_size);
    memcpy(G2W(blob, table_size), new_table, table_size);
    /* each part's place, by the new counts */
    u64 h = blob, at = h + 0x58;
    u32 was_paths = r32(r64(t + 0x40) + 4), was_dirs = r32(r64(t + 0x40) + 0xC), was_extra = r32(r64(t + 0x40) + 0x40);
    u64 f[19];
    f[0] = h; f[1] = at; at += 12ull * *P(u8, h + 0x38);
    f[2] = at; u64 quick = at; at += 16;
    f[3] = at; at += 12ull * r32(quick);
    f[4] = at; at += 8ull * r32(quick + 4);
    f[5] = at; at += 12ull * r32(quick + 4);
    f[6] = at; at += 4ull * r32(quick + 8);
    f[7] = at; at += 16ull * r32(quick + 12);
    f[8] = at; at += 8 + 8ull * r32(at + 4);
    u32 more = r32(h + 0x28);
    const u64 sizes[] = {8ull * r32(h + 4), 32ull * r32(h + 4), 8ull * r32(h + 8), 8ull * r32(h + 0xC), 0x34ull * r32(h + 0xC),
        0x1Cull * (r32(h + 0x10) + r32(h + 0x24) + r32(h + 0x40)), 8ull * r32(h + 0x14), 16ull * (r32(h + 0x18) + more + r32(h + 0x4C)),
        12ull * (r32(h + 0x1C) + more + r32(h + 0x50)), 16ull * (r32(h + 0x20) + more + r32(h + 0x54))};
    for (int i = 0; i < 10; i++) { f[9 + i] = at; at += sizes[i]; }
    if (at != blob + table_size) rt_fatal("the new file table is %llu bytes, its counts say %llu", (unsigned long long)table_size, (unsigned long long)(at - blob));
    /* (the new tables hold all the old ones do, each entry where it was: a thread that reads one old and one new is right) */
    for (int i = 1; i < 19; i++) if (i != 8 && i != 9) w64(t + PART_FIELD[i], f[i]);
    w64(t + PART_FIELD[8], f[8]);
    w64(t + PART_FIELD[9], f[9]);
    w64(t + PART_FIELD[0], f[0]);
    /* (the extra section, +0xE0 on, stays where it is: it names entries by number) */
    if (r64(t + 0xF0)) w64(t + 0xF0, f[14] + 0x1Cull * (r32(h + 0x10) + r32(h + 0x24)));
    /* the search section */
    u64 sb = room(c, search_size);
    memcpy(G2W(sb, search_size), new_search, search_size);
    u32 nf = r32(sb + 8), ni = r32(sb + 12), np = r32(sb + 16);
    u64 sf[5] = {sb + 0x14, sb + 0x14 + 8ull * nf, sb + 0x14 + 40ull * nf, sb + 0x14 + 40ull * nf + 8ull * np, sb + 0x14 + 40ull * nf + 8ull * np + 4ull * ni};
    w64(s, sb);
    w64(s + 8, sb + 8);
    for (int i = 0; i < 5; i++) w64(s + 0x10 + 8 * i, sf[i]);
    u32 had = r32(keeper + 0x48), folders = had + r32(h + 0x40) - was_extra;   /* (its count has more than the table's folders) */
    if (r32(h + 4) > most_paths || r32(h + 8) > most_infos || folders > most_folders) rt_fatal("no room for the states of a mod's files");
    w32(keeper + 0x18, r32(h + 4));
    w32(keeper + 0x1C, r32(h + 8));
    w32(keeper + 0x48, folders);
    call(c, GUEST_UNLOCK, r64(keeper), 0);
    fprintf(stderr, "[add] in: paths %u -> %u, directories %u -> %u, folders %u -> %u, %llu ms\n", was_paths, r32(h + 4), was_dirs,
            r32(h + 0xC), had, folders, GetTickCount64() - t0);
    free(new_table); free(new_search);
    new_table = new_search = NULL;
    state = 3;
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
static void run_code(Cpu *c) {
    ULONGLONG t0 = GetTickCount64();
    u64 image = call(c, GUEST_ALLOC, 0x1000, (nro_size + 0xFFF) & ~0xFFFull), module = room(c, 0x100), out = module + 0x80, bss = 0;
    memcpy(G2W(image, nro_size), nro, nro_size);
    memset(G2W(module, 0x100), 0, 0x100);
    Cpu was = *c;
    rt_callsym(c, "_ZN2nn2ro13GetBufferSizeEPmPKv", 2, out, image);
    u64 size = r64(out);
    *c = was;
    if (size) bss = call(c, GUEST_ALLOC, 0x1000, size);
    if (size) memset(G2W(bss, size), 0, size);
    u32 r = (u32)rt_callsym(c, "_ZN2nn2ro10LoadModuleEPNS0_6ModuleEPKvPvmi", 5, module, image, bss, size, 1ull);
    *c = was;
    w64(out, 0);
    if (!r) r = (u32)rt_callsym(c, "_ZN2nn2ro18LookupModuleSymbolEPmPKNS0_6ModuleEPKc", 3, out, module, rt_guest_copy("main", 5));
    *c = was;
    u64 start = r64(out);
    if (r || !start) { fprintf(stderr, "[add] the mod's code could not be loaded (%#x)\n", r); return; }
    if (!register_event) {
        u64 at = rt_symbol("arcrop_register_event_callback");
        if (at) register_event = rt_hook_function(at, rt_native(on_register_event, "arcrop_register_event_callback"));
    }
    telling = 1;
    call(c, start, 0, 0);
    telling = 0;
    ULONGLONG t1 = GetTickCount64();
    for (int i = 0; i < told_n; i++) call(c, told[i].fn, told[i].event, 0);
    fprintf(stderr, "[add] the mod's code runs: loaded and started in %llu ms, %d calls to say the mods are mounted in %llu ms\n", t1 - t0, told_n, GetTickCount64() - t1);
    told_n = 0;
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
        fprintf(stderr, "[add] table %d (%llx) read again: %llu -> %llu rows, file %x -> %x\n", n, (unsigned long long)(r64(table + 8) & 0xFFFFFFFFFFull),
                (unsigned long long)rows, (unsigned long long)r64(table + 0x70), file, r32(table + 0x10));
    }
    reading_again = 0;
    *c = was;
    fprintf(stderr, "[add] the select screen's tables: %llu ms\n", GetTickCount64() - t0);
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
static void add_texts(Cpu *c) {
    char path[700];
    u64 size = 0;
    snprintf(path, sizeof path, "%s/new_texts.bin", work);
    u8 *b = read_file(path, &size);   /* (label, 0, u32 size, the text; kept: the labels are used where they are) */
    if (!b || !size) { free(b); return; }
    u64 base = room(c, size * 2);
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
    fprintf(stderr, "[add] %u texts%s\n", more, text_original ? "" : ": the game's own could not be hooked");
}

/* SSBU_ADD_LOOK=1: how the added files are, every 5 s. */
static void look(void) {
    static int once;
    if (!once++ && ui_tables)
        for (int i = 0; i < 48; i++) {
            u64 o = r64(ui_tables + 8ull * i), v = i && o > 0x1000000 && !(o & 7) ? r64(o) : 0;
            if (v - MAIN < 0x6000000) fprintf(stderr, "[look] ui table +%x: %llx vtable %llx: %llx %llx %llx %llx %llx %llx\n", 8 * i, (unsigned long long)o, (unsigned long long)(v - MAIN),
                (unsigned long long)(r64(v) - MAIN), (unsigned long long)(r64(v + 8) - MAIN), (unsigned long long)(r64(v + 16) - MAIN), (unsigned long long)(r64(v + 24) - MAIN), (unsigned long long)(r64(v + 32) - MAIN), (unsigned long long)(r64(v + 40) - MAIN));
        }
    static ULONGLONG next;
    static u32 said;
    if (GetTickCount64() < next) return;
    next = GetTickCount64() + 5000;
    u64 keeper = r64(KEEPER), t = r64(r64(keeper + 0x78)), sv = r64(SERVICE);
    u32 n = r32(keeper + 0x48), paths = r32(keeper + 0x18), infos = r32(keeper + 0x1C);
    fprintf(stderr, "[look] service: e4 %02x %02x %02x %02x, 210 %x, 218 %llx, 220 %llx, 228 %x %x %x %x %x %x %x %x\n", *P(u8, sv + 0xE4), *P(u8, sv + 0xE5), *P(u8, sv + 0xE6),
            *P(u8, sv + 0xE7), r32(sv + 0x210), (unsigned long long)r64(sv + 0x218), (unsigned long long)r64(sv + 0x220), r32(sv + 0x228), r32(sv + 0x22C),
            r32(sv + 0x230), r32(sv + 0x234), r32(sv + 0x238), r32(sv + 0x23C), r32(sv + 0x240), r32(sv + 0x244));
    for (u32 i = 0; i < n; i++) {
        u64 d = r64(keeper + 0x40) + 0x48ull * i;
        if (!*P(u8, d + 8) || (*P(u8, d + 9) == 3 && i < n - 60)) continue;
        u32 state[8] = {0}, files = (u32)((r64(d + 0x18) - r64(d + 0x10)) / 4), shown = 0;
        u64 at = r64(d + 0x10);
        fprintf(stderr, "[look] folder %u: directory %u, refs %u, flags %02x %02x %02x %02x, %u files\n", i, r32(d), r32(d + 4), *P(u8, d + 8), *P(u8, d + 9), *P(u8, d + 10),
                *P(u8, d + 11), files);
        for (u32 k = 0; k < files && files < 4000; k++) {
            u32 p = r32(at + 4ull * k);
            if (p >= paths) continue;
            u64 pe = r64(keeper + 8) + 8ull * p;
            u32 ii = r32(pe);
            u64 de = ii < infos ? r64(keeper + 0x10) + 0x18ull * ii : 0;
            u32 st = !de ? 7 : *P(u8, de + 0xD);
            state[st & 7]++;
            if (st != 3 && shown < 6 && said < 200) {
                shown++; said++;
                fprintf(stderr, "[look]    path %u hash %llx: used %u, info %u, refs %d, used %u, state %u, flags %02x %02x, data %llx\n", p,
                        (unsigned long long)(r64(r64(t + 0x60) + 32ull * p) & 0xFFFFFFFFFFull), *P(u8, pe + 4), ii, de ? (int)r32(de + 8) : -1, de ? *P(u8, de + 0xC) : 0, st,
                        de ? *P(u8, de + 0xE) : 0, de ? *P(u8, de + 0xF) : 0, de ? (unsigned long long)r64(de) : 0ull);
            }
        }
        fprintf(stderr, "[look]    states 0..7: %u %u %u %u %u %u %u %u\n", state[0], state[1], state[2], state[3], state[4], state[5], state[6], state[7]);
    }
}

static void frame_end(Cpu *c, const u64 args[8], void *mod) {
    (void)args;
    static ULONGLONG start;
    if (!start) start = GetTickCount64();
    if (!state) {
        const char *e = getenv("SSBU_ADD_AT");
        if (GetTickCount64() - start < 1000ull * (e ? strtoul(e, NULL, 10) : 10) || !ready() || !most_paths) return;
        state = 1;
        CloseHandle(CreateThread(NULL, 0, make, mod, 0, NULL));
    } else if (state == 2) {
        char scene[32], path[700];
        game_scene(scene);   /* (while the game starts it reads its own tables on another thread: added to after that) */
        if (!*scene || !strncmp(scene, "System", 6)) return;
        snprintf(path, sizeof path, "%s/new_data.bin", work);
        static int have;
        if (!have && !(have = open_add_data(path))) { state = -1; return; }
        put_in(c);
        {
            const char *m = mod, *s = m;   /* (its name in the mods folder) */
            for (const char *p = m; *p; p++) if ((*p == '/' || *p == '\\') && p[1]) s = p + 1;
            fs_mod_added(s);
        }
        add_texts(c);
        if (nro) { run_code(c); read_tables_again(c); }
    } else if (state == 3 && getenv("SSBU_ADD_LOOK")) look();
}

__attribute__((constructor)) static void open_add_start(void) {
    char *mod = getenv("SSBU_ADD_MOD"), *w = getenv("SSBU_ADD_WORK");
    if (!mod || !*mod || !w || !*w) return;
    on = 1;
    snprintf(work, sizeof work, "%s", w);
    frame_hook_add(FRAME_HOOK_END, 500, NULL, frame_end, mod);
}
#endif
