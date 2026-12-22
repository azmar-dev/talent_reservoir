using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace TalentReservoir.Infrastructure.Configuration;

/// <summary>
/// All settings come from TALENT_RESERVOIR_* environment variables; secrets from *_FILE.
/// Secret-bearing members are excluded from JSON and ToString so they can never be logged by accident.
/// </summary>
public sealed class TalentReservoirSettings
{
    public const string Prefix = "TALENT_RESERVOIR_";

    [JsonIgnore] public string DbApp { get; init; } = "";
    [JsonIgnore] public string? DbOwner { get; init; }
    public required Uri MeiliUrl { get; init; }
    [JsonIgnore] public string? MeiliKey { get; init; }

    /// <summary>A search-only key (actions: search, index: candidates) for the API, which never holds the master key
    /// (review M4). Its value is derived from the master key and <see cref="Search.MeiliKeys.SearchKeyUid"/>.</summary>
    [JsonIgnore] public string? MeiliSearchKey { get; init; }
    public required Uri S3Endpoint { get; init; }
    public required string S3Region { get; init; }
    [JsonIgnore] public string? S3AccessKey { get; init; }
    [JsonIgnore] public string? S3SecretKey { get; init; }
    /// <summary>migrate only: the API's own storage key, which it grants read on cv-clean, cv-archive and media and
    /// write-only on cv-quarantine (ADR 0018). The API itself receives it as its S3_ACCESS_KEY/S3_SECRET_KEY.</summary>
    [JsonIgnore] public string? S3ApiAccessKey { get; init; }
    [JsonIgnore] public string? S3ApiSecretKey { get; init; }
    public Uri? GarageAdminUrl { get; init; }
    [JsonIgnore] public string? GarageAdminToken { get; init; }
    public required Uri Clamd { get; init; }
    public required Uri ExtractorUrl { get; init; }
    public string? DataProtectionKeysPath { get; init; }
    public string? DataProtectionCertPath { get; init; }
    [JsonIgnore] public string? DataProtectionCertPassword { get; init; }
    /// <summary>HMAC key for recovery-code hashes (review P1 L5). Required outside Development; API only.</summary>
    [JsonIgnore] public string? RecoveryCodePepper { get; init; }
    public Uri? SeqUrl { get; init; }
    /// <summary>Base URL for links in emails. Never derived from the request's Host header.</summary>
    public Uri PublicUrl { get; init; } = new("http://127.0.0.1:8480");

    /// <summary>
    /// Slug of the organization whose branding the sign-in page shows when several exist (ADR 0007).
    /// Unset: the only organization, if there is exactly one.
    /// </summary>
    public string? PublicOrgSlug { get; init; }
    public bool PublicUrlConfigured { get; init; }

    /// <summary>Where users get this deployment's source (AGPL-3.0 §13, ADR 0023): TALENT_RESERVOIR_SOURCE_URL.</summary>
    public Uri SourceUrl { get; init; } = new(Domain.ProductInfo.DefaultSourceUrl);
    public IReadOnlyList<System.Net.IPNetwork> AllowedNetworks { get; init; } = [];
    public IReadOnlyList<System.Net.IPAddress> KnownProxies { get; init; } = [];
    /// <summary>
    /// The server's default system email (an org without its own settings on Admin → System email, ADR 0029): SMTP
    /// without credentials only (Mailpit in development, or a relay that trusts this host). Credentials are entered in
    /// the app, never in .env.
    /// </summary>
    public SmtpSettings? Smtp { get; init; }

    /// <summary>
    /// TALENT_RESERVOIR_EMAIL_SENDING=off: no system email leaves this server, whatever the database says (a restore
    /// test, a staging copy). Overrides every org's Admin → System email settings (ADR 0029, review M1).
    /// </summary>
    public bool EmailSendingDisabled { get; init; }

    /// <summary>SMTP hosts an admin may enter although private or internal (TALENT_RESERVOIR_SMTP_PRIVATE_HOSTS, ADR 0029).</summary>
    public IReadOnlyList<Mail.ImapPrivateHost> SmtpPrivateHosts { get; init; } = [];

    /// <summary>
    /// AI provider hosts an admin may enter although private or internal, e.g. a model server on the office LAN
    /// (TALENT_RESERVOIR_LLM_PRIVATE_HOSTS, ADR 0030). A listed host may also use plain http.
    /// </summary>
    public IReadOnlyList<Mail.ImapPrivateHost> LlmPrivateHosts { get; init; } = [];

    /// <summary>Microsoft Graph API base for mail sources (sovereign clouds change it). Server config only.</summary>
    public Uri GraphApiUrl { get; init; } = new("https://graph.microsoft.com/v1.0/");
    public Uri GraphLoginUrl { get; init; } = new("https://login.microsoftonline.com/");

    /// <summary>Google endpoints for Gmail sources (ADR 0019). Server config only; tests point them at a fake.</summary>
    public Mail.GoogleApiSettings Google { get; init; } = Mail.GoogleApiSettings.Default;

    /// <summary>IMAP hosts allowed although private or internal (TALENT_RESERVOIR_IMAP_PRIVATE_HOSTS, ADR 0022).</summary>
    public Mail.ImapSettings Imap { get; init; } = Mail.ImapSettings.Default;

    /// <summary>Facebook and LinkedIn endpoints and versions (doc 07, ADR 0017). Server config only; tests point them at fakes.</summary>
    public SocialSettings Social { get; init; } = new();

    /// <summary>How often each enabled mail source is polled (doc 03 §1.1; default 60 s).</summary>
    public TimeSpan MailPollInterval { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Threat pipeline stage workers and the page limit (doc 01 §3, doc 03 §2).</summary>
    public Pipeline.PipelineSettings Pipeline { get; init; } = Infrastructure.Pipeline.PipelineSettings.Default;
    public string EmailTransport { get; init; } = "none";

    /// <summary>Worker: append-only file of erasures (IDs and hashes only), kept outside the database and copied into
    /// every backup, so erasures are re-applied after a restore (doc 06 §8). Unset: erasures wait until it is set.</summary>
    public string? ErasureJournalPath { get; init; }
    public TimeSpan HealthStaleAfter { get; init; } = TimeSpan.FromSeconds(90);

    public override string ToString() =>
        $"{nameof(TalentReservoirSettings)} {{ Meili = {MeiliUrl}, S3 = {S3Endpoint}, Clamd = {Clamd}, Extractor = {ExtractorUrl} }}";

    public static readonly string[] Buckets = ["cv-quarantine", "cv-clean", "cv-archive", "cv-archive-originals", "media", "media-uploads"];

    /// <param name="allowPlainSecrets">Only Development may take secrets from plain variables (review L5).</param>
    private static int Workers(string? value, int fallback) =>
        int.TryParse(value, out var n) && n is >= 1 and <= 32 ? n : fallback;

    public static TalentReservoirSettings From(IConfiguration configuration, bool allowPlainSecrets = true)
    {
        string? Get(string key) => configuration[Prefix + key];
        string? Secret(string key) => SecretValue.Read(Get, key, allowPlainSecrets);

        return new TalentReservoirSettings
        {
            DbApp = WithPassword(Get("DB_APP") ?? throw Missing("DB_APP"), Secret("DB_APP_PASSWORD")),
            DbOwner = Get("DB_OWNER") is { } owner ? WithPassword(owner, Secret("DB_OWNER_PASSWORD")) : null,
            MeiliUrl = new Uri(Get("MEILI_URL") ?? "http://meilisearch:7700"),
            MeiliKey = Secret("MEILI_KEY"),
            MeiliSearchKey = Secret("MEILI_SEARCH_KEY"),
            S3Endpoint = new Uri(Get("S3_ENDPOINT") ?? "http://garage:3900"),
            S3Region = Get("S3_REGION") ?? "garage",
            S3AccessKey = Secret("S3_ACCESS_KEY"),
            S3SecretKey = Secret("S3_SECRET_KEY"),
            S3ApiAccessKey = Secret("S3_API_ACCESS_KEY"),
            S3ApiSecretKey = Secret("S3_API_SECRET_KEY"),
            GarageAdminUrl = Get("GARAGE_ADMIN_URL") is { } g ? new Uri(g) : null,
            GarageAdminToken = Secret("GARAGE_ADMIN_TOKEN"),
            Clamd = new Uri(Get("CLAMD") ?? "tcp://clamd:3310"),
            ExtractorUrl = new Uri(Get("EXTRACTOR_URL") ?? "http://extractor:8000"),
            DataProtectionKeysPath = Get("DP_KEYS_PATH"),
            ErasureJournalPath = Get("ERASURE_JOURNAL") is { Length: > 0 } journal ? journal : null,
            DataProtectionCertPath = Get("DP_CERT_PATH"),
            DataProtectionCertPassword = Secret("DP_CERT_PASSWORD"),
            RecoveryCodePepper = Secret("RECOVERY_PEPPER"),
            SeqUrl = Get("SEQ_URL") is { Length: > 0 } seq ? new Uri(seq) : null,
            HealthStaleAfter = int.TryParse(Get("HEALTH_STALE_SECONDS"), out var s) ? TimeSpan.FromSeconds(s) : TimeSpan.FromSeconds(90),
            GraphApiUrl = Get("GRAPH_URL") is { Length: > 0 } graphUrl ? new Uri(graphUrl.TrimEnd('/') + "/") : new Uri("https://graph.microsoft.com/v1.0/"),
            GraphLoginUrl = Get("GRAPH_LOGIN_URL") is { Length: > 0 } loginUrl ? new Uri(loginUrl.TrimEnd('/') + "/") : new Uri("https://login.microsoftonline.com/"),
            Imap = Mail.ImapSettings.Parse(Get("IMAP_PRIVATE_HOSTS")),
            Google = new Mail.GoogleApiSettings(
                Get("GMAIL_URL") is { Length: > 0 } gmailUrl ? new Uri(gmailUrl.TrimEnd('/') + "/") : Mail.GoogleApiSettings.Default.GmailBase,
                Get("GOOGLE_TOKEN_URL") is { Length: > 0 } gTok ? new Uri(gTok) : Mail.GoogleApiSettings.Default.TokenUrl,
                Get("GOOGLE_AUTH_URL") is { Length: > 0 } gAuth ? new Uri(gAuth) : Mail.GoogleApiSettings.Default.AuthorizeUrl,
                Get("GOOGLE_REDIRECT_URI") is { Length: > 0 } gRedir ? gRedir : Mail.GoogleApiSettings.Default.RedirectUri).Checked(),
            Social = new SocialSettings
            {
                FacebookGraphUrl = Get("FACEBOOK_GRAPH_URL") is { Length: > 0 } fbg ? new Uri(fbg.TrimEnd('/') + "/") : new SocialSettings().FacebookGraphUrl,
                FacebookDialogUrl = Get("FACEBOOK_DIALOG_URL") is { Length: > 0 } fbd ? new Uri(fbd.TrimEnd('/') + "/") : new SocialSettings().FacebookDialogUrl,
                FacebookGraphVersion = Get("FACEBOOK_GRAPH_VERSION") is { Length: > 0 } fbv && SocialSettings.IsGraphVersion(fbv) ? fbv : new SocialSettings().FacebookGraphVersion,
                LinkedInApiUrl = Get("LINKEDIN_API_URL") is { Length: > 0 } lia ? new Uri(lia.TrimEnd('/') + "/") : new SocialSettings().LinkedInApiUrl,
                LinkedInAuthUrl = Get("LINKEDIN_AUTH_URL") is { Length: > 0 } lio ? new Uri(lio.TrimEnd('/') + "/") : new SocialSettings().LinkedInAuthUrl,
                LinkedInVersion = Get("LINKEDIN_VERSION") is { Length: > 0 } liv && SocialSettings.IsLinkedInVersion(liv) ? liv : new SocialSettings().LinkedInVersion,
                LinkedInApiEnabled = string.Equals(Get("LINKEDIN_API"), "true", StringComparison.OrdinalIgnoreCase),
            },
            MailPollInterval = int.TryParse(Get("MAIL_POLL_SECONDS"), out var poll) && poll >= 15 ? TimeSpan.FromSeconds(poll) : TimeSpan.FromSeconds(60),
            Pipeline = new Pipeline.PipelineSettings(
                Workers(Get("PIPELINE_LIST_WORKERS"), Infrastructure.Pipeline.PipelineSettings.Default.ListWorkers),
                Workers(Get("PIPELINE_FETCH_WORKERS"), Infrastructure.Pipeline.PipelineSettings.Default.FetchWorkers),
                Workers(Get("PIPELINE_SCAN_WORKERS"), Infrastructure.Pipeline.PipelineSettings.Default.ScanWorkers),
                Workers(Get("PIPELINE_EXTRACT_WORKERS"), Infrastructure.Pipeline.PipelineSettings.Default.ExtractWorkers),
                int.TryParse(Get("MAX_PAGES"), out var pages) && pages is >= 1 and <= 500 ? pages : Infrastructure.Pipeline.PipelineSettings.Default.MaxPages),
            PublicOrgSlug = Get("PUBLIC_ORG") is { Length: > 0 } slug ? slug : null,
            PublicUrl = Get("PUBLIC_URL") is { Length: > 0 } pub ? new Uri(pub.TrimEnd('/') + "/") : new Uri("http://127.0.0.1:8480/"),
            PublicUrlConfigured = !string.IsNullOrWhiteSpace(Get("PUBLIC_URL")),
            SourceUrl = Uri.TryCreate(Get("SOURCE_URL"), UriKind.Absolute, out var source) && source.Scheme is "https" or "http"
                ? source : new Uri(Domain.ProductInfo.DefaultSourceUrl),
            AllowedNetworks = SplitList(Get("ALLOWED_NETWORKS")).Select(System.Net.IPNetwork.Parse).ToList(),
            KnownProxies = SplitList(Get("KNOWN_PROXIES")).Select(System.Net.IPAddress.Parse).ToList(),
            EmailTransport = (Get("EMAIL_TRANSPORT") ?? "none").ToLowerInvariant(),
            Smtp = Get("SMTP_HOST") is { Length: > 0 } host ? new SmtpSettings(
                host,
                int.TryParse(Get("SMTP_PORT"), out var port) ? port : 587,
                Get("SMTP_SECURITY") ?? "StartTls",
                null,
                null,
                Get("SMTP_FROM") ?? throw Missing("SMTP_FROM")) : null,
            SmtpPrivateHosts = Mail.ImapSettings.Parse(Get("SMTP_PRIVATE_HOSTS")).PrivateHosts,
            LlmPrivateHosts = Mail.ImapSettings.Parse(Get("LLM_PRIVATE_HOSTS")).PrivateHosts,
            EmailSendingDisabled = string.Equals(Get("EMAIL_SENDING"), "off", StringComparison.OrdinalIgnoreCase),
        };
    }

    /// <summary>
    /// Network settings the API must not run without in production (review L3): otherwise the allow-list is
    /// off, every client looks like the proxy (one shared rate-limit bucket) and links point nowhere.
    /// </summary>
    public IReadOnlyList<string> ProductionNetworkProblems()
    {
        var problems = new List<string>();
        if (!PublicUrlConfigured || PublicUrl.Scheme != Uri.UriSchemeHttps)
            problems.Add("TALENT_RESERVOIR_PUBLIC_URL must be set to the https address users open.");
        if (AllowedNetworks.Count == 0)
            problems.Add("TALENT_RESERVOIR_ALLOWED_NETWORKS must list the office LAN and VPN ranges.");
        if (KnownProxies.Count == 0)
            problems.Add("TALENT_RESERVOIR_KNOWN_PROXIES must list the reverse proxy's IP address.");
        return problems;
    }

    private static string[] SplitList(string? value) =>
        (value ?? "").Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string WithPassword(string connectionString, string? password)
    {
        var b = new NpgsqlConnectionStringBuilder(connectionString);
        if (password is not null) b.Password = password;
        return b.ConnectionString;
    }

    private static InvalidOperationException Missing(string key) => new($"Missing required setting {Prefix}{key}.");
}

/// <summary>SMTP for system email (Worker only). Security: StartTls, SslOnConnect or None (dev only). Credentials only from Admin → System email.</summary>
public sealed record SmtpSettings(string Host, int Port, string Security, string? User,
    [property: JsonIgnore] string? Password, string From)
{
    public override string ToString() => $"SmtpSettings {{ Host = {Host}, Port = {Port}, Security = {Security}, From = {From} }}";
}

/// <summary>Microsoft Graph sendMail from one mailbox (client credentials; Worker only). Built from Admin → System email.</summary>
public sealed record GraphMailSettings(string TenantId, string ClientId, [property: JsonIgnore] string ClientSecret, string Sender)
{
    public override string ToString() => $"GraphMailSettings {{ TenantId = {TenantId}, ClientId = {ClientId}, Sender = {Sender} }}";
}
