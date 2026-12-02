#!/usr/bin/env python3
"""The private server for a Windows PC without Python: a zip with Python's embeddable package, private_server.py
and a "Start server" file to double-click.

  python tools/build_private_server.py [--python-zip <python-X.Y.Z-embed-amd64.zip>] [--out <zip>]

Without --python-zip the embeddable package is downloaded from python.org."""
import argparse
import hashlib
import os
import urllib.request
import zipfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
VERSION = "3.12.10"
URL = f"https://www.python.org/ftp/python/{VERSION}/python-{VERSION}-embed-amd64.zip"
SHA256 = "4acbed6dd1c744b0376e3b1cf57ce906f9dc9e95e68824584c8099a63025a3c3"   # of the file at URL
START = '@echo off\r\ncd /d "%~dp0"\r\npython\\python.exe private_server.py %*\r\npause\r\n'
READ_ME = ("Double-click \"Start server\". Friends join with the room code it shows: Host / Join, then Join.\r\n"
           "How it works: docs/MULTIPLAYER.md, \"A private server\".\r\n")


def main():
    options = argparse.ArgumentParser(description="Package the private server with Python.")
    options.add_argument("--python-zip", help="an embeddable package already downloaded")
    options.add_argument("--out", default=os.path.join(ROOT, "build", "private-server-windows.zip"))
    o = options.parse_args()
    source = o.python_zip
    if not source:
        source = os.path.join(os.path.dirname(os.path.abspath(o.out)), os.path.basename(URL))
        os.makedirs(os.path.dirname(source), exist_ok=True)
        urllib.request.urlretrieve(URL, source)
        with open(source, "rb") as f:
            if hashlib.sha256(f.read()).hexdigest() != SHA256:
                os.remove(source)
                raise SystemExit("the downloaded Python package is not the expected file")
    os.makedirs(os.path.dirname(os.path.abspath(o.out)), exist_ok=True)
    with zipfile.ZipFile(source) as python, zipfile.ZipFile(o.out, "w", zipfile.ZIP_DEFLATED) as out:
        for entry in python.infolist():
            if not entry.is_dir():
                out.writestr("private-server/python/" + entry.filename, python.read(entry))
        out.write(os.path.join(ROOT, "tools", "private_server.py"), "private-server/private_server.py")
        out.writestr("private-server/Start server.bat", START)
        out.writestr("private-server/Read me.txt", READ_ME)
    print("wrote", o.out)


if __name__ == "__main__":
    main()
