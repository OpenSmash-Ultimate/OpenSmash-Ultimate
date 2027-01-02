/* Private-room state in hle_mod_share.c. The pad, CSS, network and present
 * threads share only these snapshots (lock); no disk/network I/O under lock. */
#include "mod_share_face.h"
#include "mod_share_art.h"
typedef struct Member {
    u32 ip;
    Pick plugin_offer;
    Digest plugin_seen;
    Digest files[MODS];              /* indexed by OUR catalog, not their order */
    u64 received, face_want, face_asked;
    Request ok, matched, face_req;
    u32 revision;
    u64 pages;
    int complete, heard;             /* heard: their game speaks this version */
    u64 blank;                       /* the pages with a mod their game has not compared yet */
    int comparing;                   /* there were any when the list was last whole */
    u8 has[MODS / 8], told[MODS / 8];   /* by OUR catalog: they have it (its hash may still be on its way); its name is to be told */
    Request icon_req;                /* the picture of one of our fighters they lack, and its blocks still to send */
    u64 icon_want;
    int card_request;
    Request art_req;                 /* the whole chara_1 of one they lack, and its pieces still to send */
    u64 art_want[ART_MASKS];
    u8 face[FACE_BYTES];
} Member;
static Member members[PEERS];
/* The other players' fighters that are not here: at the end of the select screen, to be asked for there. */
enum { EXTRAS = 64 };
typedef struct Extra {
    Pick pick;                       /* its name and size, once told (named); sequence 0 */
    int named, tries, card_tries;
    int gone;                        /* its player left: its tile is on the open screen still, and keeps its picture until that closes */
    int shown;                       /* the open screen has a tile for it as one of theirs: also once it is here, until the screen opens anew */
    u64 named_at;
    u32 revision;                    /* the list it was last in */
    u64 asked, received;
    u8 *face, *card;
    u64 card_received, card_asked;
    u8 *art;                         /* its whole chara_1, for the card's own slot */
    u64 art_received[ART_MASKS], art_asked, art_shown;   /* (shown: when the game last took it for a card) */
    u32 art_id;                      /* which it is, once it is whole */
    int art_tries;
} Extra;
static Extra extras[EXTRAS];
static int nextras;
static u64 extras_changed;           /* when one that the open screen has no tile for came */
static struct {
    int live, seat, pad, fighter, pressed, pending, accepted, retry;
    unsigned stage, stage_index, stage_pad, stage_cycle;
    int css, random;                 /* the select screen is up, by the game's scene; Random under the hand and it may not be */
    u64 cards[8], frame, replay, since, pressed_at;
    int pads[8], colors[8];
    u32 serial;
    ShareTile tiles[256];
    unsigned count;
    float dx, dy;
    Digest want, over;               /* the extra fighter asked for with A, and the one under the hand */
    int listed;                      /* the open screen has tiles of extra fighters */
    ShareHand hands[8];
    u64 moved;                       /* when this game's hand last moved */
    int press;                       /* the button that is held back for the pending pick, and pressed once it may be */
    char note[200];                  /* why Plus did nothing, and until when that is said */
    u64 note_until;
    int popup;                       /* a native Smash modal popup is open over CSS */
    int reopen;                      /* A on one that came since the screen opened: it opens anew with it */
    u64 card_since[4];               /* when the fighter on a card came there, */
    int native[4];                   /* and that the game itself shows the picture of it */
    u64 popup_until;                 /* short grace window after a popup closes so confirming OK never triggers a share */
} room;
static volatile LONG indexing;
static u64 last_index;
static void extra_pressed(const Extra *e, u64 t);
static int extra_busy(const Extra *e, char *out, size_t n);
static u8 face_out[FACE_BYTES];
static int face_ready;
static u32 face_version;

#define UI_RANDOM 0xfd5f7fa78ull   /* ui_chara_random */
int mod_room_enabled(void) { return enabled != 0; }
static Member *member(u32 ip) {
    for (int i = 0; ip && i < PEERS; i++) if (members[i].ip == ip) return members + i;
    return NULL;
}
/* ---- the other players' fighters (lock held) ---- */
static Extra *extra_of(u32 ip, Digest hash) {
    for (int i = 0; i < nextras; i++) if (same(extras[i].pick.req.hash, hash) && (!ip || extras[i].pick.req.ip == ip)) return extras + i;
    return NULL;
}
static void extra_drop(int i) {
    free(extras[i].face); free(extras[i].card); free(extras[i].art);
    memmove(extras + i, extras + i + 1, (size_t)(--nextras - i) * sizeof *extras);
    memset(extras + nextras, 0, sizeof *extras);
    face_version++;
}
static int on_screen(u64 ui) {
    for (unsigned i = 0; ui && i < room.count; i++) if (room.tiles[i].ui == ui) return 1;
    return 0;
}
static int ghosts(void) {
    for (int i = 0; i < nextras; i++) if (extras[i].gone) return 1;
    return 0;
}
/* Their player left. What the open screen has a tile for stays as it looks: the game itself has nothing to show there but
 * Mario, and the player is often back in a moment (a game that starts again for a mod). */
static void extras_leave(u32 ip) {
    for (int i = nextras - 1; i >= 0; i--) if (!ip || extras[i].pick.req.ip == ip) {
        if (!extras[i].pick.item.stage && on_screen(extras[i].pick.item.ui)) extras[i].gone = 1;
        else extra_drop(i);
    }
}
static void ghosts_drop(void) {
    for (int i = nextras - 1; i >= 0; i--) if (extras[i].gone) extra_drop(i);
}
/* The select screen is the game's as far as the other players' tiles go: in a room, or with some of one that closed. */
static int room_shown(void) { return room.live || (nextras && ghosts()); }
static void extra_seen(u32 ip, const u8 *key, const u8 *hash, u32 rev) {
    Digest k, h;
    memcpy(k.b, key, 32); memcpy(h.b, hash, 32);
    if (same(h, empty_hash) || same(h, no_hash)) return;
    for (int i = 0; i < nextras; i++) if (same(extras[i].pick.item.key, k)) {
        Extra *e = extras + i;
        if (e->pick.req.ip != ip && !e->gone) return;   /* (two of them have it: one tile) */
        e->revision = rev;
        if (e->gone) e->art_tries = 0;
        e->gone = 0;
        e->pick.req.ip = ip;
        if (same(e->pick.req.hash, h)) return;
        /* (its files changed: it is asked for anew, and its tile shows what it had until then) */
        e->pick.req.hash = h;
        e->named = e->tries = e->card_tries = e->art_tries = 0;
        e->asked = e->card_asked = e->art_asked = 0;
        memset(e->art_received, 0, sizeof e->art_received);
        return;
    }
    if (nextras < EXTRAS) extras[nextras++] = (Extra){.pick = {.req = {ip, 0, h}, .item = {.key = k}}, .revision = rev};
}
static void extra_named(const Pick *p) {
    Extra *e = extra_of(p->req.ip, p->req.hash);
    if (!e || e->named || !same(e->pick.item.key, p->item.key)) return;
    e->pick = *p;
    e->named = 1; e->asked = 0; e->tries = 0;
    e->named_at = now();
    if (p->item.stage) {
        SAY("Stage advertised by %s: %s", p->who, p->item.name);
        return;
    }
    if (!on_screen(p->item.ui)) extras_changed = now();
    face_version++;
    SAY("Moveset advertised by %s: %s", p->who, p->item.name);
}
static void extra_face_in(Request r, unsigned block, const u8 *data, int card) {
    Extra *e = extra_of(r.ip, r.hash);
    if (!e || !e->named) return;
    u8 **image = card ? &e->card : &e->face;
    u64 *bits = card ? &e->card_received : &e->received;
    if ((*bits >> block & 1) || (!*image && !(*image = calloc(1, FACE_BYTES)))) return;
    memcpy(*image + BLOCK * block, data, BLOCK);
    *bits |= 1ull << block;
    if (*bits == FACE_ALL) face_version++;
}
static int art_whole(const Extra *e) {
    for (int i = 0; i < ART_MASKS; i++) if (~e->art_received[i]) return 0;
    return 1;
}
static void extra_art_in(Request r, unsigned block, const u8 *data, u32 n, int srgb) {
    static u32 ids;
    Extra *e = extra_of(r.ip, r.hash);
    if (!e || !e->named || e->pick.item.stage || e->art_received[block / 64] >> block % 64 & 1 || (!e->art && !(e->art = calloc(1, ART_ALL)))) return;
    art_piece_in(e->art, block, data, n);
    e->art[ART_SRGB] = srgb == 1;
    e->art_received[block / 64] |= 1ull << block % 64;
    e->art_asked = now();
    e->art_tries = 0;
    if (!art_whole(e)) return;
    e->art_id = ++ids;
    SAY("the picture of %s is here", e->pick.item.name);
}
static Extra *extra_ui(u64 ui) {
    for (int i = 0; ui && i < nextras; i++) if (extras[i].pick.item.ui == ui) return extras + i;   /* (0 until it was named once) */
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
/* One of theirs that came since the screen opened. The game's tile of it is Mario's until the screen opens anew, so it keeps
 * the picture it had. (lock held) */
static int landed(const Extra *e) { return e->shown && ui_mod(e->pick.item.ui, -1) >= 0; }
/* The one whose tile on the open screen is drawn here. */
static Extra *extra_tile(u64 ui) {
    Extra *e = extra_ui(ui);
    return e && (e->shown || ui_mod(ui, -1) < 0) ? e : NULL;
}
/* (their list is here, or its entry for this mod said it all) */
static int availability(int id) {
    int status = SHARE_SAME;
    for (int i = 0; i < PEERS; i++) {
        Member *m = members + i;
        if (!m->ip) continue;
        int has = m->has[id / 8] >> id % 8 & 1;
        if (!has && m->complete) return SHARE_MISSING;
        if (!has || same(mods[id].index_hash, empty_hash) || same(m->files[id], empty_hash)) {
            if (!status) status = SHARE_CHECKING;
        } else if (!same(m->files[id], mods[id].index_hash) || same(m->files[id], no_hash)) status = SHARE_DIFFERENT;
    }
    return status;
}
static int room_members(void) {
    u32 all[16], ldn[8], valid[PEERS];
    int n = 0;
    if (ldn_role() && net_share_on()) {
        u32 me = net_local_ip();
        /* Always read connected LDN nodes directly too: after leaving and recreating a
         * Local Wireless room in the same lobby, the lobby's T_PEERS may lag behind L.net. */
        int ldn_n = me ? ldn_room_peers(ldn, 8) : 0;
        for (int i = 0; i < ldn_n && n < PEERS; i++)
            if (ldn[i] && ldn[i] != me && ldn_in_network(ldn[i])) valid[n++] = ldn[i];
        int count = me ? net_room_members(all, 16) : 0;
        for (int i = 0; i < count && n < PEERS; i++) {
            if (!all[i] || all[i] == me || !ldn_in_network(all[i])) continue;
            int seen = 0;
            for (int k = 0; k < n; k++) seen |= valid[k] == all[i];
            if (!seen) valid[n++] = all[i];
        }
    }
    if (!n) return 0;
    AcquireSRWLockExclusive(&lock);
    if (!room.live) { room.fighter = room.pad = -1; room.live = 1; room.since = now(); }
    for (int i = 0; i < PEERS; i++) {
        Member *m = members + i;
        if (!m->ip) continue;
        int here = 0;
        for (int j = 0; j < n; j++) here |= m->ip == valid[j];
        if (here) continue;
        for (int j = 0; j < NOTICES; j++) if (peers[j].req.ip == m->ip) {
            memset(peers + j, 0, sizeof peers[j]); settled[j] = (Request){0};
        }
        extras_leave(m->ip);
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

/* A separate, low priority worker hashes the active movesets as the game starts and whenever they change, each one said as
 * it is done; what a file hashed to is kept (tools/mod_share.py), so only the first time takes long. Never waits for a room.
 * A selected fighter takes priority and gets a fresh hash in prepare(). */
static char index_dir[1200];
static u32 index_epoch;
static void index_read(unsigned ms) {
    (void)ms;
    char path[1300], line[300];
    snprintf(path, sizeof path, "%s/index", index_dir);
    FILE *f = fopen(path, "rb");
    if (!f) return;
    while (fgets(line, sizeof line, f)) {
        size_t n = strlen(line);
        if (!n || line[n - 1] != '\n') break;   /* (still being written) */
        line[n - 1] = 0;
        char *size = n > 66 && line[64] == '\t' ? line + 65 : NULL, *version = size ? strchr(size, '\t') : NULL, *name = version ? strchr(version + 1, '\t') : NULL;
        if (!name) continue;
        *version++ = 0; *name++ = 0;
        AcquireSRWLockExclusive(&lock);
        if (catalog_epoch != index_epoch) { ReleaseSRWLockExclusive(&lock); break; }
        for (int j = 0; j < nmods; j++) if (!strcmp(name, mods[j].item.name) && same(empty_hash, mods[j].index_hash)) {
            mods[j].index_hash = from_hex(line);
            mods[j].item.size = strtoull(size, NULL, 10);
            snprintf(mods[j].item.version, VER, "%s", version);
            revision++;
        }
        ReleaseSRWLockExclusive(&lock);
    }
    fclose(f);
}
static DWORD WINAPI index_worker(void *arg) {
    (void)arg;
    char path[1300];
    u64 t = now();
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_LOWEST);
    if (!apart("index", "", index_dir, index_read)) {
        index_read(0);
        SAY("movesets compared in %llu ms", (unsigned long long)(now() - t));
    }
    snprintf(path, sizeof path, "%s/index", index_dir);
    DeleteFileA(path);
    RemoveDirectoryA(index_dir);
    InterlockedExchange(&indexing, 0);
    return 0;
}
static void index_start(void) {
    if (nmods <= 0 || index_epoch == catalog_epoch || InterlockedExchange(&indexing, 1)) return;
    index_epoch = catalog_epoch;
    HANDLE t = CreateThread(NULL, 0, index_worker, NULL, 0, NULL);
    if (t) CloseHandle(t);
    else { index_epoch = 0; InterlockedExchange(&indexing, 0); }
}
enum { PAGE = 15 };
static void index_tick(void) {
    static u32 sent;
    u8 b[HEAD + 4 + PAGE * 64];
    if (nmods < 0) return;
    AcquireSRWLockShared(&lock);
    u32 rev = revision;
    ReleaseSRWLockShared(&lock);
    if (now() - last_index < (sent == rev ? 2500 : 250)) return;   /* (many are done at once while the index is made) */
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
static int is_hash(const Digest *mine, const u8 *theirs) {
    return !memcmp(mine->b, theirs, 32) && !same(*mine, empty_hash) && !same(*mine, no_hash);
}
static int is_here(Digest hash) {
    for (int j = 0; j < nmods; j++) if (is_hash(&mods[j].index_hash, hash.b)) return 1;
    return 0;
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
        m->pages = m->blank = m->complete = 0;
        memset(m->files, 0, sizeof m->files);
        memset(m->has, 0, sizeof m->has);
    }
    for (u32 i = 0; i < n; i++) if (!memcmp(p + 36 + 64*i, empty_hash.b, 32)) m->blank |= 1ull << (at / PAGE);
    for (u32 i = 0; i < n; i++) {
        const u8 *key = p + 4 + 64*i;
        int here = 0;
        for (int j = 0; j < nmods; j++) if (!memcmp(key, mods[j].item.key.b, 32) || is_hash(&mods[j].index_hash, key + 32)) {   /* (the same files under another name are the same mod) */
            memcpy(m->files[j].b, key + 32, 32);
            m->has[j / 8] |= (u8)(1 << j % 8);
            here = 1;
            if (mods[j].item.stage && !same(m->files[j], mods[j].index_hash))
                extra_seen(m->ip, key, key + 32, rev);
        }
        if (!here) extra_seen(m->ip, key, key + 32, rev);
    }
    m->pages |= 1ull << (at / PAGE);
    m->complete = !total || m->pages == (1ull << ((total + PAGE - 1) / PAGE)) - 1;
    if (m->complete) m->comparing = m->blank != 0;
    for (int i = nextras - 1; m->complete && i >= 0; i--) if (extras[i].pick.req.ip == m->ip && !extras[i].gone && !landed(extras + i) &&
        (extras[i].revision != rev || (!extras[i].pick.item.stage && is_here(extras[i].pick.req.hash)))) extra_drop(i);
}

/* The game thread looks a fighter's framing up (hle_select_screen.c), one at a time; asked again after a live addition,
 * which reads the game's table again. */
static u64 framing_want, framing_have;   /* (lock) */
static Framing framing_got;
u64 mod_room_framing_wanted(void) { return __atomic_load_n(&framing_want, __ATOMIC_RELAXED); }
void mod_room_framing(u64 ui, float x, float y, float scale) {
    AcquireSRWLockExclusive(&lock);
    if (ui == framing_want) {
        framing_got = (Framing){x, y, scale};
        framing_have = ui;
        framing_want = 0;
    }
    ReleaseSRWLockExclusive(&lock);
}
/* 0: not yet. After 3 s without an answer, the framing of a fighter that has no row. */
static int framing_of(Mod *m, Framing *out) {
    int there = 1;
    *out = (Framing){0, 0, 1};
    AcquireSRWLockExclusive(&lock);
    if (!m->framing_asked) {
        m->framing_asked = now();
        framing_have = 0;
        framing_want = m->item.ui;
        there = !m->item.ui;
    } else if (m->item.ui && framing_have == m->item.ui) *out = framing_got;
    else if (m->item.ui && now() - m->framing_asked < 3000) {
        framing_want = m->item.ui;
        there = 0;
    }
    ReleaseSRWLockExclusive(&lock);
    return there;
}

/* The whole chara_1 of each of theirs, one at a time and after all else that is asked for: first of the ones under a hand, then,
 * so that it is there before a hand is, of the rest. A game from before this doesn't answer, and is not asked for long. */
static void art_tick(int others) {
    u64 t = now();
    u8 b[HEAD + 8 * ART_MASKS];
    u32 ip = 0;
    AcquireSRWLockExclusive(&lock);
    Extra *next = NULL;
    for (int i = -4; i < nextras && !next; i++) {
        if (i >= 0 && (others || downloading())) break;
        Extra *e = i < 0 ? extra_ui(room.cards[i + 4]) : extras + i;
        if (e && e->named && !e->gone && !e->pick.item.stage && e->pick.item.ui && e->art_tries < 6 && !art_whole(e)) next = e;
    }
    if (next && t - next->art_asked >= 500) {
        head(b, M_ART_GET, next->pick.req);
        for (int i = 0; i < ART_MASKS; i++) w64(b + HEAD + 8 * i, ~next->art_received[i]);
        ip = next->pick.req.ip;
        next->art_asked = t;
        next->art_tries++;
    }
    ReleaseSRWLockExclusive(&lock);
    if (ip && ldn_in_network(ip)) net_share_send(ip, b, sizeof b);
}
static int art_wanted(const Member *m) {
    u64 any = 0;
    for (int i = 0; i < ART_MASKS; i++) any |= m->art_want[i];
    return m->ip && any;
}
/* (owner) The next piece asked for: its message's length, or 0. */
static u32 art_send(u8 *out, u32 *ip, int may) {   /* (may: also through the lobby's server) */
    u32 len = 0;
    AcquireSRWLockExclusive(&lock);
    for (int i = 0; i < PEERS && !len; i++) {
        Member *m = members + i;
        const Mod *o = NULL;
        if (!art_wanted(m) || !(may || net_share_fast(m->ip))) continue;
        for (int j = 0; j < nmods; j++) if (same(mods[j].index_hash, m->art_req.hash)) o = mods + j;
        if (!o || o->no_art) memset(m->art_want, 0, sizeof m->art_want);
        if (!o || !o->art) continue;
        unsigned block = 0;
        while (!(m->art_want[block / 64] >> block % 64 & 1)) block++;
        m->art_want[block / 64] &= ~(1ull << block % 64);
        head(out, M_ART, m->art_req);
        out[HEAD] = (u8)block;
        out[HEAD + 1] = o->art[ART_SRGB];
        len = HEAD + 2 + art_piece(o->art, block, out + HEAD + 2);
        *ip = m->ip;
    }
    ReleaseSRWLockExclusive(&lock);
    return len;
}

/* Asks for the names of the others' fighters that are not here, then for their pictures one after another; answers the same. */
static int extras_tick(void) {
    u64 t = now();
    int asks = 0, busy = 0;
    u8 b[HEAD + 8];
    /* A hovered guest tile needs its own Chara 1, independent of what
     * the owner is pointing at and of the Chara 7 thumbnail cache. */
    for (int seat = 0; seat < 4; seat++) {
        AcquireSRWLockExclusive(&lock);
        Extra *e = extra_ui(room.cards[seat]);
        u32 ip = 0;
        int real = e && art_whole(e) && (room.native[seat] || t < room.card_since[seat] + 300);   /* (the game shows the whole one itself: not without ARCropolis) */
        if (e && e->named && !e->gone && e->card_received != FACE_ALL && !real && e->card_tries < 40) {
            /* Card and icon requests share one send queue. Allow time for the
             * portrait to arrive, without blocking icons on older clients. */
            if (t - e->card_asked >= 450) {
                ip = e->pick.req.ip;
                head(b, M_CARD_GET, e->pick.req);
                w64(b + HEAD, FACE_ALL ^ e->card_received);
                e->card_asked = t;
                e->card_tries++;
            }
            if (t - e->card_asked < 300) asks = 16;
        }
        ReleaseSRWLockExclusive(&lock);
        if (ip && ldn_in_network(ip)) net_share_send(ip, b, sizeof b);
    }
    for (int i = 0; i < EXTRAS; i++) {
        int len = 0;
        AcquireSRWLockExclusive(&lock);
        Extra *e = extras + i;
        u32 ip = i < nextras && !e->gone ? e->pick.req.ip : 0;
        if (ip && t - e->asked >= 700 && asks < 16) {
            if (!e->named) { head(b, M_ITEM_GET, e->pick.req); len = HEAD; }
            else if (e->pick.face && e->received != FACE_ALL && e->tries < 40) {
                head(b, M_FACE_GET, e->pick.req);
                w64(b + HEAD, FACE_ALL ^ e->received);
                len = HEAD + 8;
                asks = 16;   /* (one picture at a time) */
                e->tries++;
            }
            if (len) { e->asked = t; asks++; }
        } else if (ip && e->named && e->pick.face && e->received != FACE_ALL && e->tries < 40) asks = 16;
        ReleaseSRWLockExclusive(&lock);
        if (len && ldn_in_network(ip)) net_share_send(ip, b, (u32)len);
    }
    for (int i = 0; i < PEERS; i++) {
        Member *m = members + i;
        for (int j = 0; m->ip && j < nmods; j++) {
            AcquireSRWLockExclusive(&lock);
            int tell = m->told[j / 8] >> j % 8 & 1;
            u32 ip = m->ip;
            m->told[j / 8] &= (u8)~(1 << j % 8);
            ReleaseSRWLockExclusive(&lock);
            if (tell && ldn_in_network(ip)) advertise(mods + j, ip, 0);
        }
        AcquireSRWLockShared(&lock);
        Request r = m->icon_req;
        int wants = m->ip && m->icon_want, card = m->card_request;
        ReleaseSRWLockShared(&lock);
        for (int j = 0; wants && j < nmods; j++) if (same(mods[j].index_hash, r.hash)) {
            Mod *o = mods + j;
            u8 **image = card ? &o->card : &o->face;
            int *missing = card ? &o->no_card : &o->faceless;
            Framing framing;
            if (!*image && !*missing && (card || framing_of(o, &framing))) {
                u8 *face = malloc(FACE_BYTES);
                if (face && local_face(o, face, card ? NULL : &framing)) *image = face;
                else { free(face); *missing = 1; }
            }
            break;
        }
        busy |= wants;
        AcquireSRWLockShared(&lock);
        r = m->art_req;
        wants = art_wanted(m);
        ReleaseSRWLockShared(&lock);
        for (int j = 0; wants && j < nmods; j++) if (same(mods[j].index_hash, r.hash)) {
            if (!mods[j].art && !mods[j].no_art && !(mods[j].art = local_art(mods + j))) mods[j].no_art = 1;
            break;
        }
        busy |= wants;
    }
    art_tick(asks);
    return busy;
}

/* The fighters to put at the end of a select screen that opens: those with a tile of their own that no mod here has. */
unsigned mod_room_extras(u64 *ui, unsigned most) {
    unsigned n = 0;
    AcquireSRWLockExclusive(&lock);
    for (int i = 0; room.live && i < nextras && n < most; i++) {
        u64 u = extras[i].gone ? 0 : extras[i].pick.item.ui;
        int here = !u || ui_mod(u, -1) >= 0;
        for (unsigned j = 0; j < n; j++) here |= ui[j] == u;
        if (!here) ui[n++] = u;
    }
    ReleaseSRWLockExclusive(&lock);
    return n;
}
void mod_room_hands(const ShareHand hands[8]) {
    AcquireSRWLockExclusive(&lock);
    for (int i = 0; i < 8; i++)
        if (hands[i].there && hands[i].pad >= 0 && (hands[i].x != room.hands[i].x || hands[i].y != room.hands[i].y)) room.moved = now();
    memcpy(room.hands, hands, sizeof room.hands);
    ReleaseSRWLockExclusive(&lock);
}
static u64 grid_at;   /* when the open screen was laid out */
/* Fighters of theirs that came after the screen was laid out. (One that was there then and has no tile does not fit on it:
 * opening it anew would leave it out again, and so without end.) */
static int unlisted_extras_locked(void) {
    for (int i = 0; i < nextras; i++) {
        const Extra *e = extras + i;
        u64 u = e->named && !e->gone ? e->pick.item.ui : 0;
        if (u && ui_mod(u, -1) < 0 && !on_screen(u) && e->named_at + 300 > grid_at) return 1;
    }
    return 0;
}
/* Whether the screen is to open anew for them, which the player sees: once, with all of them, so not while the other game
 * still compares its mods (a minute the first time) and names one after another, unless nothing came for long. */
static int extras_due(u64 t) {
    if (!extras_changed || !unlisted_extras_locked()) { extras_changed = 0; return 0; }
    int more = 0;
    for (int i = 0; i < PEERS; i++) more |= members[i].ip && members[i].heard && (members[i].comparing || !members[i].pages);
    for (int i = 0; i < nextras; i++) more |= !extras[i].named && !extras[i].gone;
    return t > extras_changed + (more ? 30000 : 1200);
}
void mod_room_grid(const ShareTile *tiles, unsigned count, float dx, float dy) {
    if (count > 256 || !(dx > 0 && dy > 0)) return;
    AcquireSRWLockExclusive(&lock);
    memcpy(room.tiles, tiles, count * sizeof *tiles);
    room.count = count; room.dx = dx; room.dy = dy;
    room.listed = 0;
    grid_at = now();
    for (int i = nextras - 1; i >= 0; i--) {
        Extra *e = extras + i;
        u64 u = e->pick.item.stage ? 0 : e->pick.item.ui;
        int had = e->shown;
        e->shown = on_screen(u) && ui_mod(u, -1) < 0;
        if ((e->gone && !on_screen(u)) || (had && !e->shown && ui_mod(u, -1) >= 0)) extra_drop(i);
    }
    for (unsigned i = 0; i < count; i++) room.listed |= extra_tile(tiles[i].ui) != NULL;
    extras_changed = unlisted_extras_locked() ? now() : 0;
    ReleaseSRWLockExclusive(&lock);
}
static void room_change(int id) {
    room.serial++;
    room.fighter = id;
    room.pending = room.accepted = 0;
    room.replay = 0;
}
static void member_has(Member *m, int id, Digest hash) {
    m->has[id / 8] |= (u8)(1 << id % 8);
    m->files[id] = hash;
}
/* A live addition changes catalog indices, not room membership. Publish one complete snapshot.
 * Retain the peers' picks so an outstanding request can be acknowledged without another press. */
static void publish_mods(Mod *next, int count) {
    int old[MODS], added = -1;
    int plugins_changed = installed.req.ip && plugin_set(installed.item.name);
    AcquireSRWLockExclusive(&lock);
    for (int j = 0; j < count; j++) {
        Mod *o = next + j;
        old[j] = -1;
        for (int k = 0; k < nmods; k++) if (!strcmp(o->item.name, mods[k].item.name) && same(o->item.key, mods[k].item.key)) {
            old[j] = k;
            o->shown = mods[k].shown;
            /* One bundle can replace several existing plugins. Reindex them
             * instead of publishing the pre-install hashes as current. */
            if (plugins_changed && !strncmp(o->item.name, "@plugin_", 8)) break;
            o->index_hash = mods[k].index_hash;
            o->item.size = mods[k].item.size;
            memcpy(o->item.version, mods[k].item.version, VER);
            break;
        }
        if (installed.req.ip && !strcmp(o->item.name, installed.item.name) && same(o->item.key, installed.item.key)) {
            added = j;
            o->index_hash = installed.req.hash;
            o->item.size = installed.item.size;
            memcpy(o->item.version, installed.item.version, VER);
        }
    }
    for (int i = 0; i < PEERS; i++) {
        Member *m = members + i;
        if (!m->ip) continue;
        /* An index received before has no slots for what is new here: it
         * would count as missing there. Wait for a complete list in the
         * new catalog before saying or offering anything. */
        m->pages = m->blank = m->complete = 0;
        if (plugins_changed) m->plugin_offer = (Pick){0};
        Digest files[MODS];
        u8 has[MODS / 8];
        memcpy(files, m->files, sizeof files);
        memcpy(has, m->has, sizeof has);
        memset(m->files, 0, sizeof m->files);
        memset(m->has, 0, sizeof m->has);
        memset(m->told, 0, sizeof m->told);
        for (int j = 0; j < count; j++) {
            int k = old[j];
            if (k >= 0 && (has[k / 8] >> (k % 8) & 1)) member_has(m, j, files[k]);
        }
        if (added >= 0 && m->ip == installed.req.ip) {
            member_has(m, added, installed.req.hash);
            Request r = peers[i].req;
            if (!peers[i].hover && r.seq && same(r.hash, installed.req.hash)) {
                settled[i] = m->matched = r;
                m->face_asked = 0;
            }
        }
    }
    for (int k = 0; k < nmods; k++) { free(mods[k].slots); free(mods[k].face); free(mods[k].card); free(mods[k].art); package_close(&mods[k].pack); }
    memcpy(mods, next, sizeof mods);
    InterlockedExchange(&nmods, count);
    for (int i = nextras - 1; i >= 0; i--) {
        Mod *local = copy_of(&extras[i].pick);
        if (local && !extras[i].shown && (!local->item.stage || same(local->index_hash, extras[i].pick.req.hash))) extra_drop(i);
    }
    room.over = room.want = empty_hash;
    room.listed = 0;
    for (unsigned i = 0; i < room.count; i++) room.listed |= extra_tile(room.tiles[i].ui) != NULL;
    room_change(-1);
    picked = hovered = NULL;
    face_ready = 0;
    catalog_epoch++;
    revision++;
    last_index = 0;
    ReleaseSRWLockExclusive(&lock);
    if (added >= 0) SAY("%s loaded, telling the room it matches", installed.item.name);
    installed = (Pick){0};
}
void mod_room_cards(const u64 ui[8], const int pads[8]) {
    AcquireSRWLockExclusive(&lock);
    if (room_shown()) {
        room.frame = now();
        for (int s = 0; s < 4; s++) {   /* (the game takes a card's picture as the fighter comes on it, and only then) */
            const Extra *e = extra_tile(ui[s]);
            if (ui[s] != room.cards[s]) { room.card_since[s] = room.frame; room.native[s] = 0; }
            if (!e) room.native[s] = 0;
            else if (!room.native[s] && e->art_shown && room.frame - room.card_since[s] < 1000 && e->art_shown + 400 >= room.card_since[s]) room.native[s] = 1;
        }
        memcpy(room.cards, ui, sizeof room.cards);
        memcpy(room.pads, pads, sizeof room.pads);
        for (int s = 0; s < 8; s++) {
            int id = ui_mod(ui[s], -1);
            room.colors[s] = id < 0 ? 0 : mods[id].shown;
        }
        int fighter = -1, apart = 0;
        for (int j = 0; j < nmods; j++) apart |= mods[j].item.ui && availability(j) != SHARE_SAME;
        apart |= room.listed;
        room.random = 0;
        room.over = empty_hash;
        for (int s = 0; s < 8; s++) if (pads[s] >= 0 && pads[s] < 8) {
            Extra *e = extra_tile(ui[s]);
            if (e) { room.over = e->pick.req.hash; room.pad = pads[s]; break; }
        }
        for (int s = 0; s < 8; s++) if (pads[s] >= 0 && pads[s] < 8) {
            int id = ui_mod(ui[s], room.colors[s]);
            if (id < 0 && ui[s] == UI_RANDOM && apart) { room.random = 1; room.pad = pads[s]; }
            if (id < 0 || !room.live || extra_tile(ui[s])) continue;   /* (alone, a fighter of one's own is nobody else's business) */
            room.seat = s; room.pad = pads[s]; fighter = id;
            break;
        }
        if (fighter != room.fighter) room_change(fighter);
    }
    ReleaseSRWLockExclusive(&lock);
}
static int counterpart_at(const Pick *p) {
    Mod *m = copy_of(p);
    return m ? (int)(m - mods) : -1;
}
static int preview_slot(int seat) {
    if (room.pads[seat] >= 0) return -1;
    for (int i = 0; i < PEERS; i++) {
        const Pick *p = peers + i;
        if (!p->req.ip || p->hover || p->seat != seat || !p->item.ui || now() - p->heard > 6000) continue;
        int id = counterpart_at(p);
        if (id < 0 || !same(mods[id].index_hash, p->req.hash)) return i;
    }
    return -1;
}
/* Another player is on a fighter whose files are not the ones here: a costume changed after its fighter was taken gets
 * there without a press that could be held back, so the match is what waits. */
static const Pick *others_apart(u64 t) {
    for (int i = 0; i < PEERS; i++) {
        const Pick *p = peers + i;
        if (!p->req.ip || !p->item.ui || t - p->heard > 6000) continue;
        int id = counterpart_at(p);
        if (id < 0 || !same(mods[id].index_hash, p->hover ? members[i].files[id] : p->req.hash)) return p;
    }
    return NULL;
}
static void plus_waits(const Pick *p, u64 t) {
    if (p) {
        const char *what = p->item.label[0] ? p->item.label : p->item.name;
        if (downloading()) snprintf(room.note, sizeof room.note, "Not yet: %s is still downloading. Press again when it is done", what);
        else if (swap_on()) snprintf(room.note, sizeof room.note, "Not yet: %s is being installed. Press again when it is done", what);
        else snprintf(room.note, sizeof room.note, "Not yet: you don't have the same %s as %s. Minus: ask for it", what, p->who);
    } else snprintf(room.note, sizeof room.note, "Not yet: the other player is still getting %s", mods[room.fighter].item.label);
    room.note_until = t + 4000;
}
/* By the scene, not by the time since its last frame: a screen that stutters (files read, the other game loading) reads
 * the press afterwards, and it has to have been held back - and what we draw over the tiles has to be there still. */
static int room_up(u64 t) { return room_shown() && (room.css || t - room.frame < 500); }
/* The hand is on its way over the other player's fighters: the tile under it is known a frame late. */
static int near_extra(u64 t) {
    if (!room.listed || t - room.moved > 60) return 0;
    for (unsigned i = 0; i < room.count; i++) if (extra_tile(room.tiles[i].ui))
        for (int h = 0; h < 8; h++) if (room.hands[h].there && room.hands[h].pad >= 0) {
            float x = room.hands[h].x - room.tiles[i].x, y = room.hands[h].y - room.tiles[i].y;
            if (fabsf(x) < room.dx / 2 + 25 && fabsf(y) < room.dy / 2 + 25) return 1;
        }
    return 0;
}
void mod_room_popup(int open) {
    AcquireSRWLockExclusive(&lock);
    u64 t = now();
    if (open) { room.popup = 1; room.popup_until = t + 250; }
    else if (room.popup) { room.popup = 0; room.popup_until = t + 250; }
    ReleaseSRWLockExclusive(&lock);
}
/* Don't let a missing fighter lock in, including when a player confirms with
 * Plus. A fresh press is a new pick even when the cursor hasn't moved. */
/* Stage replacements use the stage resource directory as their identity. The order
 * of the game's tiles can change. List incoming requests first, then our own stages. */
static Extra *stage_choice(ShareView *view, unsigned *count) {
    Extra *incoming[EXTRAS];
    int local[MODS];
    unsigned n = 0, own = 0;
    for (int i = 0; i < nextras; i++) {
        Extra *e = extras + i;
        if (!e->named || !e->pick.item.stage) continue;
        Mod *m = counterpart(&e->pick.item);
        if (!m || !same(m->index_hash, e->pick.req.hash)) incoming[n++] = e;
    }
    for (int j = 0; j < nmods; j++) {
        if (!mods[j].item.stage) continue;
        unsigned i = 0;
        while (i < n && !same(incoming[i]->pick.item.key, mods[j].item.key)) i++;
        if (i == n) local[own++] = j;
    }
    *count = n + own;
    if (!*count) return NULL;
    unsigned at = room.stage_index % *count;
    Extra *e = at < n ? incoming[at] : NULL;
    if (view) {
        const Item *item = e ? &e->pick.item : &mods[local[at-n]].item;
        int status = e ? (counterpart(item) ? SHARE_DIFFERENT : SHARE_MISSING) : availability(local[at-n]);
        const char *action = e ? (status == SHARE_DIFFERENT ? "Differs  (-) Request" : "(-) Request") :
            status == SHARE_SAME ? "Matched" : status == SHARE_MISSING ? "Friend missing" :
            status == SHARE_DIFFERENT ? "Differs" : "Checking...";
        view->stage_status = status;
        view->stage_request = e != NULL;
        snprintf(view->stage_name, sizeof view->stage_name, "%s", item->name);
        snprintf(view->hover, sizeof view->hover, "%s  |  %s%s", item->label, action,
                 *count > 1 ? "   (-)+Right Next" : "");
        if (view->hover[0] >= 'a' && view->hover[0] <= 'z') view->hover[0] -= 'a' - 'A';
        view->msg = view->hover;
    }
    return e;
}
void mod_room_pad(u32 id, u64 *buttons) {
    enum { A = 1, B = 2, PLUS = 1024, MINUS = 2048 };
    if (!enabled || id >= 8) return;
    AcquireSRWLockExclusive(&lock);
    u64 t = now();
    if (room.live && room.stage) {
        enum { RIGHT = 1 << 14 };
        unsigned bit = 1u << id, count;
        /* Only CSS has a per-frame modal close callback. The pad hook refreshes
         * popup_until while a stage-select modal is open. */
        if (t < room.popup_until) {
            room.stage_pad &= ~bit;
            room.stage_cycle &= ~bit;
        } else if ((*buttons & MINUS) || (room.stage_pad & bit)) {
            Extra *e = stage_choice(NULL, &count);
            if (*buttons & MINUS) {
                if (count > 1 || e) {
                    room.stage_pad |= bit;
                    *buttons &= ~(u64)MINUS;
                    if (count > 1 && (*buttons & RIGHT)) {
                        if (!(room.stage_cycle & bit)) room.stage_index = (room.stage_index + 1) % count;
                        room.stage_cycle |= bit;
                        *buttons &= ~(u64)RIGHT;
                    }
                }
            } else {
                if (e && !(room.stage_cycle & bit)) extra_pressed(e, t);
                room.stage_pad &= ~bit;
                room.stage_cycle &= ~bit;
            }
        }
    } else if (room_up(t)) {
        if (room.popup || t < room.popup_until) {
            room.pressed = (int)*buttons;
            ReleaseSRWLockExclusive(&lock);
            return;
        }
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
        const Pick *apart = others_apart(t);
        if (apart) {
            if (hit & PLUS) plus_waits(apart, t);
            hit &= ~PLUS;   /* (the match is what waits: no pick is made of it) */
            *buttons &= ~(u64)PLUS;
        }
        if (!same(room.over, empty_hash) && (int)id == room.pad) {   /* one of theirs: A asks for it */
            Extra *e = extra_of(0, room.over);
            if ((hit & A) && e && (!e->gone || landed(e))) extra_pressed(e, t);
            *buttons &= ~(u64)(A | PLUS);
        } else if (near_extra(t)) *buttons &= ~(u64)A;
        if (room.random && room.fighter < 0 && (int)id == room.pad) *buttons &= ~(u64)(A | PLUS);
        if (room.fighter >= 0 && (int)id == room.pad) {
            if (hit & B) room_change(room.fighter);
            if (!room.accepted) {
                /* Keep the sequence stable while the first comparison and its reply are in flight. */
                if ((hit & PLUS) && room.pending && t - room.pressed_at >= 1500) plus_waits(NULL, t);
                if ((hit & (A | PLUS)) && (!room.pending || t - room.pressed_at >= 1500)) {
                    /* The same button afterwards: A on a fighter that is taken already opens its costumes, where Plus
                     * was to start the match. An A that waits stays one, or the fighter would never be taken. */
                    if (!room.pending || (hit & A)) room.press = hit & A ? A : PLUS;
                    room_change(room.fighter);
                    room.pressed_at = t;
                    room.pending = 1;
                }
                *buttons &= ~(u64)(A | PLUS);
            } else if (room.replay && !(down & B)) {
                /* Start the press on the first pad poll after confirmation. The game can be
                 * busy reopening fighter select for longer than the whole press. */
                if (room.replay == 1) room.replay = t + 85;
                if (room.replay > t && !(apart && room.press == PLUS)) *buttons |= (u64)room.press;
                else room.replay = 0;
            }
        }
    }
    ReleaseSRWLockExclusive(&lock);
}
static void room_accepted(Request r) {
    Member *m = member(r.ip);
    if (!m || !room.pending || r.seq != room.serial || room.fighter < 0 || !same(r.hash, mods[room.fighter].index_hash)) return;
    m->ok = r;
    member_has(m, room.fighter, r.hash);
    for (int i = 0; i < PEERS; i++) if (members[i].ip &&
        (members[i].ok.seq != r.seq || !same(members[i].ok.hash, r.hash))) return;
    if (!room.accepted) {
        room.accepted = 1;
        room.replay = 1;
        SAY("all players have %s (selection %u)", mods[room.fighter].item.name, r.seq);
    }
}

/* Preview requests are just a mask of missing thumbnail blocks. They cannot
 * select a path, read a package block, or grant permission for a download. */
static int preview_send(u8 *out, u32 *ip) {
    int have = 0;
    AcquireSRWLockExclusive(&lock);
    for (int i = 0; i < PEERS && !have; i++) {   /* (a fighter of the list, nobody's pick: extras_tick has its picture) */
        Member *m = members + i;
        if (!m->ip || !m->icon_want) continue;
        const u8 *face = NULL;
        for (int j = 0; j < nmods; j++) if (same(mods[j].index_hash, m->icon_req.hash)) {
            if (m->card_request ? mods[j].no_card : mods[j].faceless) m->icon_want = 0;
            face = m->card_request ? mods[j].card : mods[j].face;
        }
        if (!face || !m->icon_want) continue;
        unsigned block = 0;
        while (!(m->icon_want >> block & 1)) block++;
        m->icon_want &= ~(1ull << block);
        head(out, m->card_request ? M_CARD : M_FACE, m->icon_req);
        out[HEAD] = (u8)block;
        memcpy(out + HEAD + 1, face + BLOCK * block, BLOCK);
        *ip = m->ip;
        have = 1;
    }
    if (have || !face_ready || !hovered) { ReleaseSRWLockExclusive(&lock); return have; }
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
    int show = (room.live && room.stage) || room_up(now());
    ReleaseSRWLockShared(&lock);
    return show;
}
int mod_room_view(ShareView *v) {
    memset(v, 0, sizeof *v);
    if (!enabled) return 0;
    AcquireSRWLockShared(&lock);
    if (room.live && room.stage) {
        unsigned count;
        v->stage = 1;
        stage_choice(v, &count);
        if (now() < room.note_until) snprintf(v->note, sizeof v->note, "%s", room.note);
        ReleaseSRWLockShared(&lock);
        return 1;
    }
    if (!room_up(now())) { ReleaseSRWLockShared(&lock); return 0; }
    int status[MODS], silent = 0, differ = 0, comparing = 0;
    for (int j = 0; j < nmods; j++) status[j] = availability(j);
    for (int i = 0; i < PEERS; i++) {
        silent |= members[i].ip && !members[i].heard;
        comparing |= members[i].ip && members[i].comparing;
    }
    v->dx = room.dx; v->dy = room.dy;
    for (unsigned i = 0; i < room.count; i++) {
        int id = ui_mod(room.tiles[i].ui, -1);
        Extra *e = extra_tile(room.tiles[i].ui);
        if (e && v->nextra < SHARE_EXTRAS) {
            v->extra[v->nextra].x = room.tiles[i].x;
            v->extra[v->nextra].y = room.tiles[i].y;
            v->extra[v->nextra].ui = e->pick.item.ui;
            v->extra[v->nextra].here = id >= 0;
            snprintf(v->extra[v->nextra].name, sizeof v->extra[0].name, "%s", e->pick.item.label[0] ? e->pick.item.label : e->pick.item.name);
            v->nextra++;
        }
        if (id < 0 || e || !status[id]) continue;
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
            differ = counterpart_at(p) >= 0;
            v->card[i].preview = room.native[i] && room.cards[i] == p->item.ui ? 2 : 1;
            retry = 1;
            v->card[i].status = differ ? SHARE_DIFFERENT : SHARE_MISSING;
            snprintf(v->card[i].name, sizeof v->card[i].name, "%s", p->item.label[0] ? p->item.label : p->item.name);
        } else if (id >= 0 && room.pads[i] >= 0 && !extra_tile(room.cards[i])) v->card[i].status = status[id];
        else if (room.listed && extra_tile(room.cards[i])) {   /* (one of theirs under a hand: the game here has no picture of it) */
            Pick *p = &extra_ui(room.cards[i])->pick;
            v->card[i].preview = room.native[i] ? 2 : 1;
            v->card[i].status = id < 0 ? SHARE_MISSING : SHARE_SAME;
            snprintf(v->card[i].name, sizeof v->card[i].name, "%s", p->item.label[0] ? p->item.label : p->item.name);
        }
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
    if (!same(room.over, empty_hash)) {
        Extra *e = extra_of(0, room.over);
        if (e && landed(e)) snprintf(v->hover, sizeof v->hover, "%s is in now  A: open the screen with it", e->pick.item.label[0] ? e->pick.item.label : e->pick.item.name);
        else if (e && e->gone) snprintf(v->hover, sizeof v->hover, "%s has this fighter and left the room", e->pick.who);
        else if (e) snprintf(v->hover, sizeof v->hover, "%s has this fighter and you don't  A: ask for it", e->pick.who);
        if (e) v->msg = v->hover;
        if (e && landed(e)) snprintf(v->note, sizeof v->note, "%s", v->hover);   /* (over the next one's progress) */
        else if (e && !e->gone) extra_busy(e, v->note, sizeof v->note);
    }
    if (!v->msg && comparing) v->msg = "Comparing mods... The other player's fighters come in a moment";
    if (now() < room.note_until) snprintf(v->note, sizeof v->note, "%s", room.note);
    if (room.popup) { v->msg = NULL; v->note[0] = 0; }
    ReleaseSRWLockShared(&lock);
    return 1;
}
/* ---- for the card's own slot (hle_mod_card.c; the game's threads) ---- */
int mod_room_art_wanted(void) { return enabled && room.live && nextras; }
unsigned mod_room_art(u64 ui, unsigned char *out) {
    AcquireSRWLockExclusive(&lock);
    Extra *e = room_shown() ? extra_tile(ui) : NULL;
    unsigned id = e && art_whole(e) ? e->art_id : 0;
    if (id && out) memcpy(out, e->art, ART_ALL);
    if (id) e->art_shown = now();
    ReleaseSRWLockExclusive(&lock);
    return id;
}
int mod_room_on_card(u64 ui) {
    int on = 0;
    AcquireSRWLockShared(&lock);
    for (int i = 0; i < 8; i++) on |= ui && room.cards[i] == ui;
    ReleaseSRWLockShared(&lock);
    return on;
}
static void face_rgba(const u8 *face, unsigned char *rgba) {
    for (int i = 0; i < FACE_W * FACE_H; i++) {
        unsigned v = r16(face + 2 * i);
        for (int c = 0; c < 4; c++) *rgba++ = (u8)(((v >> (4 * c)) & 15) * 17);
    }
}
int mod_room_extra_face(u64 ui, unsigned char *rgba) {
    AcquireSRWLockShared(&lock);
    Extra *e = extra_ui(ui);
    int there = e && e->received == FACE_ALL;
    if (there) face_rgba(e->face, rgba);
    ReleaseSRWLockShared(&lock);
    return there;
}
int mod_room_face(int seat, unsigned char *rgba) {
    AcquireSRWLockShared(&lock);
    u64 ui = room.cards[seat];
    int from = preview_slot(seat);
    Member *m = from < 0 ? NULL : member(peers[from].req.ip);
    int there = m && m->received == FACE_ALL;
    if (there) face_rgba(m->face, rgba);
    Extra *e = from < 0 ? extra_ui(ui) : NULL;
    if (e && e->card_received == FACE_ALL) { face_rgba(e->card, rgba); there = 1; }
    ReleaseSRWLockShared(&lock);
    return there;
}
