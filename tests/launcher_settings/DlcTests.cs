// Settings > DLC (LauncherForm.Dlc.cs): the list the game reads (dump\modules\aoc.cfg) as the tab shows it, the keys folder
// the install used, what tools/nca.py aoc-cfg --merge answers. Made-up files only: no DLC, no keys.
using OpenSmash.Launcher;

static partial class Tests
{
    static void DlcChecks(string repo)
    {
        Directory.CreateDirectory(Path.Combine(repo, "dump", "modules"));
        var list = DlcList.Parse(new[]
        {
            "# add-on content of 01006A800016E000: <index> <title id> <version> (tools/nca.py aoc-cfg)",
            "7 01006A800016F007 v1 needs application v15",
            "1 01006A800016F001 v0 needs application v15",
            "2 01006a800016f002 v3 needs application v15",
            "12",                     // (by hand: a bare index is a line too, as the runtime reads it)
            "x not an index", "0 zero", "-3 negative", "",
        });
        Check(list.Select(e => e.Index).SequenceEqual(new[] { 1, 2, 7, 12 }), "aoc.cfg: the indices, in order, the rest skipped");
        Check(list[1].TitleId == "01006A800016F002" && list[1].Version == 3 && list[3].Version == -1 && list[3].TitleId == "", "aoc.cfg: title id and version when the line has them");
        Check(DlcList.Ranges(new[] { 1, 2, 3, 7, 9, 10, 12, 3 }) == "1-3, 7, 9-10, 12" && DlcList.Ranges(Array.Empty<int>()) == "", "indices shown as runs");
        Check(DlcList.Read(Path.Combine(repo, "dump", "modules", "aoc.cfg")).Count == 0, "no aoc.cfg: no DLC");

        // the keys: the install's folder while it still holds prod.keys
        Check(DlcList.SavedKeys(repo) == null, "no build_folders.txt: no keys folder");
        string keys = Path.Combine(repo, "my keys");
        Directory.CreateDirectory(keys);
        File.WriteAllText(Path.Combine(repo, "dump", "build_folders.txt"), "game=D:\\Game\nkeys=" + keys + "\n");
        Check(DlcList.SavedKeys(repo) == null, "a keys folder without prod.keys is not taken");
        File.WriteAllText(Path.Combine(keys, "prod.keys"), "synthetic = 00\n");
        Check(DlcList.SavedKeys(repo) == keys, "the install's keys folder");

        // what the tool says
        Check(DlcList.Result("found 3 add-on contents; wrote C:\\x y\\dump\\modules\\aoc.cfg: 5 add-on contents (2 new)") is (3, 5, 2), "aoc-cfg --merge: found, total, new");
        Check(DlcList.Result("no add-on content (DLC) of 01006A800016E000 in D:\\a.nsp: aoc.cfg not changed") is (0, -1, 0), "aoc-cfg --merge: none found");
        Check(DlcList.Result("Traceback (most recent call last):") == null, "aoc-cfg: anything else is an error");
        Check(DlcList.Extensions.SequenceEqual(new[] { ".nsp", ".xci", ".nsz", ".nca" }), "the package kinds the picker offers");
    }
}
