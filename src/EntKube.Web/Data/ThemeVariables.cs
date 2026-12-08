namespace EntKube.Web.Data;

/// <summary>One snapshot entry in the visual editor's auto-saved version history.</summary>
public class ThemeHistoryEntry
{
    public DateTimeOffset SavedAt { get; set; } = DateTimeOffset.UtcNow;
    public ThemeVariables Variables { get; set; } = new();
}


/// <summary>
/// Structured visual properties for a Keycloak named theme.
/// Serialized as JSON and stored in the vault under the key
/// <c>named-theme-{themeId}-variables</c>. Used by the visual theme editor
/// to generate the <c>login.css</c> file that is deployed to Keycloak.
/// </summary>
public class ThemeVariables
{
    // ── Colors ────────────────────────────────────────────────────────────────
    public string PrimaryColor { get; set; } = "#0066CC";
    public string PrimaryColorDark { get; set; } = "#004E99";
    public string PageBackground { get; set; } = "#f4f4f4";
    public string CardBackground { get; set; } = "#ffffff";
    public string TextColor { get; set; } = "#151515";
    public string MutedTextColor { get; set; } = "#6a6e73";
    public string LinkColor { get; set; } = "#0066CC";
    public string InputBorderColor { get; set; } = "#8a8d90";
    public string InputBackground { get; set; } = "#ffffff";
    public string InputTextColor { get; set; } = "#151515";
    public string ButtonTextColor { get; set; } = "#ffffff";
    public string ErrorColor { get; set; } = "#c9190b";
    public string HeaderBackground { get; set; } = "#151515";
    public string HeaderTextColor { get; set; } = "#ffffff";

    // ── Typography ────────────────────────────────────────────────────────────
    public string FontFamily { get; set; } = "system-ui, -apple-system, sans-serif";
    public int FontSizePx { get; set; } = 14;

    // ── Shape ─────────────────────────────────────────────────────────────────
    public int ButtonRadiusPx { get; set; } = 3;
    public int InputRadiusPx { get; set; } = 3;
    public int CardRadiusPx { get; set; } = 4;
    /// <summary>Maximum width of the login card in pixels (300–900).</summary>
    public int CardMaxWidthPx { get; set; } = 500;
    /// <summary>Card drop-shadow level: 0=none 1=subtle 2=medium 3=strong.</summary>
    public int CardShadowLevel { get; set; } = 1;

    // ── Logo ──────────────────────────────────────────────────────────────────
    public string? LogoResourceName { get; set; }
    public string? LogoExternalUrl { get; set; }
    public int LogoHeightPx { get; set; } = 48;
    public bool ShowLogo { get; set; } = true;

    // ── Favicon ───────────────────────────────────────────────────────────────
    /// <summary>
    /// Name of an uploaded resource to publish as the realm's favicon. It is deployed
    /// to <c>resources/img/favicon.ico</c> — the fixed path the Keycloak login template
    /// references — so it shows in the browser tab for this realm's login pages.
    /// Managed Keycloak only (requires deploying theme files).
    /// </summary>
    public string? FaviconResourceName { get; set; }

    // ── Background ────────────────────────────────────────────────────────────
    public bool UseBackgroundImage { get; set; } = false;
    public string? BackgroundImageResourceName { get; set; }

    // ── Footer ────────────────────────────────────────────────────────────────
    public bool ShowFooter { get; set; } = false;
    public string FooterText { get; set; } = "";

    // ── Later steps of a sign-in ──────────────────────────────────────────────
    /// <summary>
    /// Once a visitor has said who they are, Keycloak repeats that address in a read-only box at
    /// the top of every step that follows — the password step, the one-time code step — with a
    /// small button to start over as somebody else. Most branded sign-ins do not want it there,
    /// and the editor's preview never drew it, so it stays hidden unless this is switched on.
    /// </summary>
    public bool ShowAttemptedUsername { get; set; } = false;

    // ── Extra CSS ─────────────────────────────────────────────────────────────
    // Appended verbatim after the auto-generated CSS on every save.
    public string ExtraCss { get; set; } = "";

    // ── Base theme ────────────────────────────────────────────────────────────
    /// <summary>
    /// Which Keycloak base theme this customisation targets.
    /// "keycloak.v2" = PatternFly 5 selectors (Keycloak 20+, current default).
    /// "keycloak"    = Classic Bootstrap + PatternFly 4 selectors (Keycloak 19 and earlier).
    /// </summary>
    public string BaseTheme { get; set; } = "keycloak.v2";

    // ── Presets ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Somebody picks a ready-made palette in the editor. A palette names only a handful of
    /// colours, so the rest are worked out here — and worked out as pairs, because a text colour
    /// is only as good as the surface it lands on.
    /// </summary>
    public void Apply(ThemePreset preset)
    {
        // The colours the palette names outright.

        PrimaryColor = preset.Primary;
        PrimaryColorDark = preset.PrimaryDark;
        LinkColor = preset.Primary;
        HeaderBackground = preset.HeaderBackground;
        PageBackground = preset.PageBackground;
        CardBackground = preset.CardBackground;
        TextColor = preset.Text;
        InputBorderColor = preset.InputBorder;

        // A box and the text typed into it are chosen together. The palette's text colour is
        // picked to be read on its card, so on a dark card it is light — and a light text in a
        // box left white is a one-time code nobody can see themselves typing. A dark palette
        // therefore gets a dark box as well, borrowed from the page behind the card.

        InputBackground = IsLight(preset.CardBackground) ? "#ffffff" : preset.PageBackground;
        InputTextColor = preset.Text;

        // Muted text is the body text stepping back towards the card it sits on: greyer on a
        // white card, dimmer on a dark one. (Fading it towards white, as this once did, made
        // "muted" text on a dark card brighter than the text it was meant to be quieter than.)

        MutedTextColor = Blend(preset.Text, preset.CardBackground, 0.65);

        // Text on a filled surface is simply whichever of dark and light shows up on it.

        ButtonTextColor = IsLight(preset.Primary) ? "#000000" : "#ffffff";
        HeaderTextColor = IsLight(preset.HeaderBackground) ? "#151515" : "#ffffff";
    }

    /// <summary>Whether a <c>#rrggbb</c> colour reads as light. Anything unreadable counts as light.</summary>
    private static bool IsLight(string hex)
    {
        (int red, int green, int blue)? channels = Channels(hex);

        if (channels is null)
        {
            return true;
        }

        return (channels.Value.red * 299 + channels.Value.green * 587 + channels.Value.blue * 114) / 1000 > 128;
    }

    /// <summary>
    /// A colour partway between two others: <paramref name="share"/> of the first, the rest of the
    /// second. If either cannot be read as <c>#rrggbb</c> the first is handed back untouched.
    /// </summary>
    private static string Blend(string hex, string towardsHex, double share)
    {
        (int red, int green, int blue)? from = Channels(hex);
        (int red, int green, int blue)? towards = Channels(towardsHex);

        if (from is null || towards is null)
        {
            return hex;
        }

        int red = (int)Math.Round(from.Value.red * share + towards.Value.red * (1 - share));
        int green = (int)Math.Round(from.Value.green * share + towards.Value.green * (1 - share));
        int blue = (int)Math.Round(from.Value.blue * share + towards.Value.blue * (1 - share));
        return $"#{red:X2}{green:X2}{blue:X2}";
    }

    private static (int red, int green, int blue)? Channels(string hex)
    {
        string digits = hex.TrimStart('#');

        if (digits.Length != 6 || !digits.All(Uri.IsHexDigit))
        {
            return null;
        }

        return (Convert.ToInt32(digits[0..2], 16), Convert.ToInt32(digits[2..4], 16), Convert.ToInt32(digits[4..6], 16));
    }
}

/// <summary>
/// A ready-made palette offered in the theme editor. It names the few colours that give a login
/// page its character; <see cref="ThemeVariables.Apply"/> works out the rest from them.
/// </summary>
public sealed record ThemePreset(
    string Name,
    string Primary,
    string PrimaryDark,
    string HeaderBackground,
    string PageBackground,
    string CardBackground,
    string Text,
    string InputBorder)
{
    public static IReadOnlyList<ThemePreset> All { get; } =
    [
        new ThemePreset("Keycloak (default)", "#0066CC", "#004E99", "#151515", "#f4f4f4", "#ffffff", "#151515", "#8a8d90"),
        new ThemePreset("Dark",               "#3d8bcd", "#2d6fa3", "#212121", "#1a1a1a", "#2d2d2d", "#e0e0e0", "#555555"),
        new ThemePreset("Forest green",       "#2d7a2d", "#1f5a1f", "#1a3a1a", "#f5f9f5", "#ffffff", "#1a1a1a", "#7aab7a"),
        new ThemePreset("Royal purple",       "#6b3db3", "#4e2c8a", "#2a1a4a", "#f8f5ff", "#ffffff", "#1a1a1a", "#b39ddb"),
        new ThemePreset("Warm orange",        "#d95b00", "#b34a00", "#2a1800", "#fff8f0", "#ffffff", "#1a1a1a", "#ffb87a"),
        new ThemePreset("Minimal light",      "#0066CC", "#004E99", "#f0f0f0", "#ffffff", "#ffffff", "#1a1a1a", "#d0d0d0"),
    ];
}
