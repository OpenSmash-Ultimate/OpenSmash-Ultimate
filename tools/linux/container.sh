#!/usr/bin/env bash
# Image-based systems (Fedora Silverblue and Kinoite, Bazzite, Bluefin, Aurora; SteamOS): OpenSmash set up and run in a
# container. Their system folders come as one image. Packages added to it (rpm-ostree's layering, pacman after
# steamos-readonly disable) can hold back or break the system's next update, or are gone after it. These systems bring
# a tool for exactly this: Toolbx (toolbox) on Fedora's own, distrobox on Universal Blue's and SteamOS. The container
# sees your home folder, the screen, the sound, the graphics card and the game pads; the system stays as it is.
#
# Sourced by the scripts (install-opensmash.sh, play-ssbu.sh, opensmash-launcher.sh, launchers/*.sh):
#   container_run <root> <script> [args]      goes on in OpenSmash's container, when it has one; else returns
#   container_setup <root> <script> [args]    the installer's: also makes one where the system needs it - asking first
# Run by the launcher (OpenSmash.Avalonia/Core/Commands.cs):  bash tools/linux/container.sh <root> <command> [args]
#
# build/container.txt holds its tool and name ("toolbox opensmash"): written when the installer makes one or runs in
# one of your own. SSBU_CONTAINER=0: no container, whatever that file says.

CONTAINER_NAME=opensmash
_probe="${SSBU_CONTAINER_PROBE:-}"   # (tests: the folder /run and /etc are looked for in)

container_inside() { [ -e "$_probe/run/.containerenv" ] || [ -e "$_probe/run/.toolboxenv" ] || [ -e "$_probe/.dockerenv" ]; }

_os_field() { sed -n "s/^$1=//p" "$_probe/etc/os-release" 2>/dev/null | head -n 1 | tr -d "\"'"; }

# Whether this system's own folders come as an image: fedora (its own, and Universal Blue's), steamos, or nothing
container_image_system() {
    if [ -e "$_probe/run/ostree-booted" ]; then echo fedora
    elif [ "$(_os_field ID)" = steamos ]; then echo steamos
    fi
}

# toolbox or distrobox. Universal Blue ships distrobox and builds its desktops around it; plain Fedora ships toolbox
container_tool() {
    if command -v distrobox >/dev/null 2>&1; then echo distrobox
    elif command -v toolbox >/dev/null 2>&1; then echo toolbox
    fi
}

_container_there() {   # <name>
    if command -v podman >/dev/null 2>&1; then podman container exists "$1"
    elif command -v docker >/dev/null 2>&1; then docker container inspect "$1" >/dev/null 2>&1
    else return 0   # (can't be asked: entering it says)
    fi
}

# In a container now: noted, so that the applications menu and Steam, which start OpenSmash outside, find it again
container_note() {
    local name tool
    container_inside || return 0
    name="$(sed -n 's/^name=//p' "$_probe/run/.containerenv" 2>/dev/null | head -n 1 | tr -d '"')"
    if [ -n "${CONTAINER_ID:-}" ]; then tool=distrobox; name="$CONTAINER_ID"
    elif [ -e "$_probe/run/.toolboxenv" ]; then tool=toolbox
    else return 0   # (another kind: nothing here knows how to enter it)
    fi
    [ -n "$name" ] || return 0
    mkdir -p "$1/build" && printf '%s %s\n' "$tool" "$name" >"$1/build/container.txt"
}

# <root> <command> [args]: never returns when the container is there
_container_enter() {
    local root="$1" tool name entry env=()
    shift
    read -r tool name <"$root/build/container.txt"
    # what of the environment is OpenSmash's, the graphics' or Steam's: Toolbx passes on only its own list
    while IFS= read -r entry; do env+=("$entry"); done < <(compgen -e | grep -E \
        '^(SSBU_|OPENSMASH_|DXVK_|MESA_|RADV_|VK_|SDL_|STEAM_|Steam|GAMESCOPE_|MANGOHUD|LC_|LANG$|PYTHON(IOENCODING|UNBUFFERED)$)' |
        while IFS= read -r n; do printf '%s=%s\n' "$n" "${!n//$'\n'/ }"; done)
    if [ "$tool" = toolbox ]; then
        exec toolbox run --container "$name" env "${env[@]}" "$@"
    fi
    exec distrobox enter "$name" -- env "${env[@]}" "$@"
}

container_run() {
    local root="$1" tool name
    shift
    [ "${SSBU_CONTAINER:-}" != 0 ] && [ -f "$root/build/container.txt" ] || return 0
    container_inside && return 0
    read -r tool name <"$root/build/container.txt"
    if ! command -v "$tool" >/dev/null 2>&1 || ! _container_there "$name"; then
        echo "OpenSmash was set up in the $tool container \"$name\", which is not there any more."
        echo "Run the installer again to make a new one (your game files, save and settings stay)."
        return 0
    fi
    _container_enter "$root" "$@"
}

_container_image() {   # <system>
    if [ "$1" = steamos ]; then echo docker.io/library/archlinux:latest; return; fi
    local v
    v="$(_os_field VERSION_ID)"
    case "$v" in ''|*[!0-9]*) v=latest;; esac
    echo "registry.fedoraproject.org/fedora-toolbox:$v"
}

_host_ready() { _installer_says "$1" --check-packages; }   # <root>: all the build needs is on the system already (layered before, or part of the image)
_kit_ready() { _installer_says "$1" --check-kit; }   # <root>: or OpenSmash's build kit brings it (tools/linux/kit.py): no container is needed

_installer_says() {   # <root> <option>
    local p
    for p in "$1/deps/venv/bin/python" python3 python3.14 python3.13 python3.12 python3.11 python3.10; do
        if command -v "$p" >/dev/null 2>&1 && "$p" -c 'import sys; sys.exit(sys.version_info < (3, 10))' 2>/dev/null; then
            "$p" "$1/tools/linux/install_linux.py" "$2" >/dev/null 2>&1
            return
        fi
    done
    return 1
}

# <root>: whether the set-up would ask to make a container first
container_waits() {
    ! container_inside && [ "${SSBU_CONTAINER:-}" != 0 ] && [ -n "$(container_image_system)" ] && ! _host_ready "$1" && ! _kit_ready "$1"
}

container_setup() {
    local root="$1" system tool image arg yes="" answer create
    container_note "$root"
    container_inside && return 0
    [ "${SSBU_CONTAINER:-}" = 0 ] && return 0
    for arg in "$@"; do
        case "$arg" in
            --container) yes=1;;
            --host-packages|--no-packages|--update-only|--dry-run|--help|-h) return 0;;
        esac
    done
    container_run "$@"
    system="$(container_image_system)"
    [ -n "$system" ] || return 0
    _host_ready "$root" && return 0
    [ -z "$yes" ] && _kit_ready "$root" && return 0
    tool="$(container_tool)"
    image="$(_container_image "$system")"
    echo
    echo "This system ($(_os_field PRETTY_NAME)) comes as an image: adding the build's packages to it can break its updates,"
    echo "or they are gone after the next one. OpenSmash does not do that unless you ask for it (--host-packages)."
    if [ -z "$tool" ] && [ -n "${SSBU_CONTAINER_GUI:-}" ]; then
        echo "OpenSmash is built in a container here, and neither distrobox nor toolbox, which make one, is installed."
        echo "ERROR: Install distrobox (https://distrobox.it) or toolbox first, then press Resume."
        exit 1
    fi
    if [ -z "$tool" ]; then
        echo "ERROR: this system needs distrobox first ( https://distrobox.it ): install it, then run this again."
        echo "(The way to do it here is a container, and neither distrobox nor toolbox is installed.)"
        exit 1
    fi
    if [ "$tool" = toolbox ]; then create=(toolbox --assumeyes create --image "$image" "$CONTAINER_NAME")
    else
        create=(distrobox create --yes --name "$CONTAINER_NAME" --image "$image")
        [ -e "$_probe/proc/driver/nvidia/version" ] && create+=(--nvidia)
    fi
    echo
    echo "With your OK, a $tool container \"$CONTAINER_NAME\" is made for it:"
    echo "  - about 500 MB are downloaded ($image), then its packages; in all it takes about 4 GB of disk;"
    echo "  - nothing is added to the system itself; OpenSmash stays in this folder, and is built and runs in the container;"
    echo "  - to remove it later:  $tool rm --force $CONTAINER_NAME"
    echo "  \$ ${create[*]}"
    if [ -z "$yes" ] && [ -n "${SSBU_CONTAINER_GUI:-}" ]; then   # (the launcher: it shows the question and writes the answer)
        echo "CONTAINER? $tool"
        read -r answer || answer=""
        if [ "$answer" != yes ]; then echo "Nothing was made."; exit 130; fi   # (130: stopped by the player, not an error)
    elif [ -z "$yes" ]; then
        if [ ! -t 0 ] && [ -z "${SSBU_CONTAINER_ASK:-}" ]; then
            # (one line, the command first: the launcher shows the ERROR line alone, and cuts a long one)
            echo
            echo "ERROR: one step needs you: open a terminal, run  bash \"$2\"  and answer y. Then start the launcher again."
            exit 1
        fi
        read -r -p "Make it? [y/N] " answer
        case "$answer" in
            y|Y|yes|Yes|YES) ;;
            *) echo "Nothing was made."; exit 1;;
        esac
    fi
    if ! _container_there "$CONTAINER_NAME" 2>/dev/null || ! command -v podman >/dev/null 2>&1; then
        "${create[@]}" || { echo "ERROR: the container could not be made (see above)."; exit 1; }
    fi
    mkdir -p "$root/build" && printf '%s %s\n' "$tool" "$CONTAINER_NAME" >"$root/build/container.txt"
    shift
    _container_enter "$root" bash "$@"
}

if [ "${BASH_SOURCE[0]}" = "$0" ]; then
    root="$1"
    shift
    container_run "$root" "$@"
    exec "$@"
fi
