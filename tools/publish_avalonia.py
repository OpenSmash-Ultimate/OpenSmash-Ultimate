#!/usr/bin/env python3
"""Publish the shared OpenSmash launcher.

Requires the .NET 8 SDK. Example: python tools/publish_avalonia.py --rid win-x64
Output: dist/launcher/<rid> (self-contained; users do not need .NET).
"""
import argparse
import json
import os
import pathlib
import plistlib
import shutil
import subprocess
import sys
import tarfile
import tempfile
import re
import platform
import struct

ROOT = pathlib.Path(__file__).resolve().parent.parent
RIDS = ("win-x64", "linux-x64", "osx-arm64", "osx-x64")



# (.icns name, pixels) of the macOS app's icon, each an exact PNG picture of media/opensmash.ico
ICONSET = (("icon_16x16", 16), ("icon_16x16@2x", 32), ("icon_32x32", 32), ("icon_32x32@2x", 64),
           ("icon_128x128", 128), ("icon_128x128@2x", 256), ("icon_256x256", 256))


def mac_icon(resources):
    """Contents/Resources/OpenSmash.icns from media/opensmash.ico's PNG pictures (iconutil, on a Mac only);
    False without iconutil or a picture: the app then has the system's icon (#542)."""
    iconutil = shutil.which("iconutil")
    if not iconutil:
        return False
    data = (ROOT / "media" / "opensmash.ico").read_bytes()
    pictures = {}
    for i in range(struct.unpack_from("<H", data, 4)[0]):
        w, h, _c, _r, _planes, _bpp, length, offset = struct.unpack_from("<BBBBHHII", data, 6 + 16 * i)
        png = data[offset:offset + length]
        if (w or 256) == (h or 256) and png.startswith(b"\x89PNG\r\n\x1a\n"):
            pictures[w or 256] = png
    if any(px not in pictures for _name, px in ICONSET):
        return False
    with tempfile.TemporaryDirectory(prefix="opensmash-icon-") as temporary:
        iconset = pathlib.Path(temporary) / "OpenSmash.iconset"
        iconset.mkdir()
        for name, px in ICONSET:
            (iconset / (name + ".png")).write_bytes(pictures[px])
        resources.mkdir(parents=True, exist_ok=True)
        return subprocess.run([iconutil, "-c", "icns", str(iconset), "-o", str(resources / "OpenSmash.icns")]).returncode == 0

def copy_notices(output):
    """Keep dependency notices from the exact NuGet packages that were restored."""
    assets = json.loads((ROOT / "OpenSmash.Avalonia" / "obj" / "project.assets.json").read_text(encoding="utf-8"))
    destination = output / "ThirdPartyNotices"
    destination.mkdir(exist_ok=True)
    shutil.copy2(ROOT / "OpenSmash.Avalonia" / "Avalonia-LICENSE.md", destination)
    shutil.copy2(ROOT / "OpenSmash.Avalonia" / "Assets" / "CascadiaMono-LICENSE.txt", destination)
    shutil.copy2(ROOT / "OpenSmash.Avalonia" / "Assets" / "MPLUS1p-OFL.txt", destination)
    shutil.copy2(ROOT / "OpenSmash.Avalonia" / "Assets" / "README.md", destination / "Font-Versions.md")
    packages = []
    for identity, metadata in assets["libraries"].items():
        if metadata.get("type") != "package":
            continue
        packages.append(identity)
        for cache in assets["packageFolders"]:
            package = pathlib.Path(cache) / metadata["path"]
            if not package.exists():
                continue
            for name in metadata.get("files", []):
                filename = pathlib.PurePosixPath(name).name.lower()
                if filename.endswith(".nuspec") or any(word in filename for word in ("license", "licence", "notice", "copying")):
                    source = package / name
                    if source.is_file():
                        target = destination / identity.replace("/", "-") / name
                        target.parent.mkdir(parents=True, exist_ok=True)
                        shutil.copy2(source, target)
            break
    (destination / "packages.txt").write_text("\n".join(sorted(packages)) + "\n", encoding="utf-8")


def default_layout(rid, environ=None):
    """The layout when --layout is not given: folder for macOS, single-file elsewhere. On Apple Silicon a compressed
    single-file .NET 8 program crashed at start in its TLS/HTTP code (an AccessViolationException, dotnet/runtime#123324,
    #542): the single file started 0 times in 20 on the reporter's Mac, the folder 20 in 20. Inside the .app bundle
    the folder looks the same to the user. OPENSMASH_MAC_SINGLE_FILE=1 keeps the single file on macOS too (the old
    default)."""
    environ = os.environ if environ is None else environ
    if rid.startswith("osx") and environ.get("OPENSMASH_MAC_SINGLE_FILE", "") != "1":
        return "folder"
    return "single-file"


ICONS = "opensmash-fighter-icons.zip"


def icons_folder(rid, output):
    """Where the fighter icons go in a published launcher: beside the program (its AppContext.BaseDirectory), on macOS the
    app's Contents/Resources (a file in Contents/MacOS would be taken for code by codesign; Fighters.cs looks there too)."""
    if rid.startswith("osx"):
        return output / "OpenSmash.Avalonia.app" / "Contents" / "Resources"
    return output


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--rid", required=True, choices=RIDS)
    parser.add_argument("--configuration", choices=("Release", "Debug"), default="Release")
    parser.add_argument("--output-root", type=pathlib.Path, default=ROOT / "dist" / "avalonia")
    parser.add_argument("--layout", choices=("single-file", "folder"),
                        help="single-file bundles the runtime and native libraries (default on Windows and "
                             "Linux); folder leaves them beside the program (default on macOS, see default_layout)")
    parser.add_argument("--version", help="the release's version (X.Y.Z[-pre]): the program's and the macOS bundle's")
    parser.add_argument("--icons", type=pathlib.Path,
                        help="the release's opensmash-fighter-icons.zip (tools/release/fighter_icons.py), shipped beside the "
                             "launcher (macOS: the app's Contents/Resources, outside the signed code), where "
                             "OpenSmash.Core/Fighters.cs looks first")
    parser.add_argument("--source-manifest", type=pathlib.Path,
                        help="embed a checksum-pinned release source manifest prepared by prepare_desktop_source.py")
    args = parser.parse_args()
    if args.icons is not None and not args.icons.is_file():
        parser.error(f"--icons: no such file: {args.icons}")
    if args.version is not None and not re.fullmatch(r"\d+\.\d+\.\d+(-[0-9A-Za-z.]+)?", args.version):
        parser.error("--version: X.Y.Z or X.Y.Z-pre")
    rid = args.rid
    if args.layout is None:
        args.layout = default_layout(rid)
    source_properties = []
    if args.version:
        source_properties.append(f"-p:Version={args.version}")
    if args.source_manifest:
        manifest_path = args.source_manifest.resolve()
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
        repository = manifest.get("Repository", "")
        if (not re.fullmatch(r"[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+", repository)
                or not re.fullmatch(r"[a-fA-F0-9]{40,64}", manifest.get("Revision", ""))
                or not re.fullmatch(r"[a-fA-F0-9]{64}", manifest.get("Sha256", ""))
                or not manifest.get("ArchiveUrl", "").startswith(f"https://github.com/{repository}/releases/download/")):
            raise ValueError("Invalid release source manifest")
        source_properties.append(f"-p:BootstrapSourceManifest={manifest_path}")
    output = args.output_root.resolve() / rid
    target = output
    if rid.startswith("osx"):
        target = output / "OpenSmash.Avalonia.app" / "Contents" / "MacOS"
    # Publish into a fresh staging directory: an earlier folder build must never
    # leave loose runtime DLLs beside what is advertised as a single-file build.
    output.parent.mkdir(parents=True, exist_ok=True)
    if output.exists() and any(output.iterdir()):
        raise OSError(f"Output is not empty: {output}. Choose a fresh --output-root; existing files are not deleted.")
    with tempfile.TemporaryDirectory(prefix="opensmash-publish-") as temporary:
        staging = pathlib.Path(temporary)
        subprocess.run(["dotnet", "restore", str(ROOT / "OpenSmash.Avalonia"), "-r", rid,
                        "-p:PublishReadyToRun=true", "-p:PublishTrimmed=true"], check=True)
        notices = staging / "notices"
        notices.mkdir()
        copy_notices(notices)
        for source in (ROOT / "LICENSE", ROOT / "NOTICE.md", ROOT / "OpenSmash.Avalonia" / "Assets" / "Anton-OFL.txt"):
            shutil.copy2(source, notices / source.name)
        shutil.copy2(ROOT / "docs" / "AVALONIA-LAUNCHER.md", notices / "README.md")
        notice_archive = shutil.make_archive(str(staging / "ThirdPartyNotices"), "zip", notices)
        single = args.layout == "single-file"
        published = staging / "app"
        subprocess.run([
            "dotnet", "publish", str(ROOT / "OpenSmash.Avalonia"), "-c", args.configuration,
            "-r", rid, "--self-contained", "true", "--no-restore",
            f"-p:PublishSingleFile={str(single).lower()}",
            f"-p:IncludeNativeLibrariesForSelfExtract={str(single).lower()}",
            # Compiled ahead of time and not compressed: a compressed program is unpacked and compiled at every start (1.7
            # against 0.65 seconds). The parts of .NET that nothing uses are left out, which makes up for the size; the
            # launcher's own code and Avalonia stay whole (TrimMode=partial), and JSON by reflection keeps working.
            "-p:EnableCompressionInSingleFile=false", "-p:PublishReadyToRun=true",
            "-p:PublishTrimmed=true", "-p:TrimMode=partial", "-p:JsonSerializerIsReflectionEnabledByDefault=true",
            "-p:SuppressTrimAnalysisWarnings=true",
            "-p:DebugType=embedded", "-p:DebugSymbols=false",
            f"-p:EmbeddedNoticesArchive={notice_archive}",
            *source_properties,
            "-o", str(published),
        ], check=True)
        executable = "OpenSmash.Avalonia.exe" if rid.startswith("win") else "OpenSmash.Avalonia"
        if single:
            # Native debug symbols are not runtime dependencies and need not ship.
            extras = [p for p in published.iterdir() if p.name != executable and p.suffix.lower() != ".pdb"]
            # macOS native packages deliberately keep their dylibs outside the
            # .NET binary. They stay inside the one Finder-visible .app bundle.
            unexpected = [p for p in extras if not (rid.startswith("osx") and p.is_file() and p.suffix == ".dylib")]
            if unexpected:
                raise OSError("Single-file publish left unexpected runtime files: " + ", ".join(p.name for p in unexpected))
            target.mkdir(parents=True, exist_ok=True)
            shutil.copy2(published / executable, target / executable)
            for library in extras:
                shutil.copy2(library, target / library.name)
        else:
            shutil.copytree(published, target, dirs_exist_ok=True)
        legal = target.parent / "Resources" if rid.startswith("osx") else output
        shutil.copytree(notices, legal, dirs_exist_ok=True)
        if args.icons is not None:
            icons_dir = icons_folder(rid, output)
            icons_dir.mkdir(parents=True, exist_ok=True)
            shutil.copy2(args.icons, icons_dir / ICONS)
    if rid.startswith("osx"):
        contents = target.parent
        icon = {"CFBundleIconFile": "OpenSmash"} if mac_icon(contents / "Resources") else {}
        with (contents / "Info.plist").open("wb") as stream:
            plistlib.dump({**icon,
                "CFBundleName": "OpenSmash Launcher", "CFBundleDisplayName": "OpenSmash Launcher",
                "CFBundleIdentifier": "org.opensmash.launcher",
                "CFBundleExecutable": "OpenSmash.Avalonia", "CFBundlePackageType": "APPL",
                "CFBundleShortVersionString": (args.version or "0.1.0").split("-")[0], "CFBundleVersion": args.version or "1",
                "LSMinimumSystemVersion": "14.0", "NSHighResolutionCapable": True,
            }, stream)
        # Cross-publishing on Windows cannot set the Unix executable bit; tar preserves it
        # when built on macOS/Linux. CI publishes each artifact on its target OS.
    # On native build runners, inspect the actual published host (including the
    # single-file bundle), not an intermediate DLL, before releasing its archive.
    native = ((rid == "win-x64" and sys.platform == "win32")
              or (rid == "linux-x64" and sys.platform.startswith("linux") and platform.machine().lower() in ("x86_64", "amd64"))
              or (rid == "osx-arm64" and sys.platform == "darwin" and platform.machine().lower() in ("arm64", "aarch64")))
    if native:
        binary = target / ("OpenSmash.Avalonia.exe" if rid.startswith("win") else "OpenSmash.Avalonia")
        actual = subprocess.run([str(binary), "--source-info"], check=True, capture_output=True, text=True)
        expected_path = args.source_manifest or ROOT / "OpenSmash.Avalonia" / "BootstrapSource.json"
        expected = json.loads(pathlib.Path(expected_path).read_text(encoding="utf-8"))
        if json.loads(actual.stdout) != expected:
            raise ValueError("Published launcher does not contain the intended bootstrap source manifest")
        print("Verified source manifest in the published executable")
    if rid.startswith("win"):
        archive = shutil.make_archive(str(output), "zip", output)
    else:
        archive = str(output) + ".tar.gz"

        def permissions(entry):
            # Windows cross-publish cannot store Unix modes on disk. Restore them
            # in the archive so the extracted Linux executable/macOS app can start.
            entry.mode = 0o755 if entry.isdir() or pathlib.PurePosixPath(entry.name).name == "OpenSmash.Avalonia" else 0o644
            return entry

        with tarfile.open(archive, "w:gz") as bundle:
            bundle.add(output, arcname=".", filter=permissions)
    print(f"Published {rid}: {output}")
    print(f"Archive: {archive}")


if __name__ == "__main__":
    try:
        main()
    except (subprocess.CalledProcessError, OSError, ValueError) as error:
        print(f"Publish failed: {error}", file=sys.stderr)
        sys.exit(1)
