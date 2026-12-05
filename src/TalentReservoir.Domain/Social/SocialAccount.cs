using TalentReservoir.Domain.Common;

namespace TalentReservoir.Domain.Social;

public enum SocialChannel { Facebook, LinkedIn }

/// <summary>What publishing to a channel can do right now (doc 07 §1).</summary>
public enum SocialCapability
{
    /// <summary>Nothing connected: posts can still be made by hand (copy text, download image, open the page).</summary>
    NotConfigured,
    /// <summary>Connected and healthy: the Worker publishes.</summary>
    Api,
    /// <summary>API access not granted (LinkedIn before approval) or the token stopped working: posted by hand.</summary>
    ManualOnly,
}

/// <summary>Where the connect flow is (ADR 0017).</summary>
public enum SocialConnectState
{
    None,
    /// <summary>An authorization link was issued; waiting for the browser to come back with a code.</summary>
    Authorizing,
    /// <summary>The code is stored (encrypted); the Worker exchanges it for tokens.</summary>
    Exchanging,
    /// <summary>Facebook: the person manages several Pages; an Admin picks one.</summary>
    ChoosingPage,
    Connected,
    Failed,
}

/// <summary>
/// One organization's link to a Facebook Page or LinkedIn company page (doc 07, ADR 0017). One row per org and
/// channel. App credentials and tokens are Data Protection ciphertext, written by the API (app secret, code) or the
/// Worker (tokens) and only decrypted in the Worker (ADR 0003, rule 7). Tokens never reach the browser.
/// </summary>
public sealed class SocialAccount : IOrgScoped, IAuditedEntity
{
    public const int MaxAppIdLength = 100;
    public const int MaxExternalIdLength = 100;
    public const int MaxNameLength = 200;
    public const int MaxUrlLength = 500;
    public const int MaxErrorLength = 500;
    public static readonly TimeSpan AuthorizeLifetime = TimeSpan.FromMinutes(10);

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public SocialChannel Channel { get; set; }

    /// <summary>Meta App ID or LinkedIn Client ID (not secret).</summary>
    public string? AppId { get; set; }

    /// <summary>App secret / client secret, encrypted. Never returned by the API.</summary>
    public byte[]? AppSecretEncrypted { get; set; }

    /// <summary>Facebook Page id or LinkedIn organization id. LinkedIn: entered by the Admin; Facebook: from the connect flow.</summary>
    public string? ExternalId { get; set; }
    public string? DisplayName { get; set; }

    /// <summary>The page's public address, for the manual flow's "open page" (https only, the channel's own domain).</summary>
    public string? PageUrl { get; set; }

    /// <summary>Facebook Page token or LinkedIn access token, encrypted.</summary>
    public byte[]? TokenEncrypted { get; set; }
    public byte[]? RefreshTokenEncrypted { get; set; }
    public DateTimeOffset? TokenExpiresAt { get; set; }
    public DateTimeOffset? RefreshTokenExpiresAt { get; set; }

    public SocialCapability Capability { get; set; } = SocialCapability.NotConfigured;
    public SocialConnectState ConnectState { get; set; } = SocialConnectState.None;

    /// <summary>SHA-256 of the OAuth state; compared in constant time, single use, expires (doc 07 §5).</summary>
    public byte[]? StateHash { get; set; }
    public DateTimeOffset? StateExpiresAt { get; set; }

    /// <summary>The Admin who started the connect flow: only they can complete it.</summary>
    public Guid? StateUserId { get; set; }

    /// <summary>Encrypted JSON: the PKCE verifier and, after the callback, the authorization code; then the Page choices.</summary>
    public byte[]? PendingEncrypted { get; set; }

    /// <summary>Facebook: the Pages offered when the person manages several (ids and names only, no tokens).</summary>
    public string? PageChoicesJson { get; set; }

    public DateTimeOffset? LastCheckAt { get; set; }
    public string? LastError { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }

    public bool IsConnected => ConnectState == SocialConnectState.Connected && TokenEncrypted is { Length: > 0 };

    /// <summary>Forget tokens and any half-done connect flow; app credentials and the page URL stay.</summary>
    public void Disconnect()
    {
        TokenEncrypted = null;
        RefreshTokenEncrypted = null;
        TokenExpiresAt = null;
        RefreshTokenExpiresAt = null;
        ClearFlow();
        ConnectState = SocialConnectState.None;
        Capability = SocialCapability.NotConfigured;
        if (Channel == SocialChannel.Facebook) ExternalId = null;
        LastError = null;
    }

    public void ClearFlow()
    {
        StateHash = null;
        StateExpiresAt = null;
        StateUserId = null;
        PendingEncrypted = null;
        PageChoicesJson = null;
    }

    public static string Truncate(string? text, int max) => text is null ? "" : text.Length <= max ? text : text[..(max - 1)] + "…";
}
