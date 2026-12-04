using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace EntKube.Installer;

/// <summary>
/// Looks over a certificate a site has handed in, before it is installed.
///
/// A certificate that is wrong does not stop the install. Caddy starts, the app starts, and the
/// first sign anything is off is a browser warning — or, for the image cache, a cluster that
/// refuses to pull. On an air-gapped site that is found out a long way from the person who chose
/// the file, so everything that can be checked from the file is checked here, up front.
/// </summary>
public static class ProvidedCertificate
{
    /// <summary>
    /// Says what is wrong with the certificate for this install, or nothing when it will do.
    ///
    /// <paramref name="keyPem"/> may be left out when only the certificate is at hand — which is
    /// the case when checking one that is already installed against a name added later.
    /// </summary>
    public static string? Problem(
        string certificatePem, string? keyPem, IReadOnlyList<string> hostnames, DateTimeOffset now)
    {
        // First, is it a certificate at all. The file may hold several — the server's own, then
        // the authorities that vouch for it — and the first one is the server's.

        X509Certificate2 certificate;

        try
        {
            certificate = X509Certificate2.CreateFromPem(certificatePem);
        }
        catch (CryptographicException)
        {
            return "The certificate file does not contain a certificate. It should be PEM text, "
                + "beginning with -----BEGIN CERTIFICATE-----.";
        }

        using (certificate)
        {
            // Then, does the key go with it. A key from another certificate looks just as valid
            // on its own; only putting the two together shows the mismatch.

            if (keyPem is not null)
            {
                if (keyPem.Contains("ENCRYPTED", StringComparison.Ordinal))
                {
                    return "The key file is protected by a passphrase. Caddy starts unattended and "
                        + "cannot be asked for one — supply the key without a passphrase.";
                }

                try
                {
                    using X509Certificate2 paired = X509Certificate2.CreateFromPem(certificatePem, keyPem);
                }
                catch (Exception ex) when (ex is CryptographicException or ArgumentException)
                {
                    return "The key file is not the private key for this certificate. It should be "
                        + "PEM text, and the key the certificate was issued for.";
                }
            }

            // Is it in date today.

            if (certificate.NotAfter.ToUniversalTime() < now.UtcDateTime)
            {
                return $"The certificate expired on {certificate.NotAfter.ToUniversalTime():yyyy-MM-dd}.";
            }

            if (certificate.NotBefore.ToUniversalTime() > now.UtcDateTime)
            {
                return $"The certificate is not valid until {certificate.NotBefore.ToUniversalTime():yyyy-MM-dd}.";
            }

            // And is it for the names this server answers to — every one of them. With an image
            // cache there are two, and a certificate for only the first leaves the cache with
            // nothing to show a cluster.

            List<string> uncovered = hostnames.Where(name => !certificate.MatchesHostname(name)).ToList();

            if (uncovered.Count > 0)
            {
                return $"The certificate does not cover {string.Join(" or ", uncovered)}. It has to "
                    + "name every hostname this server answers to, or be a wildcard for their domain.";
            }
        }

        return null;
    }

    /// <summary>
    /// The authority a certificate file brings with it, when it brings one.
    ///
    /// A "full chain" file holds the server's certificate first and then whoever issued it, and
    /// those later ones are the authority. A certificate that vouches for itself has nobody behind
    /// it, so trusting it means trusting it directly. A server certificate on its own says nothing
    /// about who to trust, and gives nothing.
    /// </summary>
    public static string? AuthorityFrom(string certificatePem)
    {
        X509Certificate2Collection all = Read(certificatePem);

        if (all.Count == 0)
        {
            return null;
        }

        if (all.Count > 1)
        {
            return string.Concat(all.Skip(1).Select(issuer => issuer.ExportCertificatePem() + "\n"));
        }

        bool vouchesForItself = all[0].SubjectName.RawData.AsSpan().SequenceEqual(all[0].IssuerName.RawData);

        return vouchesForItself ? all[0].ExportCertificatePem() + "\n" : null;
    }

    /// <summary>
    /// Says what is wrong with an authority's certificate for this server certificate, or nothing
    /// when the authority really is the one behind it.
    ///
    /// The authority's certificate is passed on to every registry that pulls from the image cache,
    /// so that they trust the cache. One that did not issue the server's certificate would be
    /// passed on all the same, look as if trust had been arranged, and leave every pull failing.
    /// </summary>
    public static string? AuthorityProblem(string certificatePem, string authorityPem)
    {
        X509Certificate2Collection authorities = Read(authorityPem);

        if (authorities.Count == 0)
        {
            return "The authority file does not contain a certificate. It should be PEM text, "
                + "beginning with -----BEGIN CERTIFICATE-----.";
        }

        X509Certificate2Collection served = Read(certificatePem);

        if (served.Count == 0)
        {
            return "The certificate file does not contain a certificate. It should be PEM text, "
                + "beginning with -----BEGIN CERTIFICATE-----.";
        }

        X509Certificate2 server = served[0];

        // A certificate that vouches for itself is trusted by being handed over as it is.

        if (authorities.Any(authority => authority.RawData.AsSpan().SequenceEqual(server.RawData)))
        {
            return null;
        }

        // Otherwise, follow the certificate back to whoever signed it, using only what the two
        // files hold — never this machine's own list of authorities, which the registries on the
        // far side do not share. One of the authorities handed in has to be on that path.

        using X509Chain chain = new();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(authorities);
        chain.ChainPolicy.ExtraStore.AddRange(served);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.VerificationFlags =
            X509VerificationFlags.AllowUnknownCertificateAuthority | X509VerificationFlags.IgnoreNotTimeValid;
        chain.Build(server);

        bool signedProperly = !chain.ChainStatus.Any(status => status.Status.HasFlag(X509ChainStatusFlags.NotSignatureValid));

        bool onThePath = chain.ChainElements.Skip(1).Any(element =>
            authorities.Any(authority => authority.RawData.AsSpan().SequenceEqual(element.Certificate.RawData)));

        return signedProperly && onThePath
            ? null
            : "The authority certificate did not issue this server's certificate, so handing it to a "
              + "registry would not make the registry trust this server. It should be the certificate "
              + $"of {server.GetNameInfo(X509NameType.SimpleName, forIssuer: true)}, or of the authority above it.";
    }

    /// <summary>
    /// Decides whether to go on talking to a server, given what this machine made of its
    /// certificate and the authority the site handed the installer.
    ///
    /// This machine's own verdict comes first: a certificate it trusts is accepted, with or
    /// without an authority of ours. Where its only complaint is that it does not know who vouches
    /// for the certificate, the installed authority is allowed to answer that one question. Any
    /// other complaint — above all, a certificate for a different hostname — stays a refusal,
    /// because knowing the authority says nothing about whether this is the right server.
    /// </summary>
    public static bool Accepts(
        SslPolicyErrors complaints,
        X509Certificate2? served,
        X509Certificate2Collection? sentAlong,
        string? authorityPem)
    {
        if (complaints == SslPolicyErrors.None)
        {
            return true;
        }

        if (complaints != SslPolicyErrors.RemoteCertificateChainErrors || served is null || authorityPem is null)
        {
            return false;
        }

        X509Certificate2Collection authorities = Read(authorityPem);

        if (authorities.Count == 0)
        {
            return false;
        }

        // Follow the certificate back to whoever signed it, trusting only the installed authority
        // at the end of that road. Dates are checked here too; an expired certificate is refused.

        using X509Chain chain = new();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(authorities);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;

        if (sentAlong is not null)
        {
            chain.ChainPolicy.ExtraStore.AddRange(sentAlong);
        }

        return chain.Build(served);
    }

    private static X509Certificate2Collection Read(string pem)
    {
        X509Certificate2Collection certificates = [];

        try
        {
            certificates.ImportFromPem(pem);
        }
        catch (CryptographicException)
        {
            // Not PEM at all. An empty collection says the same thing.
        }

        return certificates;
    }

    /// <summary>
    /// A short mark that is different for every certificate. Used to notice that the installed one
    /// was replaced, so that Caddy is started again and picks the new one up.
    /// </summary>
    public static string Fingerprint(string certificatePem)
    {
        using X509Certificate2 certificate = X509Certificate2.CreateFromPem(certificatePem);
        return certificate.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant();
    }
}
