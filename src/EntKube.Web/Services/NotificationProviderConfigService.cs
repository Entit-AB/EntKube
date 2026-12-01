using System.Text.Json;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.EntityFrameworkCore;
using MimeKit;
using EntKube.Web.Data;
using EntKube.Web.Data.Modules;

namespace EntKube.Web.Services;

/// <summary>
/// Reads and writes one tenant's notification provider rows.
///
/// <para>Every method takes the tenant explicitly. There is no "the SMTP provider" any more —
/// asking for one without saying whose would quietly hand back some other tenant's mail
/// credentials, so the parameter is required rather than optional.</para>
/// </summary>
public class NotificationProviderConfigService(IDbContextFactory<TelemetryDbContext> dbFactory)
{
    public async Task<NotificationProviderConfig?> GetAsync(
        Guid tenantId, NotificationProviderType type, CancellationToken ct = default)
    {
        using TelemetryDbContext db = dbFactory.CreateDbContext();
        return await db.NotificationProviderConfigs
            .FirstOrDefaultAsync(c => c.TenantId == tenantId && c.ProviderType == type, ct);
    }

    public async Task<List<NotificationProviderConfig>> GetAllAsync(
        Guid tenantId, CancellationToken ct = default)
    {
        using TelemetryDbContext db = dbFactory.CreateDbContext();
        return await db.NotificationProviderConfigs
            .Where(c => c.TenantId == tenantId)
            .ToListAsync(ct);
    }

    public async Task SaveAsync(
        Guid tenantId, NotificationProviderType type, string configJson, bool isEnabled,
        string? userId, CancellationToken ct = default)
    {
        using TelemetryDbContext db = dbFactory.CreateDbContext();
        NotificationProviderConfig? existing = await db.NotificationProviderConfigs
            .FirstOrDefaultAsync(c => c.TenantId == tenantId && c.ProviderType == type, ct);

        if (existing is null)
        {
            db.NotificationProviderConfigs.Add(new NotificationProviderConfig
            {
                TenantId = tenantId,
                ProviderType = type,
                ConfigurationJson = configJson,
                IsEnabled = isEnabled,
                UpdatedAt = DateTime.UtcNow,
                UpdatedByUserId = userId
            });
        }
        else
        {
            existing.ConfigurationJson = configJson;
            existing.IsEnabled = isEnabled;
            existing.UpdatedAt = DateTime.UtcNow;
            existing.UpdatedByUserId = userId;
        }

        await db.SaveChangesAsync(ct);
    }

    public async Task DeleteAsync(
        Guid tenantId, NotificationProviderType type, CancellationToken ct = default)
    {
        using TelemetryDbContext db = dbFactory.CreateDbContext();
        NotificationProviderConfig? config = await db.NotificationProviderConfigs
            .FirstOrDefaultAsync(c => c.TenantId == tenantId && c.ProviderType == type, ct);
        if (config is not null)
        {
            db.NotificationProviderConfigs.Remove(config);
            await db.SaveChangesAsync(ct);
        }
    }

    /// <summary>
    /// The SMTP password to use when the person left the password box empty ("leave blank to keep
    /// current").
    ///
    /// <para>The stored password may only go back where it came from. A test or a save pairs it
    /// with the host, port, username and transport on screen, and someone who could change those
    /// to their own server — with TLS switched off — would be handed the tenant's password in
    /// clear text. So it is kept only when all four are what was saved with it. Otherwise the
    /// answer is null: the password has to be typed again.</para>
    ///
    /// <para>With nothing stored there is nothing to give away, and the answer is an empty password.</para>
    /// </summary>
    public static string? StoredSmtpPasswordFor(
        NotificationProviderConfig? stored, string host, int port, string username, bool enableSsl)
    {
        if (stored is null)
        {
            return "";
        }

        using JsonDocument doc = JsonDocument.Parse(stored.ConfigurationJson);
        JsonElement root = doc.RootElement;
        string password = root.TryGetProperty("password", out JsonElement pw) ? pw.GetString() ?? "" : "";

        if (password.Length == 0)
        {
            return "";
        }

        // The server it was saved for. A host name is not case-sensitive; a username may be.
        string storedHost = root.TryGetProperty("host", out JsonElement h) ? h.GetString() ?? "" : "";
        int storedPort = root.TryGetProperty("port", out JsonElement p) ? p.GetInt32() : 587;
        string storedUsername = root.TryGetProperty("username", out JsonElement u) ? u.GetString() ?? "" : "";
        bool storedSsl = !root.TryGetProperty("enableSsl", out JsonElement ssl) || ssl.GetBoolean();

        bool sameServer = string.Equals(storedHost.Trim(), host.Trim(), StringComparison.OrdinalIgnoreCase)
            && storedPort == port
            && string.Equals(storedUsername.Trim(), username.Trim(), StringComparison.Ordinal)
            && storedSsl == enableSsl;

        return sameServer ? password : null;
    }

    /// <summary>
    /// The Graph client secret to use when the person left the secret box empty. As with the SMTP
    /// password, it is kept only for the directory and app registration it was saved for: a test
    /// sends it to the directory on screen, so a typed directory id must not receive it. Otherwise
    /// the answer is null and the secret has to be typed again.
    /// </summary>
    public static string? StoredGraphSecretFor(NotificationProviderConfig? stored, string directoryId, string clientId)
    {
        if (stored is null)
        {
            return "";
        }

        using JsonDocument doc = JsonDocument.Parse(stored.ConfigurationJson);
        JsonElement root = doc.RootElement;
        string secret = root.TryGetProperty("clientSecret", out JsonElement s) ? s.GetString() ?? "" : "";

        if (secret.Length == 0)
        {
            return "";
        }

        string storedDirectory = root.TryGetProperty("tenantId", out JsonElement t) ? t.GetString() ?? "" : "";
        string storedClient = root.TryGetProperty("clientId", out JsonElement c) ? c.GetString() ?? "" : "";

        bool sameRegistration = string.Equals(storedDirectory.Trim(), directoryId.Trim(), StringComparison.OrdinalIgnoreCase)
            && string.Equals(storedClient.Trim(), clientId.Trim(), StringComparison.OrdinalIgnoreCase);

        return sameRegistration ? secret : null;
    }

    public async Task TestSmtpAsync(string configJson, string testRecipient, CancellationToken ct = default)
    {
        using JsonDocument doc = JsonDocument.Parse(configJson);
        JsonElement root = doc.RootElement;

        string host = root.GetProperty("host").GetString() ?? throw new InvalidOperationException("SMTP host missing");
        int port = root.TryGetProperty("port", out JsonElement portEl) ? portEl.GetInt32() : 587;
        string from = root.TryGetProperty("from", out JsonElement fromEl) ? (fromEl.GetString() ?? "alerts@entkube.io") : "alerts@entkube.io";
        string? username = root.TryGetProperty("username", out JsonElement userEl) ? userEl.GetString() : null;
        string? password = root.TryGetProperty("password", out JsonElement passEl) ? passEl.GetString() : null;
        bool enableSsl = !root.TryGetProperty("enableSsl", out JsonElement sslEl) || sslEl.GetBoolean();

        MimeMessage mail = new();
        mail.From.Add(MailboxAddress.Parse(from));
        mail.To.Add(MailboxAddress.Parse(testRecipient));
        mail.Subject = "[EntKube] SMTP Test";
        mail.Body = new TextPart("plain") { Text = "This is a test email from EntKube notification settings." };

        using SmtpClient smtp = new();
        SecureSocketOptions tls = enableSsl ? SecureSocketOptions.Auto : SecureSocketOptions.None;
        await smtp.ConnectAsync(host, port, tls, ct);
        if (!string.IsNullOrEmpty(username))
            await smtp.AuthenticateAsync(username, password ?? "", ct);
        await smtp.SendAsync(mail, ct);
        await smtp.DisconnectAsync(true, ct);
    }

    public async Task TestMsTeamsGraphAsync(string configJson, CancellationToken ct = default)
    {
        using JsonDocument doc = JsonDocument.Parse(configJson);
        JsonElement root = doc.RootElement;

        string tenantId = root.GetProperty("tenantId").GetString() ?? throw new InvalidOperationException("tenantId missing");
        string clientId = root.GetProperty("clientId").GetString() ?? throw new InvalidOperationException("clientId missing");
        string clientSecret = root.GetProperty("clientSecret").GetString() ?? throw new InvalidOperationException("clientSecret missing");

        string token = await AcquireGraphTokenAsync(tenantId, clientId, clientSecret, ct);
        if (string.IsNullOrEmpty(token))
            throw new InvalidOperationException("Failed to acquire access token from Azure AD");
    }

    internal static async Task<string> AcquireGraphTokenAsync(string tenantId, string clientId, string clientSecret, CancellationToken ct)
    {
        using HttpClient http = new();
        string url = $"https://login.microsoftonline.com/{tenantId}/oauth2/v2.0/token";

        FormUrlEncodedContent body = new(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
            ["scope"] = "https://graph.microsoft.com/.default"
        });

        HttpResponseMessage response = await http.PostAsync(url, body, ct);
        string responseBody = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Azure AD token request failed: {response.StatusCode} — {responseBody}");

        using JsonDocument tokenDoc = JsonDocument.Parse(responseBody);
        return tokenDoc.RootElement.GetProperty("access_token").GetString()
            ?? throw new InvalidOperationException("access_token missing from response");
    }
}
