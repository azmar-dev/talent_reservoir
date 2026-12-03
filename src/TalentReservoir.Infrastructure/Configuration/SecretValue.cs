namespace TalentReservoir.Infrastructure.Configuration;

/// <summary>
/// Reads a secret from a file named by an environment variable (`X_FILE`, Docker secrets), falling back
/// to the plain variable `X` (development only). Values are never logged (CLAUDE.md rule 7).
/// </summary>
public static class SecretValue
{
    public static string? Read(Func<string, string?> config, string key)
    {
        var file = config(key + "_FILE");
        if (!string.IsNullOrWhiteSpace(file))
        {
            if (!File.Exists(file))
                throw new InvalidOperationException($"Secret file for {key} not found at the configured path.");
            return File.ReadAllText(file).Trim();
        }
        var value = config(key);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    public static string Require(Func<string, string?> config, string key) =>
        Read(config, key) ?? throw new InvalidOperationException($"Missing required setting {key} (or {key}_FILE).");
}
