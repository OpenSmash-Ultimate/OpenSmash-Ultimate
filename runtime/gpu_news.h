/* The OpenSmash news in the game (gpu_news.c reads it, gpu_menu.c shows it): the posts the launcher wrote into
 * build/work/news/ after it fetched them (OpenSmash.Core/NewsExport.cs has the format), read from those files only:
 * the game asks no server. */
#pragma once

#define NEWS_MAX 20

/* A post's buttons: its own (the link or the launcher page), the posts before / after, Close. */
enum { NEWS_ACT, NEWS_BACK, NEWS_FWD, NEWS_CLOSE, NEWS_ITEMS };

typedef struct NewsPost {
    char id[72], title[256], subtitle[256], text[2400], button[96], url[320];   /* (UTF-8; url "" or a safe https link) */
    char page[16];   /* a page of the launcher the button opens instead of the link ("ranked"), or "" */
    const unsigned char *rgba;   /* the post's card (w x h RGBA, straight alpha: the whole window as the launcher drew it), or NULL */
    unsigned w, h, version;      /* (version: different for each card read) */
    unsigned view;               /* the card's own height in the picture; under it, each button as it looks chosen */
    float hit[NEWS_ITEMS][7];    /* where the card has each button: x, y, w, h, its slant (the top edge that much to the right), */
    unsigned hits;               /* and where it is chosen (x, y), in the picture's pixels; bit (1 << NEWS_ACT ...) set for each it has */
} NewsPost;

typedef struct News { int n; NewsPost post[NEWS_MAX]; } News;

/* The posts as they are now (read again when the launcher's file changed), never NULL. Reads files: not on the vsync
 * thread. What it returns stays valid for the rest of the game. */
const News *news_load(void);
/* The posts last read (NULL before the first news_load): for the vsync thread. */
const News *news_now(void);

/* config/notices_seen.txt, the launcher's (OpenSmash.Core/Notices.cs Seen / MarkSeen): a post shown once on its own. */
int news_seen(const char *id);
void news_mark_seen(const char *id);
/* config/news_read.txt (Notices.cs ReadFile): the posts the player opened on purpose (Y on the main menu here, NEWS in the
 * launcher; the start popup does not count). news_ask_read: from the vsync thread, written soon by the news thread. */
int news_read(const char *id);
void news_ask_read(const char *id);
/* (for the vsync thread, kept by the news thread once the start popup has been) 1 while a post is not read yet; 1 while
 * the game's main menu is up (Windows only: elsewhere 0). */
int news_unread(void);
int news_on_main_menu(void);
/* (the vsync thread) n's first post not read yet, -1 none or not known yet */
int news_first_unread(const News *n);

/* Once, at the game's first frames (gpu_menu.c menu_frame): starts the start popup's thread, which waits
 * until the main menu is first up, or SSBU_NEWS_AT seconds when set (SSBU_NEWS=0: never), reads the posts and picks the first one not seen yet. */
void news_start(void);
/* That post's number, once (then -1); -1 while none. */
int news_take_start(void);

/* 1 when the link may be opened: https, URL characters only (no blanks or quotes), not too long. */
int news_url_ok(const char *url);
/* Opens it in the browser; 1 when that was started. */
int news_open_url(const char *url);
/* Asks the launcher for one of its pages (a post's "page"): build/work/news/open_page.txt written, which a running
 * launcher looks for while the game runs (it comes up over the game on that page); with none running, OpenSmash.exe
 * next to build/ is started and reads it at its start. 1: a running launcher asked, 2: the launcher started, 0: neither. */
int news_open_page(const char *page);
