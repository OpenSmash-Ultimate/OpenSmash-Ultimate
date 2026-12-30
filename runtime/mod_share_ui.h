/* Private Local Wireless only. The game thread supplies the actual select cards
 * and grid; the sharing thread owns files, prompts and network sends; the
 * present thread draws a copy of what they say (mod_share_draw.h). */
#pragma once
#ifdef _WIN32
typedef struct ShareTile { u64 ui; float x, y; } ShareTile;
/* a player's hand on the screen (the tiles' measure): what is drawn over the game's picture goes under it */
typedef struct ShareHand { float x, y; int there, pad, pose; } ShareHand;
enum { SHARE_SAME, SHARE_CHECKING, SHARE_MISSING, SHARE_DIFFERENT };
enum { SHARE_FACE_W = 240, SHARE_FACE_H = 128, SHARE_EXTRAS = 32 };
typedef struct ShareView {
    float dx, dy;                                     /* the tiles' size and their marks (the game's 1920x1080, middle 0, up +) */
    int ntiles;
    struct { float x, y; int status; } tile[256];
    int nextra;                                       /* the others' fighters that are not here: their tiles at the end */
    struct { float x, y; u64 ui; char name[64]; } extra[SHARE_EXTRAS];
    ShareHand hand[8];
    struct { int status, preview; char name[64]; } card[4];   /* preview: draw the other player's fighter there */
    unsigned faces;                                   /* changes with the previews' pictures */
    const char *msg;
} ShareView;
int mod_room_enabled(void);
void mod_room_grid(const ShareTile *tiles, unsigned count, float dx, float dy);
unsigned mod_room_extras(u64 *ui, unsigned most);
void mod_room_hands(const ShareHand hands[8]);
void mod_room_cards(const u64 ui[8], const int pads[8]);
void mod_room_pad(u32 id, u64 *buttons);
int mod_room_visible(void);
int mod_room_view(ShareView *v);
/* The preview's picture on a player's card, RGBA with alpha; 0: not here yet. */
int mod_room_face(int seat, unsigned char *rgba);
int mod_room_extra_face(u64 ui, unsigned char *rgba);
#endif
