#!/usr/bin/env bash
# Starts the game built here by install-opensmash.sh, online, as Play SSBU.bat does on Windows:
# the game joins the lobby named in online_server.txt, where Local Wireless lists everyone's rooms
# (docs/MULTIPLAYER.md). If the lobby does not answer, the game plays offline. The log goes to
# build/play.log and this terminal. Usage: bash play-ssbu.sh
# (The launchers of the Linux package in tools/linux/bundle, run for this folder.)
root="$(dirname "$(readlink -f "$0")")"
[ -f "$root/tools/linux/container.sh" ] && . "$root/tools/linux/container.sh" && container_run "$root" bash "$root/play-ssbu.sh" "$@"   # (set up in a container: on in it)
export SSBU_GAME_DIR="$root" SSBU_EXE=build-linux/ssbu SSBU_DEPS_HINT="bash install-opensmash.sh"
exec bash "$root/tools/linux/bundle/run.sh" "$@"
