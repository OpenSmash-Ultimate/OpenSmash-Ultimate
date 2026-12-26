#!/bin/bash
# Online with the experimental macOS rollback build (build-mac/OpenSmash-rb.app).
root="$(cd "$(dirname "$0")/.." && pwd -P)"
# Code patches off: with no mod they change nothing, and on they keep unmodded friends out of the room.
export SSBU_RB_MAC=1 SSBU_CODE_PATCHES=0 SSBU_APP="$root/build-mac/OpenSmash-rb.app"
exec /bin/bash "$root/tools/mac/launch.sh" play "$@"
