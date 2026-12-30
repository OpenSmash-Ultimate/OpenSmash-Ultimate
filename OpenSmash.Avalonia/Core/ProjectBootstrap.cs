using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;

namespace OpenSmash.Core;

public sealed record BootstrapProgress(string Phase, long Done, long Total);
public sealed record BootstrapResult(string ProjectFolder, string? Launcher, bool Existing);

public sealed class ProjectBootstrap(HttpClient client)
{
    const long MaxDownload = 4L << 30, MaxExpanded = 32L << 30;
    /// <summary>a folder of its own in the chosen one; the chosen one itself when it is an OpenSmash, or an empty folder of that name</summary>
    public static string Destination(string parent)
    {
        string at = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
        try { if (Project.IsProject(at) || Path.GetFileName(at).Equals("OpenSmash", StringComparison.OrdinalIgnoreCase) && Directory.Exists(at) && !Directory.EnumerateFileSystemEntries(at).Any()) return at; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return Path.Combine(at, "OpenSmash");
    }

    public async Task<BootstrapResult> Install(string parent, BootstrapSource source, LauncherDeployment launcher,
        Action<BootstrapProgress> progress, CancellationToken cancellation)
    {
        source.Validate();
        string destination = Destination(parent);
        if (Project.IsProject(destination)) return new(destination, null, true);
        CheckDestination(destination);
        // (before anything is downloaded: Program Files refused it only at the end)
        if (OperatingSystem.IsWindows() && InstallFiles.CannotWrite(destination) is string cannot) throw new UnauthorizedAccessException(cannot);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        await Task.Run(() => ClearLeftovers(Path.GetDirectoryName(destination)!), cancellation);
        string work = Path.Combine(Path.GetDirectoryName(destination)!, WorkName + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        var held = new FileStream(Path.Combine(work, HeldName), FileMode.CreateNew, FileAccess.Write, FileShare.None);   // (says that this download is still going)
        try
        {
            string archive = Path.Combine(work, "source.zip");
            await Downloads.Tried(() => Download(source, archive, progress, cancellation), cancellation);
            string extract = Path.Combine(work, "extract");
            string relativeLauncher = await Task.Run(() =>
            {   // (none of it on the window's thread)
                string root = Extract(archive, extract, progress, cancellation);
                cancellation.ThrowIfCancellationRequested();
                progress(new("launcher", 0, 1));
                string relative = Path.GetRelativePath(root, launcher.CopyInto(root));
                cancellation.ThrowIfCancellationRequested();
                CheckDestination(destination);
                // Only an empty destination is removed, immediately before the rename.
                if (Directory.Exists(destination)) Directory.Delete(destination, recursive:false);
                // (an antivirus that still reads what was just unpacked refuses the move for a while: tried again, then copied.
                // From here on it is not cancelled: half a copy would be in the way of the next try)
                InstallFiles.Move(root, destination);
                return relative;
            }, cancellation);
            progress(new("complete", 1, 1));
            return new(destination, Path.Combine(destination, relativeLauncher), false);
        }
        finally
        {
            held.Dispose();
            // work is a fresh GUID child of the user-selected parent; never clean the destination.
            if (IsWork(work, destination))
                await Task.Run(() => { try { Directory.Delete(work, recursive:true); } catch (IOException error) { Trace.WriteLine(error); } catch (UnauthorizedAccessException error) { Trace.WriteLine(error); } });
        }
    }

    /// <summary>a download's own folder beside the destination. Compared as folders: a drive itself, D:\, has its separator already,
    /// and with another one put behind it the archive stayed there after each install.</summary>
    internal static bool IsWork(string work, string destination) =>
        string.Equals(Path.GetDirectoryName(Path.GetFullPath(work)), Path.GetDirectoryName(destination), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
        && Path.GetFileName(work).StartsWith(WorkName, StringComparison.Ordinal);

    const string WorkName = ".OpenSmash-download-", HeldName = "in-use";

    // A launcher that was ended in the middle of a download (a power cut, the task manager) leaves up to a gigabyte behind, in a folder
    // that starts with a dot. Only folders with this exact kind of name are cleared, and none that another launcher still works in.
    static void ClearLeftovers(string parent)
    {
        foreach (string left in Directory.EnumerateDirectories(parent, WorkName + "*").ToArray())
            try
            {
                if (!Guid.TryParseExact(Path.GetFileName(left)[WorkName.Length..], "N", out _) || (File.GetAttributes(left) & FileAttributes.ReparsePoint) != 0) continue;
                string mark = Path.Combine(left, HeldName);
                if (File.Exists(mark)) using (new FileStream(mark, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }   // (refused while it is in use)
                else if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(left) < TimeSpan.FromDays(1)) continue;               // (an older launcher's, which had no mark)
                Directory.Delete(left, recursive: true);
            }
            catch (IOException error) { Trace.WriteLine(error); }
            catch (UnauthorizedAccessException error) { Trace.WriteLine(error); }
    }

    static void CheckDestination(string destination)
    {
        if (File.Exists(destination) || Directory.Exists(destination) &&
            ((File.GetAttributes(destination) & FileAttributes.ReparsePoint) != 0 || Directory.EnumerateFileSystemEntries(destination).Any()))
            throw new IOException("An OpenSmash folder with other files already exists here. Choose another location, or use an existing OpenSmash project.");
    }

    /// <summary>A connection that says nothing for this long is given up (the client's own limit is for the whole download).</summary>
    public TimeSpan Silence { get; init; } = TimeSpan.FromSeconds(60);

    async Task Download(BootstrapSource source, string archive, Action<BootstrapProgress> progress, CancellationToken cancellation)
    {
        using var quiet = CancellationTokenSource.CreateLinkedTokenSource(cancellation); quiet.CancelAfter(Silence);
        var ct = quiet.Token;
        using var request = new HttpRequestMessage(HttpMethod.Get, source.ArchiveUrl);
        request.Headers.UserAgent.ParseAdd("OpenSmash-Setup/1.0");
        using var response = await Downloads.Within(c => client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, c), ct);
        response.EnsureSuccessStatusCode();
        long total = response.Content.Headers.ContentLength ?? -1, expected = total >= 0 ? total : source.Size;
        if (total > MaxDownload) throw new InvalidDataException("The project download is unexpectedly large.");
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        await using var output = new FileStream(archive, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[81920]; long done = 0; var clock = Stopwatch.StartNew();
        progress(new("download", 0, expected));
        int read;
        while ((read = await Downloads.Within(c => input.ReadAsync(buffer, c).AsTask(), ct)) > 0)
        {
            done += read; quiet.CancelAfter(Silence);
            if (done > MaxDownload) throw new InvalidDataException("The project download is unexpectedly large.");
            await output.WriteAsync(buffer.AsMemory(0, read), ct); hash.AppendData(buffer.AsSpan(0, read));
            if (clock.ElapsedMilliseconds >= 100) { progress(new("download", done, expected)); clock.Restart(); }
        }
        if (total >= 0 && total != done) throw new InvalidDataException("The download was interrupted. Try again.");
        progress(new("verify", done, done));
        string actual = Convert.ToHexString(hash.GetHashAndReset());
        if (!actual.Equals(source.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The download does not match this release's checksum. Nothing was installed. Try again.");
    }

    static string Extract(string archive, string destination, Action<BootstrapProgress> progress, CancellationToken ct)
    {
        Directory.CreateDirectory(destination);
        string boundary = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        using var zip = ZipFile.OpenRead(archive);
        if (zip.Entries.Count > 250_000) throw new InvalidDataException("The archive contains too many files.");
        long expanded = 0, done = 0; var clock = Stopwatch.StartNew();
        // (0.6.5) The project's tests\ stays in the archive: nothing a player runs reads it, the Windows update leaves it out too, and
        // an antivirus that refused one of its files (tests\desktop\NativeWindowChecks.cs) ended the whole first install.
        // Only the project's own folder of that name, not another one deeper in it.
        string top = zip.Entries.Count == 0 ? "" : zip.Entries[0].FullName.Replace('\\', '/').Split('/')[0] + "/";
        string tests = zip.Entries.All(e => e.FullName.Replace('\\', '/').StartsWith(top, StringComparison.Ordinal)) ? top + "tests/" : "tests/";
        progress(new("extract", 0, zip.Entries.Count));
        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            string name = entry.FullName.Replace('\\', '/');
            if (name.StartsWith('/') || name.Split('/').Any(p => p == ".." || p.Contains(':')) || ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000 || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("The download contains an unsafe archive entry.");
            string path = Path.GetFullPath(Path.Combine(destination, name));
            if (!path.StartsWith(boundary, comparison)) throw new InvalidDataException("The download contains an unsafe archive path.");
            expanded = checked(expanded + entry.Length);
            if (expanded > MaxExpanded) throw new InvalidDataException("The expanded project is unexpectedly large.");
            if (name.StartsWith(tests, StringComparison.OrdinalIgnoreCase)) { }
            else if (name.EndsWith('/')) Directory.CreateDirectory(path);
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var input = entry.Open();
                using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                byte[] buffer = new byte[81920]; int count;
                while ((count = input.Read(buffer, 0, buffer.Length)) > 0) { ct.ThrowIfCancellationRequested(); output.Write(buffer, 0, count); }
                if (!OperatingSystem.IsWindows())
                {
                    var mode = (UnixFileMode)((entry.ExternalAttributes >> 16) & 0x1ff);
                    if (mode != 0) File.SetUnixFileMode(path, mode);
                }
            }
            done++;
            if (clock.ElapsedMilliseconds >= 100) { progress(new("extract", done, zip.Entries.Count)); clock.Restart(); }
        }
        progress(new("extract", done, zip.Entries.Count));
        string root = Project.IsProject(destination) ? destination : Directory.GetDirectories(destination) is [var only] && Directory.GetFiles(destination).Length == 0 ? only : "";
        if(root!=""&&Project.IsProject(root)&&File.Exists(Path.Combine(root,"tools","recomp.py"))&&File.Exists(Project.InstallerIn(root)))ProjectLayout.Normalize(root);
        if (root == "" || !Project.IsProject(root) || !File.Exists(Path.Combine(root, "tools", "recomp.py")) || !File.Exists(Project.InstallerIn(root)) || !File.Exists(Path.Combine(root, "tools/linux/install.sh")) || !File.Exists(Path.Combine(root, "tools/mac/install.sh")))
            throw new InvalidDataException("The download does not contain a complete OpenSmash project. Nothing was installed.");
        return root;
    }
}
