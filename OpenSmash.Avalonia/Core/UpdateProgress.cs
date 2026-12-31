using System.Globalization;
using System.Text.RegularExpressions;
namespace OpenSmash;

/// <summary>How far an update or a rebuild is, from what its tools print, on the three systems: the step's name, and the share done where
/// they say one (-1: they do not). The tools' own words: "[4/10] The compiler", progress.py's bar with what it is doing in brackets,
/// "game: 384/844 compiled", "shaders: 12 of 40", "DXVK 3.1.1: 5 of 18 MB", "testing the plugins in the game - 40%". A setup's page reads
/// more of the same lines (Visuals/InstallerProgress.cs).</summary>
sealed class UpdateProgress
{
    public string Label{get;private set;}="";
    public float Share{get;private set;}=-1;
    string _of="";   // (what the share is of)

    /// <summary>true: something to show has changed</summary>
    public bool Line(string line)
    {
        line=line.Trim();if(line.Length is 0 or >400)return false;
        if(Regex.Match(line,@"^\[\d{1,2}/\d{1,2}\] (.{1,70})") is{Success:true} step)return Now(Title(step.Groups[1].Value),"",-1);
        if(Regex.Match(line,@"\[[#\-]+\]\s+(\d{1,3})\s*%(?:.*\((.*)\))?") is{Success:true} bar)
            return Now(Doing(bar.Groups[2].Value),"bar",Number(bar.Groups[1])/100);
        if(Regex.IsMatch(line,@"^another (build|update) of this folder is still running\b"))return Now("Waiting for another build to end","",-1);   // (tools/build_lock.py, tools/install_opensmash.ps1)
        if(Regex.Match(line,@"^testing the plugins in the game\D+(\d{1,3})\s*%") is{Success:true} tried)return Now("Testing the plugins","tried",Number(tried.Groups[1])/100);
        if(Regex.Match(line,@"^game: (\d+)/(\d+) compiled\b") is{Success:true} files)return Part("Compiling the game","bar",files);
        if(Regex.Match(line,@"\bshaders: (\d+) of (\d+)") is{Success:true} shaders)return Part("Preparing shaders","shaders",shaders);
        if(Regex.Match(line,@"^([\d,]+) of ([\d,]+) pipelines\b") is{Success:true} lines)return Part("Preparing shaders","pipelines",lines);
        if(Regex.Match(line,@"^(?<what>.+): (\d+) of (\d+) MB$") is{Success:true} fetched)return Part(Label,fetched.Groups["what"].Value,fetched);
        return false;
    }
    string Doing(string words)=>words.StartsWith("writing the C",StringComparison.OrdinalIgnoreCase)?"Writing the C code"
        :words.StartsWith("compiling",StringComparison.OrdinalIgnoreCase)?"Compiling the game":words.StartsWith("linking",StringComparison.OrdinalIgnoreCase)?"Linking":Label;
    static string Title(string text)
    {
        text=Regex.Replace(text,@":\s*(ok|skipped)\b.*$","",RegexOptions.IgnoreCase).Trim();int more=text.IndexOf(" (",StringComparison.Ordinal);
        return more>2?text[..more]:text;
    }
    static float Number(Group g)=>float.TryParse(g.Value.Replace(",",""),NumberStyles.None,CultureInfo.InvariantCulture,out float n)?n:0;
    bool Part(string label,string of,Match m)=>Number(m.Groups[2]) is >0 and var all&&Now(label,of,Number(m.Groups[1])/all);
    bool Now(string label,string of,float share)
    {
        if(share>=0)share=MathF.Floor(Math.Min(share,1)*100+.001f)/100;
        // (two tools that count the same thing a little apart do not take it back; one that begins anew does)
        if(label==Label&&of==_of&&(share==Share||share<Share&&share>Share-.3f))return false;
        (Label,_of,Share)=(label,of,share);return true;
    }
}
