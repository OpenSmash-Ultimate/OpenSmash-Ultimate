// SPDX-License-Identifier: GPL-3.0-or-later
// STUB (feat/060-ui only): the HDR contract the PLAY page's HDR card draws from. The real code is on feat/060-hdr
// (LauncherForm.Hdr.cs); this file is deleted when the two branches are merged. No HDR logic here: always "not installed",
// every action does nothing.
using System;
using System.Threading.Tasks;

namespace OpenSmash.Launcher
{
    enum HdrPhase { NotInstalled, Installing, Ready, UpdateAvailable, Error }

    sealed record HdrInfo(HdrPhase Phase, string? InstalledVersion, string? PinnedVersion, long DownloadBytes, int Percent, string? Error);

    public partial class LauncherForm
    {
        /// <summary>cheap, called while painting</summary>
        HdrInfo HdrStatus() => new HdrInfo(HdrPhase.NotInstalled, null, "1.5.2", 1_610_612_736, 0, null);

        /// <summary>install or update to the pinned version; the progress through HdrStatus().Percent</summary>
        Task HdrInstallOrUpdateAsync() => Task.CompletedTask;

        void HdrCancel() { }

        /// <summary>the HDR workspace switched to, then the game started</summary>
        void HdrPlay(bool skipUpdate) { }

        void HdrPrivateRoom() { }

        Task HdrUninstallAsync() => Task.CompletedTask;

        /// <summary>called before every Vanilla / Modded / Ranked launch</summary>
        void HdrRestoreNormalWorkspace() { }
    }
}
