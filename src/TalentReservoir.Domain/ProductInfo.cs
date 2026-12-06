namespace TalentReservoir.Domain;

/// <summary>The single place the product name lives on the server side (CLAUDE.md rule 15).</summary>
public static class ProductInfo
{
    public const string Name = "Talent Reservoir";
    public const string Slug = "talent-reservoir";

    /// <summary>The project's license (SPDX). The whole repository is under it (ADR 0023).</summary>
    public const string License = "AGPL-3.0-or-later";

    /// <summary>
    /// Where the source of this product is published (AGPL-3.0 §13: every user is offered the source). A modified
    /// deployment must point TALENT_RESERVOIR_SOURCE_URL at its own modified source.
    /// </summary>
    public const string DefaultSourceUrl = "https://azmar.dev";
}
