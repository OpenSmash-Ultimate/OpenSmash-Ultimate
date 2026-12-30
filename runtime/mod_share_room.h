/* Private-room state in hle_mod_share.c. The pad, CSS, network and present
 * threads share only these snapshots (lock); no disk/network I/O under lock. */
#include "mod_share_face.h"
typedef struct Member {
    u32 ip;
    Digest files[MODS];              /* indexed by OUR catalog, not their order */
    u64 received, face_want, face_asked;
    Request ok, matched, face_req;
    u32 revision;
    u64 pages;
    int complete, heard;             /* heard: their game speaks this version */
    u8 face[FACE_BYTES];
} Member;
static Member members[PEERS];
static struct {
    int live, seat, pad, fighter, pressed, pending, accepted, retry;
    int css, random;                 /* the select screen is up, by the game's scene; Random under the hand and it may not be */
    u64 cards[8], frame, replay, since;
    int pads[8], colors[8];
    u32 serial;
    ShareTile tiles[256];
    unsigned count;
    float dx, dy;
} room;
static u32 room_epoch;
static volatile LONG indexing;
static u64 last_index;
static Digest empty_hash;
static u8 face_out[FACE_BYTES];
static int face_ready;
static u32 face_version;

#define UI_RANDOM 0xfd5f7fa78ull   /* ui_chara_random */
int mod_room_enabled(void) { return enabled != 0; }
static Member *member(u32 ip) {
    for (int i = 0; ip && i < PEERS; i++) if (members[i].ip == ip) return members + i;
    return NULL;
}
/* The active mod of a fighter on the screen; color: its costume, -1 any (a tile). A mod with a fighter of its own has every
 * costume of that fighter; one for a fighter of the game only the costumes it has files for. */
static int ui_mod(u64 ui, int color) {
    if (!ui) return -1;
    for (int i = nmods - 1; i >= 0; i--) {
        if (mods[i].item.ui != ui) continue;
        int own = 1, has = 0;
        for (int k = 0; k < mods[i].nslots; k++) if (mods[i].slots[k].chara == ui) {
            own = 0;
            has |= (int)mods[i].slots[k].slot == color;
        }
        if (color < 0 || own || has) return i;
    }
    return -1;
}
static int availability(int id) {
    int status = SHARE_SAME;
    for (int i = 0; i < PEERS; i++) {
        Member *m = members + i;
        if (!m->ip) continue;
        if (!m->complete || same(mods[id].index_hash, empty_hash)) {
            if (!status) status = SHARE_CHECKING;
        } else if (same(m->files[id], empty_hash)) return SHARE_MISSING;
        else if (!same(m->files[id], mods[id].index_hash)) status = SHARE_DIFFERENT;
    }
    return status;
}
static int room_members(void) {
    u32 all[16], valid[PEERS];
    int n = 0;
    if (ldn_role() && net_share_on()) {
        u32 me = net_local_ip();
        int count = me ? net_room_members(all, 16) : 0;
        for (int i = 0; i < count && n < PEERS; i++)
            if (all[i] && all[i] != me && ldn_in_network(all[i])) valid[n++] = all[i];
    }
    if (!n) return 0;
    AcquireSRWLockExclusive(&lock);
    if (!room.live) { room.fighter = room.pad = -1; room.live = 1; room.since = now(); room_epoch++; }
    for (int i = 0; i < PEERS; i++) {
        Member *m = members + i;
        if (!m->ip) continue;
        int here = 0;
        for (int j = 0; j < n; j++) here |= m->ip == valid[j];
        if (here) continue;
        for (int j = 0; j < NOTICES; j++) if (peers[j].req.ip == m->ip) {
            memset(peers + j, 0, sizeof peers[j]); settled[j] = (Request){0};
        }
        memset(m, 0, sizeof *m);
        face_version++;
    }
    for (int i = 0; i < n; i++) if (!member(valid[i])) {
        for (int j = 0; j < PEERS; j++) if (!members[j].ip) {
            members[j].ip = valid[i];
            last_index = 0;
            room.accepted = 0;
            break;
        }
    }
    ReleaseSRWLockExclusive(&lock);
    return 1;
}
/* Never broadcast a name or a portrait to the rest of a relay/code lobby. */
static void room_send(const u8 *data, u32 len) {
    for (int i = 0; i < PEERS; i++) {
        u32 ip = members[i].ip;
        if (ip && ldn_in_network(ip)) net_share_send(ip, data, len);
    }
}

/* A separate, low priority worker hashes the active movesets for tile badges.
 * A selected fighter takes priority and gets a fresh hash in prepare(). */
static DWORD WINAPI index_worker(void *arg) {
    u32 epoch = (u32)(uintptr_t)arg;
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_LOWEST);
    char id[64], dir[1200], args[100], path[1300], line[200];
    snprintf(id, sizeof id, "%lx-%llx-%x-0", GetCurrentProcessId(), (unsigned long long)now(), epoch);
    snprintf(dir, sizeof dir, "%s/mods/.incoming/%s", root, id);
    if (CreateDirectoryA(dir, NULL)) {
        snprintf(args, sizeof args, "index %s", id);
        snprintf(path, sizeof path, "%s/index", dir);
        if (!mods_run_script("mod_share.py", args, 600000, NULL)) {
            FILE *f = fopen(path, "rb");
            AcquireSRWLockExclusive(&lock);
            if (room.live && room_epoch == epoch && f) {
                while (fgets(line, sizeof line, f)) {
                    line[strcspn(line, "\r\n")] = 0;
                    if (strlen(line) <= 65 || line[64] != '\t') continue;
                    for (int j = 0; j < nmods; j++)
                        if (!strcmp(line + 65, mods[j].item.name) && same(empty_hash, mods[j].index_hash))
                            mods[j].index_hash = from_hex(line);
                }
                revision++;
            }
            ReleaseSRWLockExclusive(&lock);
            if (f) fclose(f);
        }
        DeleteFileA(path);
        RemoveDirectoryA(dir);
    }
    InterlockedExchange(&indexing, 0);
    return 0;
}
enum { PAGE = 15 };
static void index_tick(void) {
    static u32 started, sent;
    u8 b[HEAD + 4 + PAGE * 64];
    if (nmods < 0) return;
    if (nmods && started != room_epoch && !InterlockedExchange(&indexing, 1)) {
        HANDLE t = CreateThread(NULL, 0, index_worker, (void *)(uintptr_t)room_epoch, 0, NULL);
        if (t) { CloseHandle(t); started = room_epoch; }
        else InterlockedExchange(&indexing, 0);
    }
    AcquireSRWLockShared(&lock);
    u32 rev = revision;
    ReleaseSRWLockShared(&lock);
    if (sent == rev && now() - last_index < 2500) return;
    last_index = now(); sent = rev;
    for (int at = 0; at == 0 || at < nmods; at += PAGE) {
        int n = nmods - at < PAGE ? nmods - at : PAGE;
        head(b, M_INDEX, (Request){0, rev});
        w16(b + HEAD, nmods); w16(b + HEAD + 2, at);
        AcquireSRWLockShared(&lock);
        for (int j = 0; j < n; j++) {
            memcpy(b + HEAD + 4 + j * 64, mods[at+j].item.key.b, 32);
            memcpy(b + HEAD + 36 + j * 64, mods[at+j].index_hash.b, 32);
        }
        ReleaseSRWLockShared(&lock);
        room_send(b, HEAD + 4 + 64 * n);
    }
}
static void index_in(Member *m, u32 rev, const u8 *p, u32 len) {
    if (len < 4) return;
    u32 total = r16(p), at = r16(p+2);
    if (total > MODS || at % PAGE || (total ? at >= total : at != 0)) return;
    u32 n = total - at < PAGE ? total - at : PAGE;
    if (len != 4 + 64 * n) return;
    if (m->revision != rev) {
        if (m->pages && (i32)(rev - m->revision) < 0) return;
        m->revision = rev;
        m->pages = m->complete = 0;
        memset(m->files, 0, sizeof m->files);
    }
    for (u32 i = 0; i < n; i++) {
        const u8 *key = p + 4 + 64*i;
        for (int j = 0; j < nmods; j++) if (!memcmp(key, mods[j].item.key.b, 32))
            memcpy(m->files[j].b, key + 32, 32);
    }
    m->pages |= 1ull << (at / PAGE);
    m->complete = !total || m->pages == (1ull << ((total + PAGE - 1) / PAGE)) - 1;
}

void mod_room_grid(const ShareTile *tiles, unsigned count, float dx, float dy) {
    if (count > 256 || !(dx > 0 && dy > 0)) return;
    AcquireSRWLockExclusive(&lock);
    memcpy(room.tiles, tiles, count * sizeof *tiles);
    room.count = count; room.dx = dx; room.dy = dy;
    ReleaseSRWLockExclusive(&lock);
}
static void room_change(int id) {
    room.serial++;
    room.fighter = id;
    room.pending = room.accepted = 0;
    room.replay = 0;
}
void mod_room_cards(const u64 ui[8], const int pads[8]) {
    AcquireSRWLockExclusive(&lock);
    if (room.live) {
        room.frame = now();
        memcpy(room.cards, ui, sizeof room.cards);
        memcpy(room.pads, pads, sizeof room.pads);
        for (int s = 0; s < 8; s++) {
            int id = ui_mod(ui[s], -1);
            room.colors[s] = id < 0 ? 0 : mods[id].shown;
        }
        int fighter = -1, apart = 0;
        for (int j = 0; j < nmods; j++) apart |= mods[j].item.ui && availability(j) != SHARE_SAME;
        room.random = 0;
        for (int s = 0; s < 8; s++) if (pads[s] >= 0 && pads[s] < 8) {
            int id = ui_mod(ui[s], room.colors[s]);
            if (id < 0 && ui[s] == UI_RANDOM && apart) { room.random = 1; room.pad = pads[s]; }
            if (id < 0) continue;
            room.seat = s; room.pad = pads[s]; fighter = id;
            break;
        }
        if (fighter != room.fighter) room_change(fighter);
    }
    ReleaseSRWLockExclusive(&lock);
}
static int counterpart_at(const Item *item) {
    Mod *m = counterpart(item);
    return m ? (int)(m - mods) : -1;
}
static int preview_slot(int seat) {
    if (room.pads[seat] >= 0) return -1;
    for (int i = 0; i < PEERS; i++) {
        const Pick *p = peers + i;
        if (!p->req.ip || p->hover || p->seat != seat || !p->item.ui || now() - p->heard > 6000) continue;
        int id = counterpart_at(&p->item);
        if (id < 0 || !same(mods[id].index_hash, p->req.hash)) return i;
    }
    return -1;
}
/* Another player is on a fighter whose files are not the ones here: a costume changed after its fighter was taken gets
 * there without a press that could be held back, so the match is what waits. */
static int others_apart(u64 t) {
    for (int i = 0; i < PEERS; i++) {
        const Pick *p = peers + i;
        if (!p->req.ip || !p->item.ui || t - p->heard > 6000) continue;
        int id = counterpart_at(&p->item);
        if (id < 0 || !same(mods[id].index_hash, p->hover ? members[i].files[id] : p->req.hash)) return 1;
    }
    return 0;
}
/* By the scene, not by the time since its last frame: a screen that stutters (files read, the other game loading) reads
 * the press afterwards, and it has to have been held back. */
static int room_up(u64 t) { return room.live && (room.css || t - room.frame < 500); }
/* Don't let a missing fighter lock in, including when a player confirms with
 * Plus. A fresh press is a new pick even when the cursor hasn't moved. */
void mod_room_pad(u32 id, u64 *buttons) {
    enum { A = 1, B = 2, PLUS = 1024, MINUS = 2048 };
    if (!enabled || id >= 8) return;
    AcquireSRWLockExclusive(&lock);
    u64 t = now();
    if (room_up(t)) {
        int down = (int)*buttons;
        int hit = down & ~room.pressed;
        room.pressed = down;
        if (down & MINUS) for (int seat = 0; seat < 8; seat++) {
            int i = preview_slot(seat);
            if (i < 0 || peers[i].hover) continue;
            if (hit & MINUS) room.retry = i + 1;
            *buttons &= ~(u64)MINUS;
            break;
        }
        if (others_apart(t)) *buttons &= ~(u64)PLUS;
        if (room.random && room.fighter < 0 && (int)id == room.pad) *buttons &= ~(u64)(A | PLUS);
        if (room.fighter >= 0 && (int)id == room.pad) {
            if (hit & B) room_change(room.fighter);
            if (!room.accepted) {
                if (hit & (A | PLUS)) {
                    room_change(room.fighter);
                    room.pending = 1;
                }
                *buttons &= ~(u64)(A | PLUS);
            } else if (room.replay > t && !(down & B)) *buttons |= A;
        }
    }
    ReleaseSRWLockExclusive(&lock);
}
static void room_accepted(Request r) {
    Member *m = member(r.ip);
    if (!m || !room.pending || r.seq != room.serial || room.fighter < 0 || !same(r.hash, mods[room.fighter].index_hash)) return;
    m->ok = r;
    m->files[room.fighter] = r.hash;
    for (int i = 0; i < PEERS; i++) if (members[i].ip &&
        (members[i].ok.seq != r.seq || !same(members[i].ok.hash, r.hash))) return;
    if (!room.accepted) {
        room.accepted = 1;
        room.replay = now() + 85;
    }
}

/* Preview requests are just a mask of missing thumbnail blocks. They cannot
 * select a path, read a package block, or grant permission for a download. */
static int preview_send(u8 *out, u32 *ip) {
    if (!face_ready || !hovered) return 0;
    int have = 0;
    AcquireSRWLockExclusive(&lock);
    for (int i = 0; i < PEERS; i++) {
        Member *m = members + i;
        if (!m->ip || !m->face_want || m->face_req.seq != sequence || sequence != room.serial) continue;
        unsigned block = 0;
        while (!(m->face_want & (1ull << block))) block++;
        m->face_want &= ~(1ull << block);
        head(out, M_FACE, m->face_req);
        out[HEAD] = (u8)block;
        memcpy(out + HEAD + 1, face_out + BLOCK * block, BLOCK);
        *ip = m->ip;
        have = 1;
        break;
    }
    ReleaseSRWLockExclusive(&lock);
    return have;
}
static void preview_tick(void) {
    u64 t = now();
    for (int i = 0; i < PEERS; i++) {
        u8 b[HEAD + 8];
        int len = 0;
        AcquireSRWLockExclusive(&lock);
        Pick *p = peers + i;
        Member *m = member(p->req.ip);
        u32 ip = p->req.ip;
        if (m && p->item.ui && t - p->heard < 5000 && t - m->face_asked >= 600) {
            if (!p->hover && matches(m->matched, p->req)) {
                head(b, M_OK, p->req);
                len = HEAD;
            } else if (p->face && m->received != FACE_ALL && preview_slot(p->seat) == i) {
                head(b, M_FACE_GET, p->req);
                w64(b + HEAD, FACE_ALL ^ m->received);
                len = HEAD + 8;
            }
            if (len) m->face_asked = t;
        }
        ReleaseSRWLockExclusive(&lock);
        if (len && ldn_in_network(ip)) net_share_send(ip, b, len);
    }
}

/* ---- for the drawing (mod_share_draw.h; the present's thread) ---- */
int mod_room_visible(void) {
    if (!enabled) return 0;
    AcquireSRWLockShared(&lock);
    int show = room.live && now() - room.frame < 450;
    ReleaseSRWLockShared(&lock);
    return show;
}
int mod_room_view(ShareView *v) {
    memset(v, 0, sizeof *v);
    if (!enabled) return 0;
    AcquireSRWLockShared(&lock);
    if (!room.live || now() - room.frame >= 450) { ReleaseSRWLockShared(&lock); return 0; }
    int status[MODS], silent = 0, differ = 0;
    for (int j = 0; j < nmods; j++) status[j] = availability(j);
    for (int i = 0; i < PEERS; i++) silent |= members[i].ip && !members[i].heard;
    v->dx = room.dx; v->dy = room.dy;
    for (unsigned i = 0; i < room.count; i++) {
        int id = ui_mod(room.tiles[i].ui, -1);
        if (id < 0 || !status[id]) continue;
        v->tile[v->ntiles].x = room.tiles[i].x;
        v->tile[v->ntiles].y = room.tiles[i].y;
        v->tile[v->ntiles++].status = status[id];
    }
    v->faces = face_version;
    int retry = 0;
    for (int i = 0; i < 4; i++) {   /* (Local Wireless uses the four-player layout) */
        int id = ui_mod(room.cards[i], room.colors[i]), from = preview_slot(i);
        if (from >= 0) {
            Pick *p = peers + from;
            differ = counterpart_at(&p->item) >= 0;
            v->card[i].preview = retry = 1;
            v->card[i].status = differ ? SHARE_DIFFERENT : SHARE_MISSING;
            snprintf(v->card[i].name, sizeof v->card[i].name, "%s", p->item.label[0] ? p->item.label : p->item.name);
        } else if (id >= 0 && room.pads[i] >= 0) v->card[i].status = status[id];
    }
    if (room.fighter >= 0 && !room.accepted) {
        int st = status[room.fighter];
        if (silent && now() - room.since > 8000) v->msg = "The other player's game is too old for modded fighters";
        else if (room.pending) v->msg = "Waiting for the other player...  A: ask again   B: go back";
        else if (st == SHARE_DIFFERENT) v->msg = "Your files and theirs are not the same  A: compare";
        else if (st == SHARE_MISSING) v->msg = "The other player doesn't have this fighter  A: share it";
        else if (st == SHARE_CHECKING) v->msg = "Comparing fighters...";
    }
    if (room.random && room.fighter < 0) v->msg = "Random is off: you two don't have the same fighters";
    if (retry && !(room.fighter >= 0 && room.pending && !room.accepted))
        v->msg = differ ? "Your copy of this fighter is different  Minus: ask again" : "You don't have this fighter  Minus: ask for it";
    ReleaseSRWLockShared(&lock);
    return 1;
}
int mod_room_face(int seat, unsigned char *rgba) {
    AcquireSRWLockShared(&lock);
    int from = preview_slot(seat);
    Member *m = from < 0 ? NULL : member(peers[from].req.ip);
    int there = m && m->received == FACE_ALL;
    for (int i = 0; there && i < FACE_W * FACE_H; i++) {
        unsigned v = r16(m->face + 2 * i);
        for (int c = 0; c < 4; c++) *rgba++ = (u8)(((v >> (4 * c)) & 15) * 17);
    }
    ReleaseSRWLockShared(&lock);
    return there;
}
