"""The certificates Python checks a download's server against, on a Mac whose Python has none of its own.

Some Pythons do not read macOS's list (python.org's until its "Install Certificates" is run). The installer gave them
macOS's own for its run; the plugins' and mods' downloads later, started by the launcher, did not have it and stopped
with CERTIFICATE_VERIFY_FAILED. use_system() is for all of them; on Windows and Linux it does nothing."""
import os
import ssl
import subprocess
import sys

ROOTS = "/System/Library/Keychains/SystemRootCertificates.keychain"
PEM = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "deps", "macos-root-certificates.pem")


def missing():
    """This Python has no list of trusted certificates."""
    paths = ssl.get_default_verify_paths()
    return not (os.environ.get("SSL_CERT_FILE") or (paths.cafile and os.path.isfile(paths.cafile)) or (
        paths.capath and os.path.isdir(paths.capath) and os.listdir(paths.capath)))


def use_system(pem=PEM):
    """macOS's certificates for this program and those it starts (SSL_CERT_FILE), when its Python has none; read from
    macOS each time, so a certificate macOS no longer trusts goes, or the last list written when it gives none."""
    if sys.platform != "darwin" or not missing():
        return
    try:
        r = subprocess.run(["security", "find-certificate", "-a", "-p", ROOTS], capture_output=True, text=True)
        if r.returncode == 0 and "BEGIN CERTIFICATE" in r.stdout:
            os.makedirs(os.path.dirname(pem), exist_ok=True)
            partial = f"{pem}.{os.getpid()}.partial"
            with open(partial, "w", encoding="utf-8") as f:
                f.write(r.stdout)
            os.replace(partial, pem)
    except OSError as e:
        print(f"macOS's certificates could not be read: {e}", flush=True)
    if os.path.isfile(pem):
        os.environ["SSL_CERT_FILE"] = pem
