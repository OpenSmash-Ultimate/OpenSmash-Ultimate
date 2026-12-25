using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenSmash.Core;

// Size: the archive's bytes, for how far the download is. GitHub does not say them for an archive of a commit.
public sealed record BootstrapSource(string Repository, string Revision, string ArchiveUrl, string Sha256 = "", long Size = -1)
{
    public static BootstrapSource Bundled()
    {
        using var stream = typeof(BootstrapSource).Assembly.GetManifestResourceStream("BootstrapSource.json")!;
        var source = JsonSerializer.Deserialize<BootstrapSource>(stream) ?? throw new InvalidDataException("Release download information is missing.");
        source.Validate(); return source;
    }

    /// <summary>what a first start downloads. Windows: the latest release's sources, as OpenSmash.exe's first start does, so
    /// the setup can take that release's prebuilt runtime. Elsewhere, and when no release can be read: the bundled one.</summary>
    public static async Task<(BootstrapSource Source, Release? Release)> ToInstall(CancellationToken cancellation)
    {
        if (OperatingSystem.IsWindows())
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                limit.CancelAfter(TimeSpan.FromSeconds(20));
                if (await Releases.LatestAsync("stable", limit.Token) is { } release) return (Of(release), release);
            }
            catch (Exception) when (!cancellation.IsCancellationRequested) { }
        return (Bundled(), null);
    }

    internal static BootstrapSource Of(Release release)
    {
        var source = new BootstrapSource(Releases.Repo, release.Commit, release.SourceZipUrl);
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
        if (Sha256.Length > 0 && !Regex.IsMatch(Sha256, @"^[a-fA-F0-9]{64}$"))
            throw new InvalidDataException("The release source checksum is invalid.");
    }
}
