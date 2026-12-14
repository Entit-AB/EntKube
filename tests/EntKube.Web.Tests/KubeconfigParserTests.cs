using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using EntKube.Web.Services;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// A kubeconfig file contains clusters, users, and contexts. When a user pastes
/// or uploads a kubeconfig, we need to parse it and present the available contexts
/// so they can choose which cluster to register.
/// </summary>
public class KubeconfigParserTests
{
    internal const string SingleContextKubeconfig = """
        apiVersion: v1
        kind: Config
        clusters:
        - cluster:
            server: https://k8s.prod.example.com:6443
            certificate-authority-data: LS0tLS1C...
          name: prod-cluster
        contexts:
        - context:
            cluster: prod-cluster
            user: admin-user
            namespace: default
          name: prod-context
        current-context: prod-context
        users:
        - name: admin-user
          user:
            token: secret-token-123
        """;

    internal const string MultiContextKubeconfig = """
        apiVersion: v1
        kind: Config
        clusters:
        - cluster:
            server: https://k8s.dev.example.com:6443
          name: dev-cluster
        - cluster:
            server: https://k8s.staging.example.com:6443
          name: staging-cluster
        - cluster:
            server: https://k8s.prod.example.com:6443
          name: prod-cluster
        contexts:
        - context:
            cluster: dev-cluster
            user: dev-user
          name: dev
        - context:
            cluster: staging-cluster
            user: staging-user
          name: staging
        - context:
            cluster: prod-cluster
            user: prod-user
          name: production
        current-context: dev
        users:
        - name: dev-user
          user:
            token: dev-token
        - name: staging-user
          user:
            token: staging-token
        - name: prod-user
          user:
            token: prod-token
        """;

    [Fact]
    public void ParseContexts_SingleContext_ReturnsOneEntry()
    {
        // A kubeconfig with one context should return that context
        // with its name and the referenced cluster's server URL.

        List<KubeconfigContext> contexts = KubeconfigParser.ParseContexts(SingleContextKubeconfig);

        contexts.Should().HaveCount(1);
        contexts[0].Name.Should().Be("prod-context");
        contexts[0].ClusterServer.Should().Be("https://k8s.prod.example.com:6443");
    }

    [Fact]
    public void ParseContexts_MultipleContexts_ReturnsAll()
    {
        // When multiple contexts exist, the user must choose.

        List<KubeconfigContext> contexts = KubeconfigParser.ParseContexts(MultiContextKubeconfig);

        contexts.Should().HaveCount(3);
        contexts.Select(c => c.Name).Should().Contain(["dev", "staging", "production"]);
    }

    [Fact]
    public void ParseContexts_ResolvesServerUrlFromClusterReference()
    {
        // Each context references a cluster by name — we resolve that
        // to the actual server URL so the user sees something meaningful.

        List<KubeconfigContext> contexts = KubeconfigParser.ParseContexts(MultiContextKubeconfig);

        KubeconfigContext dev = contexts.First(c => c.Name == "dev");
        dev.ClusterServer.Should().Be("https://k8s.dev.example.com:6443");

        KubeconfigContext prod = contexts.First(c => c.Name == "production");
        prod.ClusterServer.Should().Be("https://k8s.prod.example.com:6443");
    }

    [Fact]
    public void ParseContexts_IdentifiesCurrentContext()
    {
        // The current-context field tells us which context is active by default.

        List<KubeconfigContext> contexts = KubeconfigParser.ParseContexts(MultiContextKubeconfig);

        contexts.First(c => c.Name == "dev").IsCurrent.Should().BeTrue();
        contexts.First(c => c.Name == "staging").IsCurrent.Should().BeFalse();
    }

    [Fact]
    public void ParseContexts_EmptyOrInvalidYaml_ReturnsEmptyList()
    {
        // Invalid input should not throw — just return empty.

        KubeconfigParser.ParseContexts("").Should().BeEmpty();
        KubeconfigParser.ParseContexts("not: valid: kubeconfig").Should().BeEmpty();
        KubeconfigParser.ParseContexts("random text").Should().BeEmpty();
    }

    [Fact]
    public void ParseContexts_MissingClusterReference_SkipsContext()
    {
        // If a context references a cluster that doesn't exist in the file, skip it.

        string brokenConfig = """
            apiVersion: v1
            kind: Config
            clusters: []
            contexts:
            - context:
                cluster: nonexistent
                user: someone
              name: orphan-context
            current-context: orphan-context
            users: []
            """;

        List<KubeconfigContext> contexts = KubeconfigParser.ParseContexts(brokenConfig);

        contexts.Should().BeEmpty();
    }

    [Fact]
    public void ParseContexts_UserWithAClientCertificate_SaysWhenThatCertificateExpires()
    {
        // An admin kubeconfig usually signs in with a client certificate, and that certificate
        // has an end date. We read it, so the person registering the cluster does not have to
        // look it up and type it in.

        DateTimeOffset expires = new(2031, 5, 17, 10, 30, 0, TimeSpan.Zero);

        List<KubeconfigContext> contexts = KubeconfigParser.ParseContexts(KubeconfigWithClientCertificate(expires));

        contexts.Should().ContainSingle();
        contexts[0].CredentialExpiresAt.Should().Be(expires.UtcDateTime);
    }

    [Fact]
    public void ParseContexts_UserWithAToken_HasNoExpiryToReport()
    {
        // A token carries no end date we can read, so nothing is claimed about it.

        List<KubeconfigContext> contexts = KubeconfigParser.ParseContexts(SingleContextKubeconfig);

        contexts[0].CredentialExpiresAt.Should().BeNull();
    }

    [Fact]
    public void ParseContexts_UnreadableClientCertificate_StillListsTheContext()
    {
        // A certificate we cannot read costs us the expiry date, never the context itself.

        string kubeconfig = SingleContextKubeconfig.Replace("token: secret-token-123", "client-certificate-data: bm90LWEtY2VydA==");

        List<KubeconfigContext> contexts = KubeconfigParser.ParseContexts(kubeconfig);

        contexts.Should().ContainSingle();
        contexts[0].CredentialExpiresAt.Should().BeNull();
    }

    /// <summary>
    /// A one-context kubeconfig whose user signs in with a client certificate ending at the given moment.
    /// </summary>
    internal static string KubeconfigWithClientCertificate(DateTimeOffset expires, string contextName = "cert-context")
    {
        using RSA rsa = RSA.Create(2048);
        CertificateRequest request = new("CN=kubernetes-admin", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 certificate = request.CreateSelfSigned(expires.AddYears(-1), expires);
        string certificateData = Convert.ToBase64String(Encoding.ASCII.GetBytes(certificate.ExportCertificatePem()));

        return $"""
            apiVersion: v1
            kind: Config
            clusters:
            - cluster:
                server: https://k8s.cert.example.com:6443
              name: cert-cluster
            contexts:
            - context:
                cluster: cert-cluster
                user: cert-admin
              name: {contextName}
            current-context: {contextName}
            users:
            - name: cert-admin
              user:
                client-certificate-data: {certificateData}
            """;
    }
}
