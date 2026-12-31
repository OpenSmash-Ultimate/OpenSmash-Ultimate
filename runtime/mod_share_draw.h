/* Native CSS texture content. Placement, clipping, animation and draw order
 * belong to the game layout generated in tools/css_layout.py. */
#pragma once

/* a fighter's picture on its ground, the name as the game writes it. grey: a tile's, of a fighter that is not here */
static void share_card(const unsigned char *face, const char *title, const unsigned char ground[3], int grey, float left, float top, float w, float h, float size, float s)
{
    int W = (int)w, H = (int)h;
    float kx = SHARE_FACE_W / w, ky = SHARE_FACE_H / h;
    float ax = (SHARE_FACE_W - w * kx) / 2, ay = grey ? 0 : (SHARE_FACE_H - h * ky) / 2;
    for (int y = 0; y < H; y++) for (int x = 0; x < W; x++)
    {
        unsigned c[3], a = 0;
        int light = x - y > W / 3 ? 60 : 0;
        for (int k = 0; k < 3; k++) { int t = ground[k] + (grey ? 0 : light) + 30 * x / W; c[k] = (unsigned)(t > 255 ? 255 : t); }
        if (face)
        {
            float fx = ax + ((float)x + 0.5f) * kx - 0.5f, fy = ay + ((float)y + 0.5f) * ky - 0.5f;
            int x0 = fx < 0 ? 0 : (int)fx, y0 = fy < 0 ? 0 : (int)fy;
            if (x0 > SHARE_FACE_W - 2) x0 = SHARE_FACE_W - 2;
            if (y0 > SHARE_FACE_H - 2) y0 = SHARE_FACE_H - 2;
            float u = fx - (float)x0, t = fy - (float)y0, sum[3] = {0}, alpha = 0;
            u = u < 0 ? 0 : u > 1 ? 1 : u; t = t < 0 ? 0 : t > 1 ? 1 : t;
            for (int k = 0; k < 4; k++)
            {
                const unsigned char *p = face + ((y0 + k / 2) * SHARE_FACE_W + x0 + k % 2) * 4;
                float part = (k % 2 ? u : 1 - u) * (k / 2 ? t : 1 - t) * p[3];
                alpha += part;
                for (int j = 0; j < 3; j++) sum[j] += part * p[j];
            }
            a = (unsigned)(alpha + 0.5f);
            if (alpha > 0) for (int k = 0; k < 3; k++) c[k] = (unsigned)((c[k] * (255 - alpha) + sum[k]) / 255);
        }
        if (grey)
        {
            unsigned l = (c[0] * 77 + c[1] * 150 + c[2] * 29) >> 8;
            for (int k = 0; k < 3; k++) c[k] = (c[k] + 3 * l) * 5 / 32;
        }
        gb_dot((int)left + x, (int)top + y, OVL_RGBA(c[0], c[1], c[2], 255), 255);
    }
    wchar_t name[64] = L"";
    MultiByteToWideChar(CP_UTF8, 0, title, -1, name, 64);
    if (grey) CharUpperW(name);
    float wide = gb_line(name, 1, size, 0, 0, 0, 0, 0, 1), most = w - (grey ? 6 : 44) * s;
    if (wide > most) { size *= most / wide; wide = most; }
    if (grey) gb_line(name, 1, size, left + w / 2, top + h - size * 0.62f, 0, OVL_RGBA(225, 225, 225, 255), (int)(2 * s + 0.5f), 0);
    else gb_line(name, 1, size, left + w - 22 * s - wide, top + h - 32 * s, 1, OVL_RGBA(255, 255, 255, 255), (int)(4 * s + 0.5f), 0);
}

/* A custom layout may omit these materials. Keep normal system prompts
 * available until the renderer has actually sampled the native texture. */
static ULONGLONG share_sampled;
static int share_native_active(void) {
    return share_sampled && GetTickCount64() - share_sampled < 450 && mod_room_visible();
}

/* The CSS materials sample this atlas in the game's own draw pass. */
const unsigned char *menu_share_atlas(u64 frame, u64 *version) {
    static GamePicture atlas;
    static u64 seen = ~0ull;
    if (frame != seen) {
        seen = frame;
        ShareView v;
        mod_room_view(&v);
        char title[200], detail[200], toast[480], line[460] = "";
        float part = -1;
        int going = going_now(title, detail, sizeof title, &part);
        if (going) snprintf(line,sizeof line,"%s  %s",title,detail);
        else if (toast_now(toast, sizeof toast)) snprintf(line,sizeof line,"%s",toast);
        else if (v.msg) snprintf(line,sizeof line,"%s",v.msg);
        for (char *q=line; *q; q++) if (*q=='\n') *q=' ';
        char key[8192];
        int at = snprintf(key,sizeof key,"atlas %u",v.faces);
        for (int i=0; i<v.nextra; i++)
            at += snprintf(key+at,sizeof key-(size_t)at,"/%llx:%s",v.extra[i].ui,v.extra[i].name);
        snprintf(key+at,sizeof key-(size_t)at,"/%s/%d",line,(int)(part*100));
        static char portraits[6400];
        int fresh = !atlas.px || strncmp(portraits,key,(size_t)at) || portraits[at];
        GamePicture saved = gb;
        gb = atlas;
        if (gb_begin(key,2048,1728)>0) {
            static const unsigned char tile[3]={90,100,130};
            unsigned char face[SHARE_FACE_W*SHARE_FACE_H*4];
            size_t offset = fresh ? 0 : 792;
            memset(gb.px + offset*gb.w*4,0,(gb.h-offset)*gb.w*4);
            if (fresh) {
                memcpy(portraits,key,(size_t)at);
                portraits[at]=0;
                for(int i=0;i<v.nextra;i++){
                    float x=(float)(i%12*160), y=(float)(i/12*90);
                    share_card(mod_room_extra_face(v.extra[i].ui,face)?face:NULL,v.extra[i].name,tile,1,x,y,160,90,21,1);
                    unsigned ink=OVL_RGBA(20,22,31,255);
                    gb_fill(x+131,y+3,26,26,ink);
                    gb_fill(x+133,y+5,22,22,OVL_RGBA(67,221,255,255));
                    gb_fill(x+142,y+8,4,8,ink);
                    for(int k=0;k<5;k++) gb_fill(x+137+k,y+14+k,14-2*k,2,ink);
                    gb_fill(x+137,y+21,14,2,ink);
                }
            }
            if (*line) {
                wchar_t label[460]=L"";
                MultiByteToWideChar(CP_UTF8,0,line,-1,label,460);
                gb_fill(0,792,890,64,GB_BLACK);
                gb_fill(3,795,884,58,GB_PALE);
                if (going && part >= 0) gb_fill(3,845,884*fminf(part,1),8,GB_ORANGE);
                float width=gb_line(label,0,32,0,0,0,0,0,1);
                gb_line(label,0,width>854?32*854/width:32,445,going && part>=0?820:824,0,GB_BLACK,0,0);
            }
        }
        atlas=gb;
        gb=saved;
    }
    if (atlas.px) share_sampled = GetTickCount64();
    *version=atlas.version;
    return atlas.px;
}

/* Draw missing-fighter Chara 1 previews directly over the placeholder Mario area of each
 * player card so they sit above the player-card layout and align cleanly to all 4 slots. */
static void share_cards_draw(float w, float h) {
    if (!mod_room_visible() || game_fight_on()) return;
    ShareView v;
    if (!mod_room_view(&v)) return;
    static GamePicture cards[4];
    static const unsigned char colors[4][3] = {{186, 34, 62}, {30, 98, 200}, {206, 148, 16}, {28, 140, 84}};
    float sx = w / 1920.0f, sy = h / 1080.0f;
    for (int i = 0; i < 4; i++) {
        if (!v.card[i].preview) continue;
        char key[256];
        snprintf(key, sizeof key, "card%d:%u:%s", i, v.faces, v.card[i].name);
        GamePicture saved = gb;
        gb = cards[i];
        int made = gb_begin(key, 414, 230);
        if (made > 0) {
            unsigned char face[SHARE_FACE_W * SHARE_FACE_H * 4];
            share_card(mod_room_face(i, face) ? face : NULL, v.card[i].name, colors[i], 0, 0, 0, 414, 230, 40, 1);
            gb_fill(0, 0, 414, 4, GB_BLACK);
            gb_fill(0, 226, 414, 4, GB_BLACK);
            gb_fill(0, 0, 4, 230, GB_BLACK);
            gb_fill(410, 0, 4, 230, GB_BLACK);
            gb.version = 0x47430001u + (unsigned)i * 0x10000u + (gb.version & 0xFFFFu);
        }
        cards[i] = gb;
        gb = saved;
        if (cards[i].px) {
            float dx = (52.0f + 434.0f * (float)i) * sx, dy = 688.0f * sy, dw = 414.0f * sx, dh = 230.0f * sy;
            ovl_image_tint(cards[i].px, cards[i].w, cards[i].h, cards[i].version,
                           0, 0, (float)cards[i].w, (float)cards[i].h, dx, dy, dw, dh, 0xFFFFFFFFu, 1);
        }
    }
}
