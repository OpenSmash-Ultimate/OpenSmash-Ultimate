#!/bin/bash
# Online with the experimental macOS rollback build (build-mac/OpenSmash-rb.app).
root="$(cd "$(dirname "$0")/.." && pwd -P)"
export SSBU_RB_MAC=1 SSBU_APP="$root/build-mac/OpenSmash-rb.app"
exec /bin/bash "$root/tools/mac/launch.sh" play "$@"
