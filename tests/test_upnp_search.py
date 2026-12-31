"""runtime/linux/upnp.c's search for the router (Linux and macOS), its functions as they are there, with made-up answers and
a made-up clock: no network, any system. Another device that answers first - with an address that is not its own, or with no
WAN service - does not end the search: the router's answer after it is taken, and only at the router's own address. A router
that gives a name instead is taken when the name leads to it, and nowhere else."""
from pathlib import Path
import os
import re
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import cc  # noqa: E402

if os.name == 'nt':
    COMPILER = cc.CLANG if (os.path.exists(cc.CLANG) or shutil.which(cc.CLANG)) else None
else:
    COMPILER = shutil.which('clang') or shutil.which('cc')

SOURCE = r'''
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
typedef unsigned short u16;
/* the system's names, of our own here (so that no header of theirs is needed) */
struct my_in { uint32_t s_addr; };
struct my_sockaddr { int family; };
struct my_sockaddr_in { int sin_family; u16 sin_port; struct my_in sin_addr; };
struct my_pollfd { int fd; short events, revents; };
struct my_addrinfo { int ai_family, ai_socktype; struct my_sockaddr *ai_addr; struct my_addrinfo *ai_next; };
#define in_addr my_in
#define addrinfo my_addrinfo
#define getaddrinfo my_getaddrinfo
#define freeaddrinfo my_freeaddrinfo
#define inet_ntop my_ntop
#undef INET_ADDRSTRLEN
#define INET_ADDRSTRLEN 16
#undef SOCK_STREAM
#define SOCK_STREAM 1
#define sockaddr my_sockaddr
#define sockaddr_in my_sockaddr_in
#define pollfd my_pollfd
#define socklen_t my_socklen
#define ssize_t my_ssize
#define poll my_poll
#define socket my_socket
#define sendto my_sendto
#define recvfrom my_recvfrom
#define close my_close
#define htons my_same
#define ntohl my_same
#define inet_pton my_pton
#define strcasestr my_strcasestr
#define strncasecmp my_strncasecmp
#define now_ms my_now
#define http my_http
#undef errno
#define errno my_errno
#undef EINTR
#define EINTR 4
#undef POLLIN
#define POLLIN 1
#undef AF_INET
#define AF_INET 2
#undef SOCK_DGRAM
#define SOCK_DGRAM 2
#define REFUSED(where) ((void)0)
typedef unsigned my_socklen; typedef long long my_ssize;
static int my_errno;
static uint32_t my_same(uint32_t v) { return v; }
static int lower(int c) { return c >= 'A' && c <= 'Z' ? c + 32 : c; }
static int my_strncasecmp(const char *a, const char *b, size_t n) {
    for (size_t i = 0; i < n; i++) { int d = lower(a[i]) - lower(b[i]); if (d || !a[i]) return d; }
    return 0;
}
static char *my_strcasestr(const char *in, const char *what) {
    for (; *in; in++) if (!my_strncasecmp(in, what, strlen(what))) return (char *)in;
    return NULL;
}
static int my_pton(int family, const char *text, void *out) {
    unsigned a, b, c, d; char more;
    (void)family;
    if (sscanf(text, "%u.%u.%u.%u%c", &a, &b, &c, &d, &more) != 4 || (a | b | c | d) > 255) return 0;
    *(uint32_t *)out = a << 24 | b << 16 | c << 8 | d;
    return 1;
}
static const char *my_ntop(int family, const void *in, char *out, size_t n) {
    uint32_t v = *(const uint32_t *)in;
    (void)family;
    snprintf(out, n, "%u.%u.%u.%u", v >> 24, v >> 16 & 255, v >> 8 & 255, v & 255);
    return out;
}
/* The names there are: each with one address or two. */
static const char *const names[][3] = {{"router.lan", "8.8.8.8", "192.168.1.1"}, {"tv.lan", "192.168.1.60", NULL}, {"out.example", "8.8.8.8", NULL},
                                       {"named.lan", "192.168.1.62", NULL}};
static int lookups, open_lists;
static int my_getaddrinfo(const char *name, const char *port, const struct my_addrinfo *hints, struct my_addrinfo **res) {
    static struct my_sockaddr_in to[2]; static struct my_addrinfo list[2];
    (void)port; (void)hints; lookups++;
    for (size_t i = 0; i < sizeof names / sizeof *names; i++) {
        if (strcmp(names[i][0], name)) continue;
        int two = names[i][2] != NULL;
        for (int k = 0; k <= two; k++) { my_pton(2, names[i][1 + k], &to[k].sin_addr); list[k].ai_addr = (void *)&to[k]; list[k].ai_next = k < two ? &list[1] : NULL; }
        *res = list; open_lists++;
        return 0;
    }
    return 1;
}
static void my_freeaddrinfo(struct my_addrinfo *r) { (void)r; open_lists--; }

/* What the network answers: when, from whom, naming what; and what the devices' descriptions say. */
typedef struct { long long at; const char *from, *location; } Answer;
static const Answer *answers; static int n_answers, given, asked, open_sockets, http_calls;
static long long now; static char last_host[128];
static long long my_now(void) { return now; }
static int my_socket(int a, int b, int c) { (void)a; (void)b; (void)c; open_sockets++; return 3; }
static int my_close(int s) { (void)s; open_sockets--; return 0; }
static void timeouts(int s, int ms) { (void)s; (void)ms; }
static my_ssize my_sendto(int s, const void *m, size_t n, int f, const struct my_sockaddr *to, my_socklen tn) {
    (void)s; (void)m; (void)f; (void)to; (void)tn; asked++; return (my_ssize)n;
}
static int my_poll(struct my_pollfd *p, int n, int ms) {
    (void)p; (void)n;
    if (given < n_answers && answers[given].at <= now + ms) { if (answers[given].at > now) now = answers[given].at; return 1; }
    now += ms;
    return 0;
}
static my_ssize my_recvfrom(int s, void *buf, size_t cap, int f, struct my_sockaddr *from, my_socklen *fn) {
    (void)s; (void)f; (void)fn;
    const Answer *a = &answers[given++];
    my_pton(AF_INET, a->from, &((struct my_sockaddr_in *)(void *)from)->sin_addr);
    return a->location ? snprintf(buf, cap, "HTTP/1.1 200 OK\r\nST: x\r\nLocation: %s\r\nUSN: y\r\n\r\n", a->location) : snprintf(buf, cap, "HTTP/1.1 200 OK\r\n\r\n");
}
#define WAN(url) "<serviceType>urn:schemas-upnp-org:service:WANIPConnection:1</serviceType><controlURL>" url "</controlURL>"
static int my_http(const char *host, u16 port, const char *request, char *out, size_t cap) {
    http_calls++;
    (void)port; (void)request;
    snprintf(last_host, sizeof last_host, "%s", host);
    const char *text = !strcmp(host, "192.168.1.1") ? WAN("/ctl") : !strcmp(host, "192.168.1.60") ? "<deviceType>a television</deviceType>"
                     : !strcmp(host, "192.168.1.61") ? WAN("http://8.8.8.8/ctl") : !strcmp(host, "192.168.1.62") ? WAN("http://named.lan:81/c")
                     : !strcmp(host, "192.168.1.63") ? WAN("http://out.example/ctl") : !strcmp(host, "192.168.1.64") ? WAN("http://tv.lan/ctl") : NULL;
    if (!text) { now += 3000; return 0; }   /* (does not take the connection) */
    now += 20;
    snprintf(out, cap, "HTTP/1.1 200 OK\r\n\r\n%s", text);
    return 200;
}
static char control_host[128], control_path[512], service[128];
static u16 control_port;
/*FUNCTIONS*/
static int look(const Answer *a, int n) {
    answers = a; n_answers = n; given = asked = http_calls = lookups = 0; now = 1000; control_host[0] = control_path[0] = last_host[0] = 0;
    return discover();
}
static int router(void) { return !strcmp(control_host, "192.168.1.1") && control_port == 5000 && !strcmp(control_path, "/ctl"); }
#define N(a) (int)(sizeof(a) / sizeof *(a))
#define R {100, "192.168.1.1", "http://192.168.1.1:5000/d.xml"}
#define CHECK(x) do { if (!(x)) { printf("failed: %s\n", #x); return 1; } } while (0)
int main(void) {
    static const Answer alone[] = {R};
    CHECK(look(alone, 1) == 1 && router() && asked == 3 && now < 1500);
    /* a wrong address first: another device's, one outside, a name, no address at all */
    static const Answer wrong[] = {{10, "192.168.1.50", "http://192.168.1.1:80/x.xml"}, {20, "192.168.1.50", "http://8.8.8.8/x.xml"},
                                   {30, "192.168.1.50", "http://tv.local/x.xml"}, {40, "192.168.1.50", "ftp://192.168.1.50/"}, {50, "192.168.1.50", NULL}, R};
    CHECK(look(wrong, N(wrong)) == 1 && router() && http_calls == 1);
    /* the same address and page, named by another device first: the router's own answer still counts */
    static const Answer taken[] = {{10, "192.168.1.50", "http://192.168.1.1:5000/d.xml"}, R};
    CHECK(look(taken, N(taken)) == 1 && router() && http_calls == 1);
    /* at its own address, but no router; or one that sends the requests elsewhere */
    static const Answer others[] = {{10, "192.168.1.60", "http://192.168.1.60/x.xml"}, {20, "192.168.1.61", "http://192.168.1.61/x.xml"}, R};
    CHECK(look(others, N(others)) == 1 && router() && http_calls == 3);
    /* the router by its name (one of the name's addresses is its own): asked at its number from then on */
    static const Answer named[] = {{10, "192.168.1.1", "http://router.lan:5000/d.xml"}};
    CHECK(look(named, 1) == 1 && router() && lookups == 1 && !strcmp(last_host, "192.168.1.1"));
    static const Answer control[] = {{10, "192.168.1.62", "http://named.lan/d.xml"}};
    CHECK(look(control, 1) == 1 && !strcmp(control_host, "192.168.1.62") && control_port == 81 && !strcmp(control_path, "/c"));
    /* a name that leads elsewhere, in the answer or for the requests: another device, outside, nowhere. Asked for once */
    static const Answer astray[] = {{10, "192.168.1.50", "http://tv.lan/x.xml"}, {11, "192.168.1.50", "http://tv.lan/x.xml"}, {12, "192.168.1.50", "http://router.lan:5000/d.xml"},
                                    {13, "192.168.1.50", "http://out.example/x.xml"}, {14, "192.168.1.50", "http://nowhere/x.xml"}};
    CHECK(look(astray, N(astray)) == 0 && http_calls == 0 && lookups == 4);
    static const Answer sent[] = {{10, "192.168.1.63", "http://192.168.1.63/x.xml"}, {11, "192.168.1.64", "http://192.168.1.64/x.xml"}};
    CHECK(look(sent, N(sent)) == 0 && http_calls == 2);
    /* one that answers from outside, by a name that leads to it */
    static const Answer outside[] = {{10, "8.8.8.8", "http://out.example/x.xml"}};
    CHECK(look(outside, 1) == 0 && http_calls == 0 && lookups == 0);
    /* another device gives the router's own words first: the router still counts */
    static const Answer words[] = {{10, "192.168.1.50", "http://router.lan:5000/d.xml"}, {20, "192.168.1.1", "http://router.lan:5000/d.xml"}};
    CHECK(look(words, N(words)) == 1 && router() && http_calls == 1);
    /* one that takes no connection: the time to answer is over by then, but the router had answered */
    static const Answer dead[] = {{10, "192.168.1.70", "http://192.168.1.70/x.xml"}, R};
    CHECK(look(dead, N(dead)) == 1 && router());
    /* the same answer for each thing asked: read once */
    static const Answer thrice[] = {{10, "192.168.1.60", "http://192.168.1.60/x.xml"}, {11, "192.168.1.60", "http://192.168.1.60/x.xml"},
                                    {12, "192.168.1.60", "http://192.168.1.60/x.xml"}};
    CHECK(look(thrice, N(thrice)) == 0 && http_calls == 1 && now == 1000 + 2500);
    /* nobody; only wrong ones; too late; no end of them */
    CHECK(look(alone, 0) == 0 && now == 1000 + 2500);
    CHECK(look(wrong, N(wrong) - 1) == 0 && http_calls == 0 && now == 1000 + 2500);
    static const Answer late[] = {{1000 + 2600, "192.168.1.1", "http://192.168.1.1:5000/d.xml"}};
    CHECK(look(late, 1) == 0 && http_calls == 0);
    static Answer many[1000];
    for (int i = 0; i < 1000; i++) many[i] = (Answer){10, "192.168.1.50", "http://192.168.1.1/x.xml"};
    CHECK(look(many, 1000) == 0 && given == 64);
    CHECK(open_sockets == 0 && open_lists == 0);
    return 0;
}
'''


def function(name):
    text = (ROOT / 'runtime/linux/upnp.c').read_text(encoding='utf-8')
    return re.search(r'^static [^\n]*\b' + name + r'\([^\n]*\{\n.*?^}\n', text, re.M | re.S).group(0)


@unittest.skipUnless(COMPILER, 'needs a C compiler (clang-cl on Windows, clang or cc elsewhere)')
class UpnpSearch(unittest.TestCase):
    def test_the_router_is_found_after_others(self):
        code = SOURCE.replace('/*FUNCTIONS*/', ''.join(map(function, ('parse_url', 'element', 'is_lan_ipv4', 'is_device', 'wan_service', 'discover'))))
        with tempfile.TemporaryDirectory(prefix='upnp search ') as tmp:
            src, exe = os.path.join(tmp, 'search.c'), os.path.join(tmp, 'search.exe' if os.name == 'nt' else 'search')
            Path(src).write_text(code, encoding='utf-8')
            if os.name == 'nt':
                cmd = [COMPILER, *cc.LINK_FLAGS, *cc.BASE_CFLAGS, src, '/Fe' + exe, '/Fo' + exe + '.obj', '/link', *cc.LINK_OPTIONS]
            else:
                cmd = [COMPILER, '-O1', '-w', src, '-o', exe]
            r = subprocess.run(cmd, capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            r = subprocess.run([exe], capture_output=True, text=True, timeout=30)
            self.assertEqual((r.returncode, r.stdout), (0, ''))


if __name__ == '__main__':
    unittest.main()
