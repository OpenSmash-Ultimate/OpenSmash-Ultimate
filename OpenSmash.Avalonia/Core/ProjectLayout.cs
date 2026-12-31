namespace OpenSmash.Core;





// Older pinned source archives use root-level shell entry points. Keep those


// archives installable while giving every platform the same internal layout.


public static class ProjectLayout


{


    static readonly (string Old,string Current,string Resource)[] Scripts =


    [


        ("install-windowsmash.sh","tools/linux/install.sh","layout.linux.install.sh"),


        ("Install WindowSmash.command","tools/mac/install.sh","layout.mac.install.sh"),


        ("play-ssbu.sh","tools/linux/play.sh","layout.linux.play.sh"),


        ("Play SSBU.command","tools/mac/play.sh","layout.mac.play.sh")


    ];


    public static void Normalize(string root)


    {


        bool legacy=Scripts.Any(s=>File.Exists(Path.Combine(root,s.Old)));


        if(!legacy)return;


        // (an older install counts every file under tools/ as the game's own code: files written today looked like a change
        // of the game, and a Windows player was told to update the game for tools/linux/install.sh. They get the date of
        // the old scripts they stand for)
        DateTime? dated=Scripts.Select(s=>Path.Combine(root,s.Old)).Where(File.Exists).Select(f=>(DateTime?)File.GetLastWriteTimeUtc(f)).Min();
        foreach(var script in Scripts)


        {


            string target=Path.Combine(root,script.Current);


            if(File.Exists(target)){Redate(target,script.Resource,dated);continue;}


            using var resource=typeof(ProjectLayout).Assembly.GetManifestResourceStream(script.Resource)


                ??throw new InvalidOperationException("Missing internal setup script: "+script.Current);


            Directory.CreateDirectory(Path.GetDirectoryName(target)!);


            using(var output=File.Create(target))resource.CopyTo(output);


            if(!OperatingSystem.IsWindows())File.SetUnixFileMode(target,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute|UnixFileMode.GroupRead|UnixFileMode.GroupExecute|UnixFileMode.OtherRead|UnixFileMode.OtherExecute);
            Date(target,dated);


        }


        string askpass=Path.Combine(root,"tools","linux","askpass.sh");


        if(File.Exists(askpass))Redate(askpass,"layout.linux.askpass.sh",dated);
        if(!File.Exists(askpass))


        {


            Directory.CreateDirectory(Path.GetDirectoryName(askpass)!);


            File.WriteAllText(askpass,Resource("layout.linux.askpass.sh"));
            Date(askpass,dated);


            if(!OperatingSystem.IsWindows())File.SetUnixFileMode(askpass,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute|UnixFileMode.GroupRead|UnixFileMode.GroupExecute|UnixFileMode.OtherRead|UnixFileMode.OtherExecute);


        }


    }
    static void Date(string file,DateTime? dated)
    {
        try{if(dated is {} d&&File.GetLastWriteTimeUtc(file)>d)File.SetLastWriteTimeUtc(file,d);}
        catch(Exception e) when(e is IOException||e is UnauthorizedAccessException){}
    }
    // (a file this launcher wrote at an earlier start, still as it wrote it: its date is put right too)
    static void Redate(string file,string resource,DateTime? dated)
    {
        try
        {
            if(dated is not {} d||File.GetLastWriteTimeUtc(file)<=d)return;
            using var stream=typeof(ProjectLayout).Assembly.GetManifestResourceStream(resource);if(stream==null)return;
            using var memory=new MemoryStream();stream.CopyTo(memory);
            if(File.ReadAllBytes(file).AsSpan().SequenceEqual(memory.ToArray()))File.SetLastWriteTimeUtc(file,d);
        }
        catch(Exception e) when(e is IOException||e is UnauthorizedAccessException){}
    }
    static string Resource(string name)


    {


        using var stream=typeof(ProjectLayout).Assembly.GetManifestResourceStream(name)??throw new InvalidOperationException("Missing layout resource: "+name);


        using var reader=new StreamReader(stream);return reader.ReadToEnd();


    }


}
