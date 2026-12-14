using EntKube.Web.Services;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// Someone registering a cluster that already runs hands over a kubeconfig and picks one of its
/// contexts. Everything the form asks for that the context can answer is filled in from it, and
/// follows the choice when they pick another context — but never over something they typed.
/// </summary>
public class ClusterRegistrationDraftTests
{
    private static readonly DateTime DevExpiry = new(2031, 5, 17, 10, 30, 0, DateTimeKind.Utc);

    private static readonly KubeconfigSelection Dev =
        new("yaml", "dev", "https://k8s.dev.example.com:6443", DevExpiry);

    private static readonly KubeconfigSelection Production =
        new("yaml", "production", "https://k8s.prod.example.com:6443");

    [Fact]
    public void Choose_AContext_FillsInEverythingTheContextKnows()
    {
        // Arrange
        ClusterRegistrationDraft draft = new();

        // Act
        draft.Choose(Dev);

        // Assert — the name, the API server, the context and the day the credential ends.
        draft.Name.Should().Be("dev");
        draft.ApiServerUrl.Should().Be("https://k8s.dev.example.com:6443");
        draft.ContextName.Should().Be("dev");
        draft.KubeconfigExpiresAt.Should().Be(new DateTime(2031, 5, 17));
        draft.IsComplete.Should().BeTrue();
    }

    [Fact]
    public void Choose_AnotherContext_ReplacesWhatTheFirstOneFilledIn()
    {
        // The values came from the first context, not from the person, so they follow the choice.
        ClusterRegistrationDraft draft = new();
        draft.Choose(Dev);

        draft.Choose(Production);

        draft.Name.Should().Be("production");
        draft.ApiServerUrl.Should().Be("https://k8s.prod.example.com:6443");
        draft.ContextName.Should().Be("production");
        draft.KubeconfigExpiresAt.Should().BeNull("the production context signs in with a token, which has no end date to read");
    }

    [Fact]
    public void Choose_AnotherContext_KeepsANameAndExpiryThePersonTyped()
    {
        ClusterRegistrationDraft draft = new();
        draft.Choose(Dev);
        draft.Name = "prod-eu-1";
        draft.KubeconfigExpiresAt = new DateTime(2030, 1, 1);

        draft.Choose(Production);

        draft.Name.Should().Be("prod-eu-1");
        draft.KubeconfigExpiresAt.Should().Be(new DateTime(2030, 1, 1));
        draft.ApiServerUrl.Should().Be("https://k8s.prod.example.com:6443", "the API server always belongs to the context");
    }

    [Fact]
    public void Choose_Nothing_TakesBackWhatTheContextFilledIn()
    {
        // Choosing a different kubeconfig clears the selection; what it had filled in goes with it.
        ClusterRegistrationDraft draft = new();
        draft.Choose(Dev);

        draft.Choose(null);

        draft.Name.Should().BeEmpty();
        draft.ApiServerUrl.Should().BeEmpty();
        draft.ContextName.Should().BeEmpty();
        draft.KubeconfigExpiresAt.Should().BeNull();
        draft.IsComplete.Should().BeFalse();
    }
}
