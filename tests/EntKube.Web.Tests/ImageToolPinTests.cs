using FluentAssertions;
using Xunit;

namespace EntKube.Web.Tests;

/// <summary>
/// The command-line tools baked into the image (helm, clusterctl, talosctl) are named by version
/// in the Dockerfile, never looked up while the image is being built.
///
/// <para>
/// Build 436 failed on exactly that: the amd64 image asked GitHub's public API which clusterctl
/// release is the latest, and GitHub answered 403, the limit for anonymous callers on an address
/// shared by every runner. Nothing in the change being built had anything to do with it.
/// </para>
///
/// <para>
/// The second cost is quieter. "Latest" moved to a new minor release the day before that build,
/// so two images built from the same commit a day apart would have carried different tools.
/// </para>
/// </summary>
public class ImageToolPinTests
{
    private static string RepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);

        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "charts")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate the repository root.");
    }

    [Fact]
    public void TheImage_NeverAsksWhichReleaseIsTheLatest_WhileItIsBuilt()
    {
        // Arrange — the management plane's Dockerfile, as text.
        string dockerfile = File.ReadAllText(Path.Combine(RepoRoot(), "Dockerfile"));

        // Assert — no call to a release API, and no "latest" download address.
        dockerfile.Should().NotContain("api.github.com", "an anonymous API call is rate limited per runner address and fails the build");
        dockerfile.Should().NotContain("releases/latest", "a tool that follows 'latest' changes under an unchanged commit");
    }

    [Fact]
    public void Clusterctl_IsNamedByVersion()
    {
        // Arrange
        string dockerfile = File.ReadAllText(Path.Combine(RepoRoot(), "Dockerfile"));

        // Assert — the argument has a default, so a plain build needs no lookup.
        dockerfile.Should().MatchRegex(@"ARG CLUSTERCTL_VERSION=v\d+\.\d+\.\d+");
    }
}
