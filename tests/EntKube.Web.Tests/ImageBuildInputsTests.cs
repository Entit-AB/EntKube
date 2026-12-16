using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// The image is built from what the Dockerfile copies in, and it copies <c>src/</c>. A project in
/// the web application's build that reads a file from anywhere else — the API client embeds the
/// committed OpenAPI document from <c>docs/openapi/</c> — builds on every laptop and in CI, and
/// fails only when the image is built, because only there is the file missing.
///
/// <para>So this walks the web application's project references, the way the build does, collects
/// every file a project names outside <c>src/</c>, and requires the Dockerfile to copy each one.</para>
/// </summary>
public class ImageBuildInputsTests
{
    private static readonly string Root = ApiDocumentSnapshotTests.RepoRoot();

    /// <summary>Every project the web application's build compiles, found the way MSBuild finds them.</summary>
    private static IReadOnlyList<string> ProjectsInTheWebBuild()
    {
        HashSet<string> seen = new(StringComparer.Ordinal);
        Queue<string> pending = new([Path.Combine(Root, "src", "EntKube.Web", "EntKube.Web.csproj")]);

        while (pending.Count > 0)
        {
            string project = Path.GetFullPath(pending.Dequeue());

            if (!seen.Add(project))
            {
                continue;
            }

            foreach (string reference in Includes(project, "ProjectReference"))
            {
                pending.Enqueue(reference);
            }
        }

        return [.. seen];
    }

    /// <summary>The full paths a project names in items of <paramref name="itemType"/>.</summary>
    private static IEnumerable<string> Includes(string project, string itemType)
    {
        string directory = Path.GetDirectoryName(project)!;

        return XDocument.Load(project).Descendants()
            .Where(e => e.Name.LocalName == itemType)
            .Select(e => (string?)e.Attribute("Include"))
            .OfType<string>()
            .Where(include => !include.Contains('*') && !include.Contains("$("))
            .Select(include => Path.GetFullPath(Path.Combine(directory, include.Replace('\\', '/'))));
    }

    /// <summary>The sources of the Dockerfile's COPY lines that copy from the build context.</summary>
    private static IReadOnlyList<string> Copied() =>
    [
        .. from line in File.ReadAllLines(Path.Combine(Root, "Dockerfile"))
           let match = Regex.Match(line, @"^\s*COPY\s+(?!--from)(?:--\S+\s+)*(\S+)\s+\S+\s*$")
           where match.Success
           select Path.GetFullPath(Path.Combine(Root, match.Groups[1].Value)).TrimEnd('/'),
    ];

    [Fact]
    public void Every_file_the_web_build_reads_from_outside_src_is_copied_into_the_image()
    {
        string src = Path.Combine(Root, "src") + Path.DirectorySeparatorChar;
        IReadOnlyList<string> projects = ProjectsInTheWebBuild();
        IReadOnlyList<string> copied = Copied();

        List<string> outside =
        [
            .. from project in projects
               from itemType in new[] { "EmbeddedResource", "Content", "None", "Compile" }
               from file in Includes(project, itemType)
               where !file.StartsWith(src, StringComparison.Ordinal)
               select Path.GetRelativePath(Root, file),
        ];

        List<string> missing =
        [
            .. outside.Where(file =>
                !copied.Any(source =>
                    Path.Combine(Root, file) == source
                    || Path.Combine(Root, file).StartsWith(source + Path.DirectorySeparatorChar, StringComparison.Ordinal))),
        ];

        missing.Should().BeEmpty(
            "the image build copies only what the Dockerfile names, so a file read from outside "
            + "src/ builds everywhere except the image. Add a COPY line for it.");
    }

    /// <summary>
    /// The walk must reach past the first project, or the check above would pass by looking at
    /// nothing. The web application's own client and contracts are two references away at most.
    /// </summary>
    [Fact]
    public void The_walk_reaches_the_projects_the_web_application_references()
    {
        IReadOnlyList<string> names = [.. ProjectsInTheWebBuild().Select(Path.GetFileNameWithoutExtension).OfType<string>()];

        names.Should().Contain(["EntKube.Web", "EntKube.Web.Client", "EntKube.Contracts"]);
        Copied().Should().Contain(Path.Combine(Root, "src"), "the Dockerfile's COPY lines must be read too");
    }
}
