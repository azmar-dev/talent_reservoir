using System.Security.Cryptography;
using TalentReservoir.Domain.Files;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Infrastructure.Files;
using Xunit;

namespace TalentReservoir.UnitTests;

/// <summary>Doc 03 §8: which files the nightly job archives or purges, the zstd codec, and when the pass runs.</summary>
public sealed class FileLifecycleUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 3, 0, 0, TimeSpan.Zero);

    private static StoredFile File(int monthsOld, AvStatus av = AvStatus.Clean, StorageTier tier = StorageTier.Quarantine) => new()
    {
        Sha256 = new byte[32], Tier = tier, AvStatus = av, CreatedAt = Now.AddMonths(-monthsOld), AvScannedAt = Now.AddMonths(-monthsOld),
    };

    private static readonly FileLifecycleSettings Keep = new();
    private static readonly FileLifecycleSettings Purge = new() { Mode = FileLifecycleMode.PurgeFiles };

    [Theory]
    [InlineData(11, false, FileAction.None)]
    [InlineData(12, false, FileAction.Archive)]
    [InlineData(23, true, FileAction.None)]    // sanitized PDFs: twice the age
    [InlineData(24, true, FileAction.Archive)]
    [InlineData(99, false, FileAction.Archive)] // KeepCompressed never purges
    public void Keep_compressed_only_archives(int months, bool sanitized, FileAction expected) =>
        Assert.Equal(expected, FileLifecycleRules.Decide(File(months), sanitized, Keep, Now));

    [Fact]
    public void Purge_mode_removes_originals_after_the_purge_age_and_keeps_sanitized_pdfs_when_asked()
    {
        Assert.Equal(FileAction.Archive, FileLifecycleRules.Decide(File(35), false, Purge, Now));
        Assert.Equal(FileAction.Purge, FileLifecycleRules.Decide(File(36), false, Purge, Now));
        Assert.Equal(FileAction.Purge, FileLifecycleRules.Decide(File(40, tier: StorageTier.Archive), false, Purge, Now));
        Assert.Equal(FileAction.Archive, FileLifecycleRules.Decide(File(40), true, Purge, Now));
        Assert.Equal(FileAction.None, FileLifecycleRules.Decide(File(40, tier: StorageTier.Archive), true, Purge, Now));
        Assert.Equal(FileAction.Purge, FileLifecycleRules.Decide(File(40), true, Purge with { KeepSanitizedPdfWhenPurging = false }, Now));
        Assert.Equal(FileAction.None, FileLifecycleRules.Decide(File(40, tier: StorageTier.Purged), false, Purge, Now));
    }

    [Fact]
    public void Infected_files_go_after_90_days_whatever_the_mode_and_unscanned_files_are_left_alone()
    {
        var infected = File(0, AvStatus.Infected);
        infected.AvScannedAt = Now.AddDays(-89);
        Assert.Equal(FileAction.None, FileLifecycleRules.Decide(infected, false, Keep, Now));
        infected.AvScannedAt = Now.AddDays(-90);
        Assert.Equal(FileAction.Purge, FileLifecycleRules.Decide(infected, false, Keep, Now));
        Assert.Equal(FileAction.None, FileLifecycleRules.Decide(File(50, AvStatus.Pending), false, Purge, Now));
        Assert.Equal(FileAction.None, FileLifecycleRules.Decide(File(50, AvStatus.Error), false, Purge, Now));
    }

    [Fact]
    public void Settings_are_validated()
    {
        Assert.Empty(new OrgSettings { Branding = new() { DisplayName = "Example" } }.Validate());
        var bad = new OrgSettings { Branding = new() { DisplayName = "Example" }, FileLifecycle = Purge with { PurgeAfterMonths = 6 } }.Validate();
        Assert.Contains("fileLifecycle.purgeAfterMonths", bad.Keys);
        Assert.Contains("fileLifecycle.archiveAfterMonths",
            new OrgSettings { Branding = new() { DisplayName = "Example" }, FileLifecycle = Keep with { ArchiveAfterMonths = 0 } }.Validate().Keys);
        // Stored as snake_case JSON like the rest of the settings, and read back.
        var json = new OrgSettings { FileLifecycle = Purge }.ToJson();
        Assert.Contains("\"file_lifecycle\":{\"mode\":\"PurgeFiles\"", json, StringComparison.Ordinal);
        Assert.Equal(FileLifecycleMode.PurgeFiles, OrgSettings.FromJson(json).FileLifecycle.Mode);
    }

    [Fact]
    public void The_codec_round_trips_compresses_and_refuses_oversized_output()
    {
        var data = RandomNumberGenerator.GetBytes(10_000).Concat(new byte[200_000]).ToArray();
        var packed = ArchiveCodec.Compress(data);
        Assert.True(packed.Length < data.Length / 10);
        Assert.Equal(data, ArchiveCodec.Decompress(packed, data.Length));
        Assert.Throws<InvalidDataException>(() => ArchiveCodec.Decompress(packed, data.Length - 1));
        Assert.ThrowsAny<Exception>(() => ArchiveCodec.Decompress(packed.AsSpan(0, packed.Length / 2), data.Length));
    }

    [Theory]
    [InlineData("UTC", 1, 59, null, false)]
    [InlineData("UTC", 2, 0, null, true)]
    [InlineData("UTC", 23, 0, "2026-12-05", false)] // done today
    [InlineData("UTC", 2, 30, "2026-12-04", true)]
    [InlineData("Asia/Baghdad", 23, 30, "2026-12-05", true)] // 02:30 on the 6th in Baghdad (UTC+3)
    public void The_pass_runs_once_a_day_from_2am_local_time(string tz, int hour, int minute, string? lastRun, bool due) =>
        Assert.Equal(due, FileLifecycleDue.IsDue(tz, lastRun is null ? null : DateOnly.Parse(lastRun, System.Globalization.CultureInfo.InvariantCulture),
            new DateTimeOffset(2026, 12, 5, hour, minute, 0, TimeSpan.Zero)));
}
