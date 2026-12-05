using System.Text.Json.Serialization;

namespace TalentReservoir.Domain.Files;

/// <summary>Doc 03 §8: KeepCompressed (default) moves old files to the compressed archive; PurgeFiles also removes old file bytes.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<FileLifecycleMode>))]
public enum FileLifecycleMode { KeepCompressed, PurgeFiles }

/// <summary>organizations.settings.file_lifecycle (doc 03 §8). Only file bytes are affected: database rows stay forever (rule 13).</summary>
public sealed record FileLifecycleSettings
{
    public const int MaxMonths = 600;

    public FileLifecycleMode Mode { get; init; } = FileLifecycleMode.KeepCompressed;
    public int ArchiveAfterMonths { get; init; } = 12;
    public int PurgeAfterMonths { get; init; } = 36;
    public bool KeepSanitizedPdfWhenPurging { get; init; } = true;

    internal void Validate(Dictionary<string, string> errors)
    {
        if (ArchiveAfterMonths is < 1 or > MaxMonths)
            errors["fileLifecycle.archiveAfterMonths"] = $"1 to {MaxMonths} months.";
        if (PurgeAfterMonths is < 1 or > MaxMonths)
            errors["fileLifecycle.purgeAfterMonths"] = $"1 to {MaxMonths} months.";
        else if (Mode == FileLifecycleMode.PurgeFiles && PurgeAfterMonths < ArchiveAfterMonths)
            errors["fileLifecycle.purgeAfterMonths"] = "Must be at least the archive age.";
    }
}

public enum FileAction { None, Archive, Purge }

/// <summary>What the nightly job does with one file (doc 03 §8). Pure: no I/O.</summary>
public static class FileLifecycleRules
{
    /// <summary>Infected files lose their bytes 90 days after detection, whatever the mode (metadata is kept).</summary>
    public static readonly TimeSpan InfectedRetention = TimeSpan.FromDays(90);

    /// <param name="sanitizedPdf">The file is a sanitized PDF made by the extractor (not an original).</param>
    public static FileAction Decide(StoredFile file, bool sanitizedPdf, FileLifecycleSettings settings, DateTimeOffset now)
    {
        if (file.Tier == StorageTier.Purged) return FileAction.None;
        if (file.AvStatus == AvStatus.Infected)
            return now - (file.AvScannedAt ?? file.CreatedAt) >= InfectedRetention ? FileAction.Purge : FileAction.None;
        if (file.AvStatus != AvStatus.Clean) return FileAction.None; // not scanned yet, or the scan failed: leave it alone

        if (settings.Mode == FileLifecycleMode.PurgeFiles && !(sanitizedPdf && settings.KeepSanitizedPdfWhenPurging)
            && file.CreatedAt.AddMonths(settings.PurgeAfterMonths) <= now)
            return FileAction.Purge;

        // Sanitized PDFs are already compact and are what people open: they are archived at twice the age.
        var archiveMonths = sanitizedPdf ? settings.ArchiveAfterMonths * 2 : settings.ArchiveAfterMonths;
        if (file.Tier != StorageTier.Archive && file.CreatedAt.AddMonths(archiveMonths) <= now) return FileAction.Archive;
        return FileAction.None;
    }
}
