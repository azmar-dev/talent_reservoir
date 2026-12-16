namespace TalentReservoir.Infrastructure.Configuration;

/// <summary>
/// Reads a secret from a file named by an environment variable (`X_FILE`, Docker secrets), falling back
/// to the plain variable `X` (development only). An empty file counts as not set. Values are never logged (CLAUDE.md rule 7).
/// </summary>
public static class SecretValue
{
    public static string? Read(Func<string, string?> config, string key, bool allowPlain = true)
    {
        var file = config(key + "_FILE");
        if (!string.IsNullOrWhiteSpace(file))
        {
            if (!File.Exists(file))
                throw new InvalidOperationException($"Secret file for {key} not found at the configured path.");
            var fromFile = File.ReadAllText(file).Trim();
            return fromFile.Length == 0 ? null : fromFile;   // an empty placeholder file (gen-secrets.sh) means "not set"
        }
        var value = config(key);
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!allowPlain)
            throw new InvalidOperationException($"{key} must be provided as a file ({key}_FILE) outside Development.");
        return value;
    }

    public static string Require(Func<string, string?> config, string key, bool allowPlain = true) =>
        Read(config, key, allowPlain) ?? throw new InvalidOperationException($"Missing required setting {key} (or {key}_FILE).");
}
