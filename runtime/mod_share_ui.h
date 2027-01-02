/* Private Local Wireless only. The game thread supplies the actual select cards
 * and grid; the sharing thread owns files, prompts and network sends; the
 * layout and its materials use snapshots of that state. */
#pragma once
#ifdef _WIN32
typedef struct ShareTile { u64 ui; float x, y; } ShareTile;
/* Native cursor positions for hit testing. */
typedef struct ShareHand { float x, y; int there, pad; } ShareHand;
enum { SHARE_SAME, SHARE_CHECKING, SHARE_MISSING, SHARE_DIFFERENT };
enum { SHARE_FACE_W = 240, SHARE_FACE_H = 128, SHARE_EXTRAS = 64 };
typedef struct ShareView {
    float dx, dy;                                     /* the tiles' size and their marks (the game's 1920x1080, middle 0, up +) */
    int stage, stage_status, stage_request;
    char stage_name[100];
    int ntiles;
    struct { float x, y; int status; } tile[256];
    int nextra;                                       /* the others' fighters that are not here: their tiles at the end */
    struct { float x, y; u64 ui; int here; char name[64]; } extra[SHARE_EXTRAS];   /* here: it came since the screen opened */
    struct { int status, preview; char name[64]; } card[4];   /* preview: 1 draw the other player's fighter there, 2 only its name: the picture is in the card's own slot */
    unsigned faces;                                   /* changes with the previews' pictures */
    char hover[120];
    char note[200];                                   /* why a press did nothing: over everything else on the line */
    const char *msg;
} ShareView;
int mod_room_enabled(void);
void mod_room_grid(const ShareTile *tiles, unsigned count, float dx, float dy);
/* The fighter whose tile framing (its ui_layout_db row's chara_7 values) is wanted, or 0; and the game thread's answer. */
u64 mod_room_framing_wanted(void);
void mod_room_framing(u64 ui, float x, float y, float scale);
unsigned mod_room_extras(u64 *ui, unsigned most);
void mod_room_hands(const ShareHand hands[8]);
void mod_room_cards(const u64 ui[8], const int pads[8]);
void mod_room_popup(int open);
void mod_room_pad(u32 id, u64 *buttons);
int mod_room_visible(void);
int mod_room_view(ShareView *v);
/* The preview's picture on a player's card, RGBA with alpha; 0: not here yet. */
int mod_room_face(int seat, unsigned char *rgba);
int mod_room_extra_face(u64 ui, unsigned char *rgba);
/* The whole chara_1 of another player's fighter that is not here (262144 bytes, mod_share_art.h): which it is, 0 when it is not. */
int mod_room_art_wanted(void);
unsigned mod_room_art(u64 ui, unsigned char *out);
int mod_room_on_card(u64 ui);
#endif
