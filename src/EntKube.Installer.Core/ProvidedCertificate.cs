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
    /// A short mark that is different for every certificate. Used to notice that the installed one
    /// was replaced, so that Caddy is started again and picks the new one up.
    /// </summary>
    public static string Fingerprint(string certificatePem)
    {
        using X509Certificate2 certificate = X509Certificate2.CreateFromPem(certificatePem);
        return certificate.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant();
    }
}
