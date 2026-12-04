// SPDX-License-Identifier: GPL-3.0-or-later
// (v0.5.7) A paint that GDI+ refuses is one frame lost, not a launcher error. The crash reports of 03/12 (0.5.6, Windows
// 10.0.26200/26300) had 4 launcher_crash reports from 4 PCs thrown inside a paint: OutOfMemoryException from
// Graphics.CheckErrorStatus in LauncherForm.PaintHeader (2), ArgumentException "Parameter is not valid." in
// FirstRunForm.OnPaint (2). GDI+ answers both for a passing state of the window or the desktop (a minimized or zero-size
// window, a display or DPI change, a locked session), and every error on the window's thread is a message box and a
// report (SetupReports.Handle), the launcher closing at the 20th. The forms' Paint now goes through Wrap: such an
// error skips that paint (the next frame paints again), the first one is written to launcher_crash.log, and only when
// MaxInARow paints in a row fail is it thrown on, to the handler, as before.
using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace OpenSmash.Launcher
{
    static class PaintGuard
    {
        /// <summary>paints in a row that may fail before the error goes on to the window thread's handler</summary>
        public const int MaxInARow = 60;

        /// <summary>what GDI+ throws for a paint it cannot do (ExternalException: "A generic error occurred in GDI+")</summary>
        public static bool IsGdiError(Exception ex) => ex is OutOfMemoryException || ex is ArgumentException || ex is ExternalException;

        /// <summary>one failed paint: true to skip it (and failures counts it), false to throw it on</summary>
        public static bool Skip(Exception ex, ref int failures) => IsGdiError(ex) && ++failures < MaxInARow;

        /// <summary>the form's paint handler, guarded (where: the form's name in the log)</summary>
        public static PaintEventHandler Wrap(PaintEventHandler paint, string where)
        {
            int failures = 0;
            bool written = false;
            return (sender, e) =>
            {
                try
                {
                    paint(sender, e);
                    failures = 0;
                }
                catch (Exception ex) when (Skip(ex, ref failures))
                {
                    if (!written)
                    {
                        written = true;
                        SetupReports.Note(ex, "window thread, " + where + " paint skipped (GDI+), not reported");
                    }
                }
            };
        }
    }
}
