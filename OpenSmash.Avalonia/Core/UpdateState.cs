using System.Security.Cryptography;
using System.Text;
namespace OpenSmash.Core;
public static class UpdateState
{
    public static string GameMarker(Project p)=>p.PathIn("config","update-game-build.pending");
    // An update whose sources are here and whose game was not built goes on by itself at the next opening. Not for ever: not after a build that
    // ended with an error, nor after TriesMost that ended with neither a game nor an error (a PC that has no memory left, say) or with an error
    // while GitHub did not answer (what it would have sent ready-made is built here then, and may lack its tools). From then on
    // the player is asked, until the sources are another commit's. The file: that commit, and how many begun by themselves.
    const int TriesMost=3;
    static string TriesFile(Project p)=>p.PathIn("config","update-game-build.tries");
    static int Tries(Project p,string commit)
    {
        try{string[] said=File.ReadAllText(TriesFile(p)).Split(' ',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);return said.Length==2&&said[0].Equals(commit,StringComparison.OrdinalIgnoreCase)&&int.TryParse(said[1],out int n)?n:0;}
        catch(Exception error) when(error is IOException or UnauthorizedAccessException){return 0;}
    }
    public static bool GoesOnByItself(Project p,string commit)=>Tries(p,commit)<TriesMost;
    public static void BegunByItself(Project p,string commit)=>Count(p,commit,Tries(p,commit)+1);
    public static void BuildFailed(Project p,string commit)=>Count(p,commit,TriesMost);
    static void Count(Project p,string commit,int tries)
    {   // (a full disk: what is said is the build's own error)
        try{Mark(TriesFile(p),commit+" "+tries);}catch(Exception error) when(error is IOException or UnauthorizedAccessException){Updater.Log(p.Root,"update: "+error.Message);}
    }
    public static void Built(Project p){File.Delete(TriesFile(p));File.Delete(GameMarker(p));}
    public static string LauncherMarker(Project p)=>p.PathIn("config","update-avalonia-build.pending");
    public static void Mark(string path,string version){Directory.CreateDirectory(Path.GetDirectoryName(path)!);File.WriteAllText(path,version);}
    public static string LauncherFingerprint(Project p)
    {
        string folder=p.PathIn("OpenSmash.Avalonia");if(!Directory.Exists(folder))return "";
        var files=Directory.EnumerateFiles(folder,"*",SearchOption.AllDirectories)
            .Where(path=>!Path.GetRelativePath(folder,path).Split(Path.DirectorySeparatorChar).Any(part=>part is "bin" or "obj"))
            .Concat(new[]{"tools/build_avalonia.ps1","tools/build_avalonia.py","tools/publish_avalonia.py","tools/linux/install.sh","tools/linux/play.sh","tools/mac/install.sh","tools/mac/play.sh","tools/linux/install_linux.py","tools/mac/install_mac.py","tools/linux/askpass.sh","media/opensmash.ico"}.Select(path=>p.PathIn(path)))
            .Where(File.Exists).OrderBy(path=>Path.GetRelativePath(p.Root,path),StringComparer.Ordinal);
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach(string path in files){hash.AppendData(Encoding.UTF8.GetBytes(Path.GetRelativePath(p.Root,path).Replace('\\','/')+"\0"));using var input=File.OpenRead(path);byte[] data=new byte[81920];int count;while((count=input.Read(data))>0)hash.AppendData(data,0,count);}
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
