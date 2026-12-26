using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenSmash.Core;

// Size: the archive's bytes, for how far the download is. GitHub does not say them for an archive of a commit.
public sealed record BootstrapSource(string Repository, string Revision, string ArchiveUrl, string Sha256, long Size = -1)
{
    public static BootstrapSource Bundled()
    {
        using var stream = typeof(BootstrapSource).Assembly.GetManifestResourceStream("BootstrapSource.json")!;
        var source = JsonSerializer.Deserialize<BootstrapSource>(stream) ?? throw new InvalidDataException("Release download information is missing.");
        source.Validate(); return source;
    }

    /// <summary>what a first start downloads: the latest release's sources, so that the setup can take that release's prebuilt
    /// runtime. (0.6.4) a pre-release's launcher fetches its own release's, so launcher and files are one version (a newer one is
    /// then an update like any other); taken back since: the newest it may have. Never an older one than this launcher, on no
    /// system: 0.6.4-rc.1 put v0.6.3's files beside itself. GitHub not answering is an error that the player reads.</summary>
    public static async Task<(BootstrapSource Source, Release Release)> ToInstall(CancellationToken cancellation)
    {
        var release = await ReleaseToInstall(cancellation);
        return (Of(release), release);
    }

    internal static async Task<Release> ReleaseToInstall(CancellationToken cancellation)
    {
        var me = Updater.Current;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        var release = (Updater.IsPreRelease(me) ? await Releases.OwnAsync(limit.Token) : null) ?? await Releases.LatestAsync(Updater.Channel(null), limit.Token);
        if (release == null || me > release.Version)
            throw new InvalidOperationException(OpenSmash.Launcher.UiLocale.Format("OpenSmash {0} is no longer published. Download the current version from GitHub.", me));
        return release;
    }

    internal static BootstrapSource Of(Release release)
    {
        // (the file the release lists with its SHA-256, never GitHub's own archive of the commit, which has none)
        if (release.Source is not { Url: { } url } file) throw new InvalidDataException("The release does not say how to check its files. Nothing was installed.");
        var source = new BootstrapSource(Releases.Repo, release.Commit, url, file.Sha256);
        source.Validate(); return source;
    }

    public void Validate()
    {
        if (!Regex.IsMatch(Repository, @"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$") || !Regex.IsMatch(Revision, @"^[a-fA-F0-9]{40,64}$"))
            throw new InvalidDataException("The release has invalid source version information.");
        if (!Uri.TryCreate(ArchiveUrl, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.Host is not ("github.com" or "codeload.github.com") ||
            !uri.AbsolutePath.StartsWith("/" + Repository + "/", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The release download must come from its GitHub repository.");
        if (!Regex.IsMatch(Sha256 ?? "", @"^[a-fA-F0-9]{64}$"))
            throw new InvalidDataException("The release source checksum is invalid.");
    }
}
