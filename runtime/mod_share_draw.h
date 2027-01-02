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
            if (alpha > 0) for (int k = 0; k < 3; k++) c[k] = (unsigned)(grey ? (c[k] * (255 - alpha) + sum[k]) / 255 : sum[k] / alpha);
        }
        if (grey)
        {
            unsigned l = (c[0] * 77 + c[1] * 150 + c[2] * 29) >> 8;
            for (int k = 0; k < 3; k++) c[k] = (c[k] + 3 * l) * 5 / 32;
        }
        if (grey) gb_dot((int)left + x, (int)top + y, OVL_RGBA(c[0], c[1], c[2], 255), 255);
        else if (a) {
            unsigned char *dst = gb.px + 4*((gb.w*((int)top+y))+(int)left+x);
            dst[0]=(u8)c[0]; dst[1]=(u8)c[1]; dst[2]=(u8)c[2]; dst[3]=(u8)a;
        }
    }
    /* Fighter names render through Smash's native txt1 panes (oss_tname00..63 on tiles, oss_name on player cards). */
    (void)title; (void)size; (void)s;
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
        int going = !v.note[0] && going_now(title, detail, sizeof title, &part);
        if (v.note[0]) { snprintf(line,sizeof line,"%s",v.note); part = -1; }
        else if (going) snprintf(line,sizeof line,"%s  %s",title,detail);
        else if (toast_now(toast, sizeof toast)) snprintf(line,sizeof line,"%s",toast);
        else if (v.msg) snprintf(line,sizeof line,"%s",v.msg);
        int badge = v.stage && v.msg && !going && !strcmp(line,v.msg);
        for (char *q=line; *q; q++) if (*q=='\n') *q=' ';
        char key[8192];
        int at = snprintf(key,sizeof key,"atlas %u",v.faces);
        for (int i=0; i<v.nextra; i++)
            at += snprintf(key+at,sizeof key-(size_t)at,"/%llx%c%s",v.extra[i].ui,v.extra[i].here ? '+' : ':',v.extra[i].name);
        for (int i=0; i<4; i++)
            at += snprintf(key+at,sizeof key-(size_t)at,"/%d:%s",v.card[i].preview,v.card[i].name);
        snprintf(key+at,sizeof key-(size_t)at,"/%s/%s/%d/%d/%d",line,v.stage_name,(int)(part*100),badge ? 1+v.stage_status : 0,v.stage_request);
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
                for (int i=0; i<4; i++) if (v.card[i].preview == 1)
                    share_card(mod_room_face(i,face) ? face : NULL,v.card[i].name,tile,0,i*452,544,449,245,46,1);
                for(int i=0;i<v.nextra;i++){
                    float x=(float)(i%12*160), y=(float)(i/12*90);
                    share_card(mod_room_extra_face(v.extra[i].ui,face)?face:NULL,v.extra[i].name,tile,1,x,y,160,90,21,1);
                    if (v.extra[i].here) continue;   /* (no mark of one to be asked for) */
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
                float w = v.stage ? 444 : 890;
                gb_fill(0,792,w,64,GB_BLACK);
                gb_fill(3,795,w-6,58,GB_PALE);
                if (going && part >= 0) gb_fill(3,845,(w-6)*fminf(part,1),8,GB_ORANGE);
                if (badge) {
                    unsigned color = v.stage_status == SHARE_DIFFERENT ? GB_ORANGE :
                        v.stage_request ? OVL_RGBA(67,221,255,255) :
                        v.stage_status == SHARE_SAME ? OVL_RGBA(112,237,121,255) : OVL_RGBA(255,205,69,255);
                    gb_fill(0,792,64,64,GB_BLACK);
                    gb_fill(4,796,56,56,color);
                    if (v.stage_request || v.stage_status == SHARE_MISSING) {
                        int dir = v.stage_request ? 1 : -1;
                        gb_fill(27,dir > 0 ? 806 : 821,10,20,GB_BLACK);
                        for (int k=0;k<14;k++) gb_fill(17+k,824+k*dir,30-2*k,2,GB_BLACK);
                        gb_fill(15,dir > 0 ? 839 : 804,34,4,GB_BLACK);
                    } else if (v.stage_status == SHARE_SAME) {
                        for (int k=0;k<12;k++) gb_fill(12+k,822+k,7,7,GB_BLACK);
                        for (int k=0;k<23;k++) gb_fill(23+k,833-k,7,7,GB_BLACK);
                    } else {
                        gb_fill(28,805,8,23,GB_BLACK);
                        gb_fill(28,834,8,8,GB_BLACK);
                    }
                    wchar_t name[100]=L"";
                    MultiByteToWideChar(CP_UTF8,0,v.stage_name,-1,name,100);
                    float width=gb_line(name,0,26,0,0,0,0,0,1);
                    gb_line(name,0,width>364?26*364/width:26,254,811,0,GB_BLACK,0,0);
                    width=gb_line(label,0,24,0,0,0,0,0,1);
                    gb_line(label,0,width>364?24*364/width:24,254,838,0,GB_BLACK,0,0);
                } else {
                    float width=gb_line(label,0,32,0,0,0,0,0,1), limit=w-36;
                    gb_line(label,0,width>limit?32*limit/width:32,w/2,going && part>=0?820:824,0,GB_BLACK,0,0);
                }
            }
        }
        atlas=gb;
        gb=saved;
    }
    if (atlas.px) share_sampled = GetTickCount64();
    *version=atlas.version;
    return atlas.px;
}
