/* runtime/net_friends_core.c: the friends server's answers, whole, odd and broken, and when to ask again
 * (tests/test_friends_core.py compiles and runs it). Made-up names only. */
#include <stdio.h>
#include <string.h>
#include "../runtime/net_friends_core.h"
static int bad;
#define OK(x) do { if (!(x)) { printf("line %d: %s\n", __LINE__, #x); bad++; } } while (0)
static Friends f;
int main(void) {
    int next = 0;
    const char *whole = "{\"me\":\"Ann#0001\",\"extra\":{\"a\":[1,2.5e3,true,null,{\"b\":\"]}\"}]},\"friends\":["
        "{\"id\":\"1\",\"name\":\"zed#0001\",\"state\":\"offline\"},{\"id\":\"2\",\"name\":\"Bob#0002\",\"state\":\"arena\",\"arena\":\"ABC12\",\"region\":\"eu\"},"
        "{\"id\":\"3\",\"name\":\"amy#0003\",\"state\":\"match\",\"new\":7},{\"id\":\"4\",\"name\":\"Cy#0004\",\"state\":\"moon\"},{\"name\":\"no id\"}],"
        "\"requests\":[{\"id\":\"9\",\"name\":\"Q\\\"\\u00e9\\n#0009\"}],\"blocked\":[],\"sent\":[],"
        "\"invites\":[{\"id\":\"i1\",\"from\":\"2\",\"name\":\"Bob#0002\",\"arena\":\"ABC12\",\"region\":\"eu\",\"left\":90},{\"id\":\"i2\",\"from\":\"2\",\"name\":\"Bob#0002\"}],"
        "\"note\":\"hi\",\"note_id\":4,\"rev\":\"r7\",\"next\":45}";
    OK(friends_parse(whole, &f, &next) == FRIENDS_LIST);
    OK(!strcmp(f.me, "Ann#0001") && f.nfriends == 4 && f.nrequests == 1 && !f.nblocked && f.note_id == 4 && !strcmp(f.note, "hi") && !strcmp(f.rev, "r7") && next == 45);
    OK(!strcmp(f.friends[0].id, "3") && !strcmp(f.friends[1].id, "2") && !strcmp(f.friends[2].id, "4") && !strcmp(f.friends[3].id, "1"));
    OK(f.friends[0].state == FRIEND_MATCH && f.friends[1].state == FRIEND_ARENA && !strcmp(f.friends[1].region, "eu") && f.friends[2].state == FRIEND_OFFLINE);
    OK(friends_online(&f) == 2);
    OK(!strcmp(f.requests[0].name, "Q\"\xc3\xa9 #0009"));
    OK(f.ninvites == 1 && f.invites[0].left == 90 && !strcmp(f.invites[0].from, "2") && !strcmp(f.friends[1].arena, "ABC12"));
    Friends keep = f;
    static const char *const BROKEN[] = {"", "x", "[]", "{", "{}", "{\"friends\":", "{\"friends\":[", "{\"friends\":[{]}", "{\"friends\":[]} x", "{\"friends\":7}", "{\"friends\":[\"a\"]}", "<html>", "{\"friends\":[{\"id\":\"1\",\"name\":\"\\"};
    for (unsigned i = 0; i < sizeof BROKEN / sizeof *BROKEN; i++) { if (friends_parse(BROKEN[i], &f, &next)) { printf("taken: %s\n", BROKEN[i]); bad++; } }
    OK(!memcmp(&keep, &f, sizeof f));                    /* (a broken answer changes nothing) */
    OK(friends_parse("{\"rev\":\"r7\",\"same\":true,\"next\":60}", &f, &next) == FRIENDS_SAME && next == 60 && !memcmp(&keep, &f, sizeof f));
    OK(!friends_parse("{\"rev\":\"r7\",\"same\":false}", &f, &next) && next == 60);
    OK(friends_parse("{\"friends\":[]}", &f, &next) == FRIENDS_LIST && next == FRIENDS_NEXT && !f.nfriends && !f.rev[0]);
    OK(friends_parse("{\"friends\":[],\"next\":1}", &f, &next) && next == 2 && friends_parse("{\"friends\":[],\"next\":9999}", &f, &next) && next == 300);
    OK(friends_parse("{\"friends\":[{\"id\":\"1\",\"name\":\"Di#0001\",\"state\":\"busy\"}]}", &f, NULL) && f.friends[0].state == FRIEND_BUSY && friends_online(&f) == 1);
    /* the wait: the server's number; after failures twice as long each time, with a random part, never over 5 minutes */
    OK(friends_wait(30, 0, 12345) == 30000 && friends_wait(0, 0, 0) == 2000 && friends_wait(1000, 0, 0) == 300000);
    OK(friends_wait(30, 1, 0) == 30000 && friends_wait(30, 2, 0) == 60000 && friends_wait(30, 3, 0) == 120000 && friends_wait(30, 4, 0) == 200000);
    for (unsigned r = 0; r < 400000; r += 977) { unsigned w = friends_wait(30, 1 + (int)(r % 50), r); OK(w >= 30000 && w < 300000); }
    char part[1200];
    for (size_t n = 0; n < strlen(whole); n++) { memcpy(part, whole, n); part[n] = 0; OK(!friends_parse(part, &f, &next)); }   /* (cut anywhere) */
    static char big[60000];                              /* more friends than fit, and names longer than theirs */
    int k = snprintf(big, sizeof big, "{\"friends\":[");
    for (int i = 0; i < 300; i++) k += snprintf(big + k, sizeof big - (size_t)k, "%s{\"id\":\"%d\",\"name\":\"%s%d\",\"state\":\"menus\"}", i ? "," : "", i, "abcdefghijklmnopqrstuvwxyzabcdefghi\xc3\xa9\xc3\xa9\xc3\xa9", i);
    snprintf(big + k, sizeof big - (size_t)k, "]}");
    OK(friends_parse(big, &f, NULL) && f.nfriends == FRIENDS_MAX && strlen(f.friends[0].name) < sizeof f.friends[0].name);
    { const unsigned char *e = (const unsigned char *)f.friends[0].name + strlen(f.friends[0].name) - 1; OK(*e < 0x80 || (*e == 0xa9 && e[-1] == 0xc3)); }
    memset(big, '[', 5000); big[5000] = 0;
    OK(!friends_parse(big, &f, &next));
    { static char deep[6000]; strcpy(deep, "{\"x\":"); memset(deep + 5, '[', 5000); deep[5005] = 0; OK(!friends_parse(deep, &f, &next)); }
    char q[20];
    friends_quote("a\"b\\c\n", q, sizeof q); OK(!strcmp(q, "a\\\"b\\\\c\\u000a"));
    friends_quote("aaaaaaaaaaaaaaaaaaaaaaaaaaaa", q, sizeof q); OK(strlen(q) == 19);
    OK(friends_name_ok("Kestrel#0412") && friends_name_ok("a#b#0412") && !friends_name_ok("#0412") && !friends_name_ok("Kestrel") && !friends_name_ok("Kestrel#041") && !friends_name_ok("Kestrel#04x2") && !friends_name_ok("Kestrel#04123"));
    printf(bad ? "%d failed\n" : "ok\n", bad);
    return bad != 0;
}
