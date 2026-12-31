# The launcher's, for a folder whose installer is older than 0.5.6 (OldInstaller.cs): bash -c <this> opensmash <commit>, in that folder.
# Such an installer does not know OPENSMASH_UPDATE_COMMIT and goes to the main branch: a test version's launcher got v0.6.3's files
# and installer. Its own update step brings the folder to the commit here; tools/linux/install_linux.py comes last, so that a
# stopped one is done again and never leaves a new installer beside older parts. And for a set-up of a folder from before the
# build kit, whose own container.sh stops before anything is brought up to date.
# (0.6.5) Also on Linux and macOS where the update step could not ask GitHub's API, at its hourly limit: nothing here needs an answer of it.
echo "[1/8] Get the newest OpenSmash"
for py in python3 python3.14 python3.13 python3.12 python3.11 python3.10 \
          deps/python/bin/python3 deps/venv/bin/python /opt/homebrew/bin/python3 none; do
    command -v "$py" >/dev/null 2>&1 && "$py" -c 'import sys; sys.exit(sys.version_info < (3, 10))' 2>/dev/null && break
done
[ "$py" != none ] || { echo "ERROR: this folder's files are an older version's, and bringing them up to date needs Python 3.10 or newer. Install it, then press Resume."; exit 1; }
"$py" -B -u - "$1" <<'PYTHON'
import os
import sys
import time

commit = sys.argv[1]
sys.path.insert(0, os.path.join(os.getcwd(), "tools", "linux"))
import install_linux as old  # noqa: E402

old.REPO_OWNER, old.REPO_NAME = "OpenSmash-Ultimate", "OpenSmash-Ultimate"   # (the first ones name the repository of before)
old.REPO_API = old.REPO_API.partition("/repos/")[0] + "/repos/OpenSmash-Ultimate/OpenSmash-Ultimate"
own, version = (os.path.join(old.ROOT, *p.split("/")) for p in ("tools/linux/install_linux.py", "tools/source_version.txt"))
write, held = old.write_atomic, []


def write_atomic(path, data):
    if path == own:
        held.append(data)
        return
    if path == version and held:
        write(own, held.pop())
    write(path, data)


old.write_atomic = write_atomic
local = old.local_commit()
try:
    head, _ = old.api(f"{old.REPO_API}/commits/{commit}")
    date = head["commit"]["committer"]["date"][:10] if head else time.strftime("%Y-%m-%d")
    print(f"  this launcher's own version: {local[:7]} to {commit[:7]} ({date})")
    old.update_from_zip(local, commit, date)
except old.Stop as e:
    sys.exit(print(f"\nERROR: {e}") or 1)
if old.local_commit() != commit:
    sys.exit(print("\nERROR: this folder's files could not be brought to this launcher's version. Press Resume to try again.") or 1)
PYTHON
