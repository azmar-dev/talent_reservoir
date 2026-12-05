using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using TalentReservoir.Infrastructure.Messaging;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Security;

namespace TalentReservoir.Infrastructure.Identity;

public static class IdentitySetup
{
    /// <summary>ASP.NET Core Identity with the doc 06 rules. Cookie options are set by the API.</summary>
    public static IdentityBuilder AddTalentReservoirIdentity(this IServiceCollection services)
    {
        services.Configure<PasswordHasherOptions>(o =>
        {
            o.CompatibilityMode = PasswordHasherCompatibilityMode.IdentityV3;
            o.IterationCount = 600_000; // PBKDF2-HMAC-SHA512 (doc 06 §2)
        });

        var builder = services.AddIdentity<AppUser, AppRole>(o =>
            {
                o.User.RequireUniqueEmail = true;
                o.User.AllowedUserNameCharacters = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._@+";
                // NIST 800-63B: length, no composition rules.
                o.Password.RequiredLength = 12;
                o.Password.RequireDigit = false;
                o.Password.RequireLowercase = false;
                o.Password.RequireUppercase = false;
                o.Password.RequireNonAlphanumeric = false;
                o.Password.RequiredUniqueChars = 1;
                // 5 failures (password or TOTP) → 15 minutes.
                o.Lockout.AllowedForNewUsers = true;
                o.Lockout.MaxFailedAccessAttempts = 5;
                o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
                o.SignIn.RequireConfirmedEmail = false; // invites prove ownership of the address
                o.Tokens.AuthenticatorIssuer = Domain.ProductInfo.Name;
                o.Stores.SchemaVersion = IdentitySchemaVersions.Version3; // user_passkeys (ADR 0021)
            })
            .AddEntityFrameworkStores<AppDbContext>()
            .AddUserStore<AppUserStore>()
            .AddSignInManager<AppSignInManager>()
            .AddClaimsPrincipalFactory<AppClaimsFactory>()
            .AddPasswordValidator<CommonPasswordValidator>()
            .AddDefaultTokenProviders();

        // Reset and email-change links: 1 hour (doc 06 §5) / 24 hours. Both are single-use because
        // completing them rotates the security stamp.
        services.Configure<DataProtectionTokenProviderOptions>(o => o.TokenLifespan = TimeSpan.FromHours(1));

        services.AddScoped<SessionService>();
        services.AddScoped<AccountTokens>();
        services.AddScoped<InviteService>();
        services.AddSingleton<LinkBuilder>();
        services.AddScoped<UserDirectory>();
        services.AddScoped<AuditLog>();
        services.AddScoped<EmailOutbox>();
        return builder;
    }
}
