// The Play SSBU shortcut (--play, OpenSmash.Launcher/Program.cs) after PLAY HDR: HDR's workspace is left first with
// "hdr-only off", as every Play of the window does, and a leaving that fails stops the start (ModManagerProcess.LeaveHdr).
using OpenSmash.Launcher;

static partial class Tests
{
    static void PlayLeavesHdrChecks(string root)
    {
        string At(string name) => Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar));
        void Put(string name, string text) { Directory.CreateDirectory(Path.GetDirectoryName(At(name))!); File.WriteAllText(At(name), text); }
        string[] Calls() { var all = File.Exists(At("calls.txt")) ? File.ReadAllLines(At("calls.txt")) : new string[0]; File.Delete(At("calls.txt")); return all; }
        const string normal = "{\"mods\": {}}", hdr = "{\"mods\": {}, \"hdr_only\": {\"workspace\": \"\"}}";
        Put("tools/os_mods.py", """
            import json, os, sys
            root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
            with open(os.path.join(root, "calls.txt"), "a") as f:
                f.write(" ".join(sys.argv[1:]) + "\n")
            if os.path.exists(os.path.join(root, "fails")):
                print("RESULT " + json.dumps({"ok": False, "error": "the workspace is in use"}))
                sys.exit(1)
            with open(os.path.join(root, "mods", "mods.json"), "w") as f:
                f.write('{"mods": {}}')
            print("RESULT " + json.dumps({"ok": True}))
            """);
        Put("mods/mods.json", normal);
        ModManagerProcess.LeaveHdr(root);
        Check(Calls().Length == 0, "--play: nothing runs before the game when HDR wasn't played last");
        Put("mods/mods.json", hdr);
        ModManagerProcess.LeaveHdr(root);
        Check(Calls().SequenceEqual(new[] { "hdr-only off" }) && File.ReadAllText(At("mods/mods.json")) == normal, "--play: HDR's workspace is left before the game");
        Put("mods/mods.json", hdr); Put("fails", "");
        string said = "";
        try { ModManagerProcess.LeaveHdr(root); } catch (InvalidOperationException ex) { said = ex.Message; }
        Check(said == "the workspace is in use", "--play: a leaving that fails is an error, so the game isn't started: " + said);
    }
}
