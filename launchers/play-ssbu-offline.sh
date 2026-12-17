#!/usr/bin/env bash
# Starts the game built here by install-opensmash.sh, offline (as Play SSBU Offline.bat).
# The log goes to build/play.log and this terminal.
# (The launchers of the Linux package in tools/linux/bundle, run for this folder.)
root="$(dirname "$(dirname "$(readlink -f "$0")")")"   # (the folder above this one)
[ -f "$root/tools/linux/container.sh" ] && . "$root/tools/linux/container.sh" && container_run "$root" bash "$root/launchers/play-ssbu-offline.sh" "$@"   # (set up in a container: on in it)
export SSBU_GAME_DIR="$root" SSBU_EXE=build-linux/ssbu SSBU_DEPS_HINT="bash install-opensmash.sh"
exec bash "$root/tools/linux/bundle/run-offline.sh" "$@"
