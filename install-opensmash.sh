#!/usr/bin/env bash
# OpenSmash on Linux in one go: it gets the newest OpenSmash, installs what the build needs
# from your distribution (sudo asks for your password; an image-based system such as Bazzite or SteamOS
# gets a build kit instead, with no password), finds your game files, and builds the game (about 12 minutes
# on a PC with 4 cores, the first time). Run it from a terminal in this folder:
#
#   bash install-opensmash.sh
#
# Run it again at any time: it carries on where it stopped. Its options: bash install-opensmash.sh --help
# Everything it says also goes to install.log. What each step does: tools/linux/install_linux.py.
{
    cd "$(dirname "$(readlink -f "${BASH_SOURCE[0]}")")" || exit 1

    # Python 3.10 or newer runs the rest
    find_python() {
        local p
        for p in python3 python3.14 python3.13 python3.12 python3.11 python3.10 python; do
            if command -v "$p" >/dev/null 2>&1 && "$p" -c 'import sys; sys.exit(sys.version_info < (3, 10))' 2>/dev/null; then
                echo "$p"
                return 0
            fi
        done
        return 1
    }

    # (the launcher's check of the game files, which comes before the set-up: only the Python that this will use. Nothing is
    # installed, and none is named where a container not made yet will have its own. OpenSmash.Avalonia/Core/GameFileCheck.cs)
    if [ -n "${OPENSMASH_FIND_PYTHON:-}" ]; then
        [ -f tools/linux/container.sh ] && . tools/linux/container.sh && container_waits "$PWD" && exit 1
        py=$(find_python) || exit 1
        echo "PYTHON $(command -v "$py")"
        exit 0
    fi

    # An image-based system (Fedora Atomic, Universal Blue, SteamOS): in a container of its own, which it asks about first
    if [ -f tools/linux/container.sh ]; then
        . tools/linux/container.sh
        container_setup "$PWD" "$(readlink -f "${BASH_SOURCE[0]}")" "$@"
    fi

    py=$(find_python)
    if [ -z "$py" ]; then
        echo "Setting up OpenSmash needs Python 3.10 or newer: installing it (sudo asks for your password)."
        if [ -e /run/ostree-booted ] && command -v rpm-ostree >/dev/null 2>&1; then   # (an image-based system)
            case " $* " in
                *" --host-packages "*) sudo rpm-ostree install --idempotent --allow-inactive --apply-live python3;;
                *) echo "Not added: this system comes as an image. Leave out --no-packages and SSBU_CONTAINER=0 to set OpenSmash up in a container.";;
            esac
        elif command -v apt-get >/dev/null 2>&1; then
            sudo apt-get update && sudo apt-get install -y python3 python3-venv
        elif command -v dnf >/dev/null 2>&1; then
            sudo dnf install -y python3
        elif command -v pacman >/dev/null 2>&1; then
            sudo pacman -S --needed --noconfirm python
        elif command -v zypper >/dev/null 2>&1; then
            sudo zypper --non-interactive install python3
        fi
        py=$(find_python) || { echo "Install Python 3.10 or newer, then run this again."; exit 1; }
    fi
    export SSBU_INSTALL_SH=1   # (install_linux.py: the container was asked about)
    if [ "${SSBU_INSTALL_LOG:-}" = 0 ]; then "$py" -u tools/linux/install_linux.py "$@"; exit $?; fi   # (started by one that writes the log)
    "$py" -u tools/linux/install_linux.py "$@" 2>&1 | tee -a install.log
    exit "${PIPESTATUS[0]}"
}
