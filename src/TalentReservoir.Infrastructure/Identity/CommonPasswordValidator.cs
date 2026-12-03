using System.IO.Compression;
using System.Reflection;
using Microsoft.AspNetCore.Identity;

namespace TalentReservoir.Infrastructure.Identity;

/// <summary>
/// Rejects passwords from a list of commonly used passwords (doc 06 §2, NIST 800-63B). The shipped list
/// holds only entries of 12+ characters, because shorter ones already fail the length rule. It also
/// rejects passwords that contain the user's email local part.
/// </summary>
public sealed class CommonPasswordValidator : IPasswordValidator<AppUser>
{
    private static readonly Lazy<HashSet<string>> Common = new(Load);

    public Task<IdentityResult> ValidateAsync(UserManager<AppUser> manager, AppUser user, string? password)
    {
        var p = (password ?? "").Trim().ToLowerInvariant();
        if (Common.Value.Contains(p))
            return Task.FromResult(IdentityResult.Failed(new IdentityError { Code = "PasswordTooCommon", Description = "This password is too common. Choose another." }));

        var local = (user.Email ?? "").Split('@')[0].ToLowerInvariant();
        if (local.Length >= 4 && p.Contains(local, StringComparison.Ordinal))
            return Task.FromResult(IdentityResult.Failed(new IdentityError { Code = "PasswordContainsEmail", Description = "The password must not contain your email address." }));

        return Task.FromResult(IdentityResult.Success);
    }

    public static bool IsCommon(string password) => Common.Value.Contains(password.Trim().ToLowerInvariant());

    private static HashSet<string> Load()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("common-passwords.txt.gz")
            ?? throw new InvalidOperationException("Embedded common-password list is missing.");
        using var gz = new GZipStream(stream, CompressionMode.Decompress);
        using var reader = new StreamReader(gz);
        var set = new HashSet<string>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length > 0 && line[0] != '#') set.Add(line);
        }
        return set;
    }
}
