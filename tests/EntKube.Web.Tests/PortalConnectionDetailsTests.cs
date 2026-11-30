using AngleSharp.Dom;
using Bunit;
using EntKube.Web.Components.Pages.Portal;
using EntKube.Web.Services;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// The credentials a customer sees under one of their app's services in the portal: the keys the
/// app's Kubernetes Secret receives, so they can check them against what the app is using.
///
/// <para>Passwords, secret keys and URLs that carry a password stay masked until asked for, as
/// a database's password does. A value the platform does not show — a shared admin password, or
/// one that does not exist yet — is said to be missing, never shown as an empty string the app
/// would also have.</para>
/// </summary>
public class PortalConnectionDetailsTests : BunitContext
{
    private static AppConnection Connection(string? notice = null) => new(
        "shop-s3", "shop-ns",
        new Dictionary<string, string?>
        {
            ["STORAGE_BUCKET"] = "shop",
            ["STORAGE_SECRET_KEY"] = "SK-hidden",
            ["STORAGE_ACCESS_KEY"] = null,
        },
        notice);

    private IRenderedComponent<PortalConnectionDetails> Shown(AppConnection? connection) =>
        Render<PortalConnectionDetails>(p => p.Add(c => c.Load, () => Task.FromResult(connection)));

    private static IElement Row(IRenderedComponent<PortalConnectionDetails> cut, string key) =>
        cut.Find($"[data-key='{key}']");

    [Fact]
    public void Names_the_secret_and_its_namespace()
    {
        IRenderedComponent<PortalConnectionDetails> cut = Shown(Connection());

        cut.Markup.Should().Contain("shop-s3").And.Contain("shop-ns");
    }

    [Fact]
    public void A_value_that_is_not_secret_is_shown_as_it_is()
    {
        Row(Shown(Connection()), "STORAGE_BUCKET").TextContent.Should().Contain("shop");
    }

    [Fact]
    public void A_secret_value_is_masked_until_it_is_revealed()
    {
        IRenderedComponent<PortalConnectionDetails> cut = Shown(Connection());

        Row(cut, "STORAGE_SECRET_KEY").TextContent.Should().NotContain("SK-hidden");

        Row(cut, "STORAGE_SECRET_KEY").QuerySelector("button[aria-label='Reveal STORAGE_SECRET_KEY']")!.Click();

        Row(cut, "STORAGE_SECRET_KEY").TextContent.Should().Contain("SK-hidden");
    }

    [Fact]
    public void A_value_that_is_not_shown_says_so_and_offers_nothing_to_reveal()
    {
        IElement row = Row(Shown(Connection()), "STORAGE_ACCESS_KEY");

        row.TextContent.Should().Contain("not shown");
        row.QuerySelector("button").Should().BeNull();
    }

    [Fact]
    public void The_reason_a_value_is_missing_is_shown()
    {
        IRenderedComponent<PortalConnectionDetails> cut = Shown(Connection(notice: "The access key is not in the vault."));

        cut.Find("[data-test='connection-notice']").TextContent.Should().Contain("not in the vault");
    }

    [Fact]
    public void A_binding_that_is_not_this_apps_shows_nothing()
    {
        IRenderedComponent<PortalConnectionDetails> cut = Shown(null);

        cut.Find("[data-test='connection-unavailable']");
        cut.FindAll("[data-key]").Should().BeEmpty();
    }

    [Theory]
    [InlineData("REDIS_PASSWORD", true)]
    [InlineData("RABBITMQ_URL", true)]
    [InlineData("STORAGE_SECRET_KEY", true)]
    [InlineData("STORAGE_ACCESS_KEY", true)]
    [InlineData("REDIS_HOST", false)]
    [InlineData("STORAGE_ENDPOINT", false)]
    [InlineData("RABBITMQ_VHOST", false)]
    public void Which_keys_are_secret(string key, bool sensitive)
    {
        AppConnection.IsSensitive(key).Should().Be(sensitive);
    }
}
