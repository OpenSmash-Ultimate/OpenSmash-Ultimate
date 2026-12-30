"""Python's downloads on a player's PC (the plugins, mods, HDR), through curl when Python refuses the server's certificate.

Windows keeps old certificates, some of them over, between a site's own and its root. Python takes the one it finds and says
"certificate has expired"; Windows, and curl.exe with it, finds the good one. Only the standard library is used."""
import errno
import http.client
import os
import re
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import msvc_deps  # noqa: E402  (cert_refused, curl: the compiler's download had them first)

CHECK_DATE = "Check your PC's date and time."   # (both are in locales/: the launcher says them in the player's language)
CHECK_NET = "Check your internet connection, then try again."
OVER = re.compile(r"SEC_E_CERT_EXPIRED|0x80090328|certificate (has expired|is not yet valid)")


class Refused(urllib.error.URLError):
    """Python refused the certificate and curl did not bring the file either: its words are for the player."""
    def __str__(self):
        return str(self.reason)


class CurlAnswer:
    """What curl brings, read as urllib.request.urlopen's answer is: status, headers, url (after redirects), read()."""
    def __init__(self, req, timeout):
        self.url, wait = req.full_url, str(max(1, int(timeout)))
        # (these alone: a program's command line can be read by others, so nothing secret ever goes there)
        said = [x for k, v in req.header_items() if k.lower() in ("user-agent", "accept", "range") for x in ("--header", f"{k}: {v}")]
        # (-q, first: no .curlrc of the player's, which could turn the check of the certificates off)
        self._p = subprocess.Popen([msvc_deps.curl(), "-q", "--silent", "--show-error", "--include", "--suppress-connect-headers", "--location",
                                    "--max-redirs", "10", "--globoff", "--proto", "=http,https", "--connect-timeout", wait,
                                    "--speed-limit", "1", "--speed-time", wait, *said, "--url", self.url],
                                   stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        try:
            while True:   # (the headers of each redirect, then the file's own)
                first = re.match(rb"HTTP/[\d.]+ (\d{3})(.*)", self._p.stdout.readline())
                if not first:
                    self._over()
                    raise Refused(f"{self._host()}: {CHECK_NET}")
                self.status, self.reason = int(first[1]), first[2].decode("latin-1").strip()
                self.headers = http.client.parse_headers(self._p.stdout)
                if 300 <= self.status < 400 and self.headers.get("Location"):
                    self.url = urllib.parse.urljoin(self.url, self.headers["Location"])
                elif self.status >= 200:
                    break
            if self.status >= 300:
                raise urllib.error.HTTPError(self.url, self.status, self.reason, self.headers, None)
        except BaseException:
            self.close()
            raise

    def _host(self):
        return urllib.parse.urlsplit(self.url).hostname or self.url

    def _over(self):
        """curl has ended: an error if it did not bring all of it"""
        said = " ".join(self._p.stderr.read().decode("utf-8", "replace").split())
        if self._p.wait():
            raise Refused(f"{self._host()}: {CHECK_DATE}" if OVER.search(said) else f"{self._host()} ({said[:120]}): {CHECK_NET}")

    def read(self, n=-1):
        n = -1 if n is None else n
        data = self._p.stdout.read(n)
        if (n < 0 or len(data) < n) and not self._p.stderr.closed:
            self._over()
        return data

    def close(self):
        if self._p.poll() is None:
            self._p.kill()
        self._p.stdout.close()
        self._p.stderr.close()
        self._p.wait()

    def __enter__(self):
        return self

    def __exit__(self, *a):
        self.close()


def open_url(req, timeout, context=None):
    """urllib.request.urlopen, and through curl when Python refuses the server's certificate: the certificate is checked by
    curl then (never not at all), and who asked still checks the file (SHA-256, MD5)."""
    try:
        return urllib.request.urlopen(req, timeout=timeout, **({"context": context} if context else {}))
    except OSError as e:
        req = req if isinstance(req, urllib.request.Request) else urllib.request.Request(req)
        if not msvc_deps.cert_refused(e) or req.data is not None or not msvc_deps.curl():
            raise
    return CurlAnswer(req, timeout)


def fetch(req, timeout, context, target, size=0, progress=None, tries=5):
    """req's file into `target`: (bytes there, bytes there should be). A server or a line that lets go in the middle (Python then
    reads "the end", with no error) is asked for the rest, as long as something more comes; `tries` times in a row with nothing
    new, and it is left as short as it is, or the error raised."""
    done, total, left = 0, size, tries
    with open(target, "wb") as out:
        while True:
            error, before = None, done
            try:
                if done:
                    req.add_header("Range", f"bytes={done}-")
                with open_url(req, timeout, context) as r:
                    if done and getattr(r, "status", 200) != 206:   # (it sends the whole again)
                        out.seek(0)
                        out.truncate()
                        done = 0
                    length = int(r.headers.get("Content-Length") or 0)
                    total = done + length if length else total
                    while chunk := r.read(1 << 18):
                        out.write(chunk)
                        done += len(chunk)
                        if progress:
                            progress(done, total)
            except urllib.error.HTTPError as e:
                if not done or e.code < 500 and e.code not in (408, 416, 429):
                    raise
                error = e
            except (OSError, http.client.HTTPException) as e:
                if isinstance(e, Refused) or out.closed or isinstance(e, OSError) and e.errno == errno.ENOSPC:
                    raise
                error = e
            if not error and done >= total:
                return done, total
            left = tries if done > before else left - 1
            if left <= 0:
                if error:
                    raise error
                return done, total
            time.sleep(min(8, 2 ** (tries - left)) if left < tries else 0.5)


def plain(e, what):
    """a failed download of what, in the player's words and not as Python writes it"""
    if isinstance(e, (Refused, urllib.error.HTTPError)) or not isinstance(e, (urllib.error.URLError, TimeoutError)):
        return str(e)
    return f"{what} ({getattr(e, 'reason', e)}): {CHECK_NET}"
