/* One Windows sharing peer for tests/test_mod_share.py. Python shuttles the actual packets
 * between two processes. No game, relay, controller or installed mods required. */
#include "../../runtime/hle_mod_share.c"
#include "noswap.h"

const char *fs_run_folder(void) {
    static char run[1200];
    CreateDirectoryA("dump", NULL);
    CreateDirectoryA("dump/skyline", NULL);
    CreateDirectoryA("dump/skyline/run", NULL);
    snprintf(run,sizeof run,"dump/skyline/run/%lu",GetCurrentProcessId());
    CreateDirectoryA(run,NULL);
    return run;
}
int swap_borrow(const char *name) {
    char plain[1400], dir[1400], meta[1500], nro[1500], skin[1500];
    snprintf(plain, sizeof plain, "%s/borrowed/files/%s", fs_run_folder(), name);
    if (GetFileAttributesA(plain) != INVALID_FILE_ATTRIBUTES) return 0; /* must never unpack under plaintext mod name */
    session_borrow_dir(dir, sizeof dir, fs_run_folder(), name);
    snprintf(meta, sizeof meta, "%s/m.dat", dir);
    if (GetFileAttributesA(meta) == INVALID_FILE_ATTRIBUTES) return 0;
    if (!strcmp(name, "Heart")) {   /* (a stage: no code) */
        session_borrow_file(nro, sizeof nro, fs_run_folder(), name, "stage/battlefield/normal/model/heart.numdlb");
        if (GetFileAttributesA(nro) == INVALID_FILE_ATTRIBUTES) return 0;
        printf("installed %s\n", name);
        return 1;
    }
    session_borrow_file(nro, sizeof nro, fs_run_folder(), name, "plugin.nro");
    DWORD a = GetFileAttributesA(nro);
    if (a == INVALID_FILE_ATTRIBUTES || (a & FILE_ATTRIBUTE_REPARSE_POINT)) return 0;
    FILE *pf = fopen(nro, "rb");
    if (!pf) return 0;
    u8 raw[16] = {0};
    size_t pn = fread(raw, 1, sizeof raw, pf);
    fclose(pf);
    if (pn != 3 || !memcmp(raw, "new", 3)) return 0; /* plugin.nro must be encrypted on disk */
    session_crypt_xor(raw, pn, 0);
    if (memcmp(raw, "new", 3)) return 0; /* must decrypt to plaintext in RAM */
    session_borrow_file(skin, sizeof skin, fs_run_folder(), name, "fighter/test/model/body/c80/skin.bin");
    FILE *sf = fopen(skin, "rb");
    if (!sf) return 0;
    u8 sraw[16] = {0};
    size_t sn = fread(sraw, 1, sizeof sraw, sf);
    fclose(sf);
    if (sn < 6 || !memcmp(sraw, "common", 6)) return 0; /* fighter assets must also be encrypted on disk */
    session_crypt_xor(sraw, sn, 0);
    if (memcmp(sraw, "common", 6)) return 0;
    fprintf(stderr,"verified encrypted session mod %s\n", name);
    printf("installed %s\n",name);
    return 1;
}
static u32 me;
static const char *responses;
static const char *python;
static int in_fight;
static int room_gone;
static int relay_peers_empty;
int game_fight_on(void) { return in_fight; }
static int waits_ready;   /* (on the stage a room's player waits on) */
int ldn_fight_on(void) { return in_fight && !waits_ready; }
int ldn_role(void) { return room_gone ? 0 : (int)me; }
int ldn_in_network(u32 ip) { return !room_gone && ip == 3 - me; }
int ldn_room_peers(u32 *out, int max) { if (room_gone || max <= 0) return 0; out[0] = 3 - me; return 1; }
void menu_walk_start(void) {}
int select_again(void) { return 0; }
void settings_restart(void) { abort(); }
int live_game(void) { return 1; }
int net_configured(void) { return 1; }
int net_share_on(void) { return 1; }
int net_share_fast(u32 ip) { return 1; }
void net_share_sink(NetRbSink s) {}
int net_room_members(u32 *ids, int max) { if (relay_peers_empty) { ids[0] = me; return 1; } ids[0] = 1; ids[1] = 2; return 2; }
const char *net_player_name(void) { return my_name; }
u32 net_local_ip(void) { return me; }
void menu_progress(const char *title, const char *detail, float part, unsigned ms) {}
void menu_say(const char *text, unsigned ms) { fprintf(stderr, "%s\n", text); }
void ovl_rect(float x, float y, float w, float h, unsigned color) {}
float ovl_text(float x, float y, float size, unsigned color, const char *s) { return y; }
void ovl_image(const unsigned char *rgba, unsigned w, unsigned h, unsigned version, float sx, float sy, float sw, float sh,
               float x, float y, float dw, float dh) {}
void swap_name(const char *what, float part) { printf("installed %s\n", what); }
int menu_ask(const char *q, const char *detail) { return 1; }
int menu_ask_share(const char *q, const char *detail) { return 1; }
int menu_ask_answer(void) {
    if (!*responses) abort();
    return *responses++ - '0';
}
int mods_tools_ready(void) { return GetFileAttributesA("no-packages") == INVALID_FILE_ATTRIBUTES; }
int mods_run_script(const char *script, const char *args, unsigned wait_ms, void (*tick)(unsigned ms)) {
    char cmd[2400];
    snprintf(cmd, sizeof cmd, "\"%s\" helper.py %s", python, args);
    STARTUPINFOA si = {sizeof si};
    si.dwFlags = STARTF_USESTDHANDLES;
    si.hStdInput = GetStdHandle(STD_INPUT_HANDLE);
    si.hStdOutput = si.hStdError = GetStdHandle(STD_ERROR_HANDLE);
    PROCESS_INFORMATION pi;
    if (!CreateProcessA(NULL, cmd, NULL, NULL, TRUE, CREATE_NO_WINDOW, NULL, NULL, &si, &pi)) return -1;
    DWORD code = 1;
    if (WaitForSingleObject(pi.hProcess, 30000) == WAIT_OBJECT_0) GetExitCodeProcess(pi.hProcess, &code);
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    return (int)code;
}
void net_share_send(u32 dst, const void *data, u32 len) {
    if (dst && !ldn_in_network(dst)) abort();
    const u8 *p = data;
    for (u32 i = 0; i < len; i++) printf("%02x", p[i]);
    puts("");
}
void game_scene(char name[32]) { strcpy(name, ""); }
int main(int argc, char **argv) {
    if (argc == 7 && !strcmp(argv[1], "frame")) {   /* texture, offset x, y, scale, where the tile's picture goes */
        static u8 tile[FACE_BYTES], data[8 << 20];
        FILE *f = fopen(argv[2], "rb");
        u32 n = f ? (u32)fread(data, 1, sizeof data, f) : 0;
        if (f) fclose(f);
        Framing framing = {(float)atof(argv[3]), (float)atof(argv[4]), (float)atof(argv[5])};
        if (!thumbnail(data, n, tile, &framing) || !(f = fopen(argv[6], "wb"))) return 30;
        fwrite(tile, 1, sizeof tile, f);
        return fclose(f) ? 31 : 0;
    }
    if (argc == 3 && !strcmp(argv[1], "hash")) {   /* what a file list is compared by */
        static u8 data[1 << 20];
        FILE *f = fopen(argv[2], "rb");
        u32 n = f ? (u32)fread(data, 1, sizeof data, f) : 0;
        if (f) fclose(f);
        Package p = {0};
        char hash[65];
        if (!parse_manifest(&p, data, n)) return 32;
        hex_digest(hash, p.hash);
        puts(hash);
        return 0;
    }
    if (argc != 4) return 1;
    me = (u32)atoi(argv[1]);
    responses = argv[2]; python = argv[3];
    if (compare_versions("v1.10", "1.9") != 1 || compare_versions("1.0", "1.0.0") ||
        compare_versions("1.1-beta", "1.0") || compare_versions("", "1") || compare_versions("2", "10") != -1) return 2;
    snprintf(my_name, sizeof my_name, "P%u", me);
    session_crypt_init();
    GetCurrentDirectoryA(sizeof root, root);
    get.answer = -1;
    memset(&no_hash, 0xff, sizeof no_hash);
    read_mods();
    enabled = 1;
    room_members();
    int plugins = 0;
    char line[3000];
    while (fgets(line, sizeof line, stdin)) {
        line[strcspn(line, "\r\n")] = 0;
        if (!strcmp(line, "quit")) return 0;
        if (!strcmp(line, "popup_check")) {
            /* While a native Smash popup is open over CSS, A and PLUS must pass straight
             * through even when the cursor is over a fighter the other player lacks. */
            u64 cards[8] = {mods[0].item.ui}, buttons = 1;
            int pads[8] = {0,-1,-1,-1,-1,-1,-1,-1};
            room.css = 1;
            mod_room_cards(cards, pads);
            room_change(room.fighter);
            mod_room_popup(1);
            mod_room_pad(0, &buttons);
            if (buttons != 1 || room.pending) return 14;
            buttons = 1024;
            mod_room_pad(0, &buttons);
            if (buttons != 1024 || room.pending) return 15;
            mod_room_popup(0);
            puts(".");
            fflush(stdout);
            continue;
        }
        if (!strncmp(line, "plus", 4)) {
            /* Plus with a fighter taken. "plus": it waits for the others, and is Plus afterwards, not A. "plus waits": a
             * fighter of the other player's is on its way here, so nothing is asked, and it is said why. */
            mod_share_picture(mods[0].slots[0].chara, mods[0].slots[0].kind, mods[0].slots[0].slot);
            u64 cards[8] = {mods[0].item.ui}, buttons = 0;
            int pads[8] = {0,-1,-1,-1,-1,-1,-1,-1};
            ShareView v;
            room.css = 1;
            mod_room_cards(cards, pads);
            if (!strcmp(line, "plus done")) {
                mod_room_pad(0, &buttons);
                if (!room.accepted || buttons != 1024) return 50;
            } else {
                room_change(room.fighter);
                mod_room_pad(0, &buttons);
                buttons = 1024;
                mod_room_pad(0, &buttons);
                if (buttons) return 51;
                int waits = !strcmp(line, "plus waits");
                if (room.pending == waits) return 52;
                if (waits && (!mod_room_view(&v) || !strstr(v.note, "still downloading"))) return 53;
                picks_look();
            }
            puts(".");
            fflush(stdout);
            continue;
        }
        if (!strcmp(line, "waits")) { in_fight = waits_ready = 1; puts("."); fflush(stdout); continue; }
        if (!strcmp(line, "fight 1")) { in_fight = 1; puts("."); fflush(stdout); continue; }
        if (!strcmp(line, "fight 0")) { in_fight = 0; puts("."); fflush(stdout); continue; }
        if (!strcmp(line, "check")) {
            if (room.fighter != 0 || !room.accepted || availability(0) != SHARE_SAME) return 6;
            u64 buttons = 0;
            room.css = 1;
            mod_room_pad(0, &buttons);
            if (!(buttons & 1)) return 8;
            puts(".");
            fflush(stdout);
            continue;
        }
        if (!strcmp(line, "plugins")) {
            plugins = 1;
            for (int j = 0; j < nmods; j++)
                if (is_plugin_name(mods[j].item.name) && !prepare(mods + j)) return 12;
            index_tick();
        } else if (!strcmp(line, "list")) {
            if (nmods < 1 || !prepare(mods)) return 9;
            package_close(&mods[0].pack);  /* only the background fingerprint is available */
            index_tick();
        } else if (!strcmp(line, "lists")) {
            for (int j = 0; j < nmods; j++) if (!prepare(mods + j)) return 9;
            index_tick();
        } else if (!strcmp(line, "landed")) {
            /* The one asked for is here, the screen not opened anew yet: its tile keeps its picture, and A on it opens the screen. */
            ShareTile tile = room.tiles[0];
            u64 cards[8] = {tile.ui}, buttons = 0;
            int pads[8] = {0,-1,-1,-1,-1,-1,-1,-1};
            ShareView v;
            mod_room_cards(cards, pads);
            if (ui_mod(tile.ui, -1) < 0 || !mod_room_view(&v) || v.nextra != 1 || !v.extra[0].here || v.ntiles) return 63;
            if (!strstr(v.note, "is in now") || room.fighter >= 0) return 64;
            mod_room_pad(0, &buttons);
            buttons = 1;
            mod_room_pad(0, &buttons);
            if (buttons || !room.reopen || nqueue || !same(room.want, empty_hash)) return 65;
            room.reopen = 0;
            mod_room_grid(&tile, 1, 144, 82);
            mod_room_cards(cards, pads);
            if (!mod_room_view(&v) || v.nextra || room.fighter < 0) return 66;
        } else if (!strncmp(line, "press ", 6)) {   /* (A on one of theirs, by its name) */
            u64 ui[8], buttons = 1;
            int pads[8] = {0,-1,-1,-1,-1,-1,-1,-1}, n = mod_room_extras(ui, 8), i = 0;
            while (i < n && strcmp(extra_ui(ui[i])->pick.item.name, line + 6)) i++;
            if (i == n) return 60;
            u64 cards[8] = {ui[i]}, none = 0;
            ShareTile tile = {ui[i], 0, 0};
            ShareView v;
            mod_room_grid(&tile, 1, 144, 82);
            mod_room_cards(cards, pads);
            if (!mod_room_view(&v)) return 61;
            fprintf(stderr, "hover: %s\n", v.note[0] ? v.note : v.msg ? v.msg : "");
            mod_room_pad(0, &none);
            mod_room_pad(0, &buttons);
            if (buttons) return 62;
            if (!mod_room_view(&v)) return 61;
            if (v.note[0]) fprintf(stderr, "note: %s\n", v.note);
            room.note_until = 0;
        } else if (!strcmp(line, "stage") || !strcmp(line, "matched")) {
            room.stage = 1;
            ShareView v;
            u64 buttons = 1, cards[8];
            if (!mod_room_view(&v) || !v.stage || !v.msg || mod_room_extras(cards, 8)) return 21;
            fprintf(stderr, "stage: %s\n", v.msg);
            mod_room_pad(0, &buttons);
            if (buttons != 1) return 22;
            if (!strcmp(line, "matched")) {
                if (v.stage_request || v.stage_status != SHARE_SAME) return 23;
            } else {
                buttons = 2048;
                mod_room_pad(0, &buttons);
                if (buttons || !v.stage_request) return 24;
                mod_room_pad(0, &buttons);
                if (same(room.want, empty_hash)) return 25;
            }
        } else if (!strcmp(line, "request")) {
            u64 cards[8] = {0}, buttons = 1;
            int pads[8] = {0,-1,-1,-1,-1,-1,-1,-1};
            if (mod_room_extras(cards, 8) != 1) return 10;
            ShareTile tile = {cards[0], 0, 0};
            mod_room_grid(&tile, 1, 144, 82);
            mod_room_cards(cards, pads);
            mod_room_pad(0, &buttons);
            if (buttons || same(room.want, empty_hash)) return 11;
        } else if (!strncmp(line, "pick ", 5)) {
            int i = atoi(line + 5);
            if (i < 0 || i >= nmods || !mods[i].nslots) return 3;
            Slot s = mods[i].slots[0];
            mod_share_picture(s.chara, s.kind, s.slot);
            u64 cards[8] = {mods[i].item.ui}, buttons = 0;
            int pads[8] = {0,-1,-1,-1,-1,-1,-1,-1};
            mod_room_cards(cards, pads);
            mod_room_pad(0, &buttons);
            buttons = 2;   /* (takes an earlier pick back) */
            mod_room_pad(0, &buttons);
            buttons = 1;
            mod_room_pad(0, &buttons);
            if (buttons) return 5;  /* no native lock-in until all peers acknowledge */
            u32 first = room.serial;
            buttons = 0;
            mod_room_pad(0, &buttons);
            buttons = 1;
            mod_room_pad(0, &buttons);
            if (buttons || room.serial != first) return 7;
            picks_look();
            if (picked != &mods[i]) return 4;
        } else if (!strcmp(line, "tick")) {
            if (InterlockedExchange(&list_again, 0)) {
                read_mods();
                /* Reproduce the background reindex before the next peer announcement. */
                if (plugins) for (int j = 0; j < nmods; j++)
                    if (is_plugin_name(mods[j].item.name) && !prepare(mods + j)) return 13;
            }
            if (get.state == G_WAIT) {
                get.asked_at = 0;
                if (GetFileAttributesA("repeat-request") != INVALID_FILE_ATTRIBUTES) room.want = get.pick.req.hash;
            }
            extras_tick();
            ack_matching_picks(game_fight_on());
            preview_tick();
            if (plugins) plugin_diff_tick();
            if (!ldn_fight_on()) taker_tick();
            owner_tick();
            /* Drive the worker to completion before the next virtual network tick. */
            for (int i = 0; i < ZIPS; i++) while (zips[i].state == Z_MAKING) Sleep(5);
            serve_tick();
        } else if (!strcmp(line, "leave")) {
            room_gone = 1;
            leave_room();
        } else if (!strcmp(line, "rejoin")) {
            /* Simulate re-entering a new Local Wireless room while the lobby's T_PEERS
             * has not refreshed yet (net_room_members only returns me; ldn_room_peers has peer). */
            room_gone = 0;
            relay_peers_empty = 1;
            if (!room_members()) return 14;
        } else if (!strcmp(line, "check_extras")) {
            u64 ui[8] = {0};
            if (mod_room_extras(ui, 8) != 1) return 15;
            /* Empty grid before extras arrive must keep extras_changed armed! */
            ShareTile empty = {0x123456789ull, 0, 0};
            extras[0].named_at = now();
            mod_room_grid(&empty, 1, 144, 82);
            if (!extras_changed) return 16;
        } else if (!strcmp(line, "due")) {
            /* The screen opens anew once, when all their fighters are known; never for one that does not fit on it. */
            ShareTile other = {0x123456789ull, 0, 0};
            extras[0].named_at = now();
            mod_room_grid(&other, 1, 144, 82);
            members[0].comparing = 1;
            if (extras_due(now() + 5000) || !extras_due(now() + 31000)) return 40;
            members[0].comparing = 0;
            if (extras_due(now()) || !extras_due(now() + 5000)) return 41;
            extras[0].named_at = now() - 1000;
            mod_room_grid(&other, 1, 144, 82);
            if (extras_changed || extras_due(now() + 99000)) return 42;
        } else if (!strcmp(line, "tiles")) {
            u64 ui[8] = {0};
            if (mod_room_extras(ui, 8) != 1) return 43;
            ShareTile tile = {ui[0], 0, 0};
            mod_room_grid(&tile, 1, 144, 82);
        } else if (!strcmp(line, "art") || !strcmp(line, "no art")) {
            /* The whole chara_1 of a fighter under the hand that is not here. It was a picture of another format there
             * (tests/test_mod_share.py picture()): what came is the game's own, and looks the same. */
            u64 ui[8] = {0};
            static u8 got[ART_ALL], linear[ART_BYTES], rgba[ART_SIZE * ART_SIZE * 4];
            int pads[8] = {0,-1,-1,-1,-1,-1,-1,-1};
            ShareView v;
            if (mod_room_extras(ui, 8) != 1) return 70;
            ShareTile tile = {ui[0], 0, 0};
            mod_room_grid(&tile, 1, 144, 82);
            u64 cards[8] = {ui[0]}, none[8] = {0};
            mod_room_cards(cards, pads);
            if (!mod_room_view(&v) || v.card[0].preview != 1) return 71;   /* (the game took no picture: drawn over the card) */
            if (!strcmp(line, "no art")) { if (mod_room_art(ui[0], got)) return 72; puts("."); fflush(stdout); continue; }
            if (!mod_room_art(ui[0], got) || mod_room_art(0x123456789ull, NULL)) return 73;
            mod_room_cards(cards, pads);
            if (!mod_room_view(&v) || v.card[0].preview != 2 || strcmp(v.card[0].name, "Its Name") || !mod_room_on_card(ui[0])) return 74;
            mod_room_cards(none, pads);
            if (!mod_room_view(&v) || v.card[0].preview || mod_room_on_card(ui[0])) return 75;
            tex_bl_to_linear(linear, got, ART_ROW, ART_ROWS, 1, ART_GOBS, 0);
            if (tex_decode_rgba8(0x4d, linear, ART_SIZE, ART_SIZE, rgba)) return 76;
            int worst = 0;
            for (int y = 0; y < ART_SIZE; y++) for (int x = 0; x < ART_SIZE; x++) {
                const u8 *p = rgba + (y * ART_SIZE + x) * 4;
                int want[4] = {x / 2, y / 2, 128, x < 128 ? 0 : 255};
                for (int k = want[3] ? 0 : 3; k < 4; k++) if (abs(p[k] - want[k]) > worst) worst = abs(p[k] - want[k]);
            }
            fprintf(stderr, "art: at most %d off, colours as %d\n", worst, got[ART_SRGB]);
            if (worst > 4) return 77;
        } else if (!strcmp(line, "ghosts")) {
            /* They left: their tile on the open screen looks as before, and A on it does nothing. */
            u64 ui[8] = {0}, cards[8] = {room.tiles[0].ui}, buttons = 1;
            int pads[8] = {0,-1,-1,-1,-1,-1,-1,-1};
            ShareView v;
            mod_room_cards(cards, pads);
            if (room.live || !mod_room_visible() || !mod_room_view(&v) || v.nextra != 1 || strcmp(v.extra[0].name, "Its Name")) return 44;
            if (!v.msg || !strstr(v.msg, "left the room") || mod_room_extras(ui, 8)) return 45;
            mod_room_pad(0, &buttons);
            if (buttons || !same(room.want, empty_hash)) return 46;
        } else if (!strcmp(line, "back")) {   /* (the same player again: the same tile, and no new screen) */
            if (nextras != 1 || extras[0].gone || !extras[0].named || extras_changed || extras_due(now() + 99000)) return 47;
        } else if (!strcmp(line, "closed")) {
            ShareTile other = {0x123456789ull, 0, 0};
            mod_room_grid(&other, 1, 144, 82);
            if (nextras || mod_room_visible()) return 48;
        } else if (!strcmp(line, "fresh")) {   /* (another game that was handed the session copies knows only what is on the disk) */
            installed = (Pick){0};
            InterlockedExchange(&nmods, 0);
            read_mods();
            if (nmods < 1 || !mods[0].borrowed || !mods[0].item.size) return 49;
        } else {
            u8 buf[1500];
            size_t n = strlen(line) / 2;
            for (size_t i = 0; i < n; i++) {
                char b[] = {line[2*i], line[2*i+1], 0};
                buf[i] = (u8)strtoul(b, NULL, 16);
            }
            message(3 - me, buf, (u32)n);
            continue;
        }
        puts(".");
        fflush(stdout);
    }
    return 0;
}
