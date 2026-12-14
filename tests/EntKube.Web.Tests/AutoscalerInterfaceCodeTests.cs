using System.Security.Cryptography;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// The code EntKube speaks to a cluster autoscaler with is made from a description
/// (<c>externalgrpc.proto</c>) by a tool. That tool crashed on the arm64 runner and stopped
/// the image from being built, so the code is checked in and the build does not run the
/// tool. These tests keep it that way, and notice when the description and the code part.
/// </summary>
public class AutoscalerInterfaceCodeTests
{
    private const string Web = "../../../../../src/EntKube.Web";

    /// <summary>The description the checked-in code was made from, by its SHA-256.</summary>
    private const string MadeFrom = "87dad1a7c08840a23027babb84004f231050734de50cfa090272181668afb47b";

    [Fact]
    public void BuildingEntKube_RunsNoToolThatMakesCodeFromADescription()
    {
        // Arrange
        string project = File.ReadAllText(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, Web, "EntKube.Web.csproj")));

        // Act: every line that would hand a description to the tool.
        List<string> handedOver = [.. project.Split('\n').Where(line => line.TrimStart().StartsWith("<Protobuf ", StringComparison.Ordinal))];

        // Assert
        handedOver.Should().BeEmpty(
            "protoc crashed on the arm64 runner and the arm64 image was not built; the code is checked in under Services/BareMetal/Protos/Generated instead");
    }

    [Fact]
    public void TheCheckedInCode_WasMadeFromTheDescriptionAsItIsNow()
    {
        // Arrange
        string protos = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, Web, "Services/BareMetal/Protos"));

        // Act
        string description = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(protos, "externalgrpc.proto"))));

        // Assert: the description is the one the code was made from, and both files are there.
        description.Should().Be(MadeFrom,
            "the description changed, so the code under Generated/ has to be made again; Protos/README.md says how");

        foreach (string file in new[] { "Externalgrpc.cs", "ExternalgrpcGrpc.cs" })
        {
            string code = File.ReadAllText(Path.Combine(protos, "Generated", file));
            code.Should().Contain("source: Services/BareMetal/Protos/externalgrpc.proto");
        }
    }
}
