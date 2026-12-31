using System.Text.RegularExpressions;

namespace OpenSmash.Core
{
    /// <summary>The error that stopped a step of the setup, picked out while its output goes by. The setup ends every stop with the same words
    /// ("ERROR: The build stopped (the message above says why)"), and the reports' code was made of them: in 0.6.5 one code, 0CB30B71, stood
    /// for a dozen causes. Such a line is no cause; the last one before it that names an error is.</summary>
    public sealed class StepError
    {
        // "(the message above says why)", "(see above)", and what a script or a program says of another one that stopped
        static readonly Regex General = new(@"\((?:see|the message) above|TerminatingError|\bCalledProcessError\b|\bBrokenProcessPool\b", RegexOptions.IgnoreCase);
        // the setup's own "ERROR: ...", the last line of a Python trace ("zlib.error: ...", "OSError: [WinError 8] ...", "MemoryError"), a compiler's
        static readonly Regex Named = new(@"^(?:LLVM )?ERROR:\s*\S|^(?:[A-Za-z_]\w*\.)*\w*(?:[Ee]rror|Exception):\s*\S|^MemoryError$|:\s(?:fatal )?error:\s*\S");
        static readonly Regex Step = new(@"^\[\d{1,2}/\d{1,2}\] ");

        /// <summary>the last line that names an error of the step under way, or ""</summary>
        public string Said { get; private set; } = "";

        public void Line(string line)
        {
            string l = (line ?? "").Trim();
            if (Step.IsMatch(l)) Said = "";   // (the next step has begun: what went wrong before it was got over)
            else if (Named.IsMatch(l) && !General.IsMatch(l)) Said = l.Length > 500 ? l.Substring(0, 500) : l;
        }
    }
}
