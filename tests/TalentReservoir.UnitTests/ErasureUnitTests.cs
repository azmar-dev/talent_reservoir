using System.Security.Cryptography;
using TalentReservoir.Domain.Candidates;
using TalentReservoir.Infrastructure.Candidates;

namespace TalentReservoir.UnitTests;

public sealed class ErasureUnitTests
{
    [Fact]
    public void Message_key_is_stable_and_depends_on_mailbox_and_message()
    {
        var source = Guid.Parse("0193a5f0-0000-7000-8000-000000000001");
        Assert.Equal(Erasure.MessageKey(source, "AAMk1"), Erasure.MessageKey(source, "AAMk1"));
        Assert.NotEqual(Erasure.MessageKey(source, "AAMk1"), Erasure.MessageKey(source, "AAMk2"));
        Assert.NotEqual(Erasure.MessageKey(source, "AAMk1"), Erasure.MessageKey(Guid.NewGuid(), "AAMk1"));
        Assert.Equal(32, Erasure.MessageKey(source, "x").Length);
    }

    [Fact]
    public async Task Journal_round_trips_ids_and_hashes_and_merges_repeated_lines()
    {
        var entry = new ErasureEntry
        {
            Id = Guid.NewGuid(), OrgId = Guid.NewGuid(), CandidateIds = [Guid.NewGuid()], CandidateCodes = ["C-000001"],
            FileSha256s = [SHA256.HashData("a"u8)], MessageIds = [Guid.NewGuid()], MessageKeys = [SHA256.HashData("k"u8)],
            ErasedAt = DateTimeOffset.UtcNow,
        };
        var again = new ErasureEntry { Id = entry.Id, OrgId = entry.OrgId, FileSha256s = [SHA256.HashData("b"u8), SHA256.HashData("a"u8)], ErasedAt = entry.ErasedAt };
        var text = ErasureJournal.Format(entry) + "\n\n" + ErasureJournal.Format(again) + "\n";
        Assert.DoesNotContain("@", text);

        var read = Assert.Single(await ErasureJournal.ReadAsync(new StringReader(text), default));
        Assert.Equal(entry.CandidateIds, read.CandidateIds);
        Assert.Equal(entry.CandidateCodes, read.CandidateCodes);
        Assert.Equal(entry.MessageIds, read.MessageIds);
        Assert.Equal(2, read.FileSha256s.Length);
        Assert.Equal(entry.MessageKeys[0], read.MessageKeys[0]);

        await Assert.ThrowsAsync<InvalidDataException>(() => ErasureJournal.ReadAsync(new StringReader("{\"id\":"), default));
        await Assert.ThrowsAsync<InvalidDataException>(() => ErasureJournal.ReadAsync(new StringReader("{\"id\":\"" + Guid.NewGuid() + "\",\"orgId\":\"" + Guid.NewGuid() + "\",\"fileSha256s\":[\"zz\"]}"), default));
        var ids = "{\"id\":\"" + Guid.NewGuid() + "\",\"orgId\":\"" + Guid.NewGuid() + "\",";
        await Assert.ThrowsAsync<InvalidDataException>(() => ErasureJournal.ReadAsync(new StringReader(ids + "\"fileSha256s\":[null]}"), default));
        await Assert.ThrowsAsync<InvalidDataException>(() => ErasureJournal.ReadAsync(new StringReader(ids + "\"messageKeys\":[\"abcd\"]}"), default));
    }
}

public sealed class StorageKeyTests
{
    [Theory]
    [InlineData("media-uploads", false, true)]   // drops branding uploads in
    [InlineData("cv-quarantine", false, false)]  // originals: never read, never changed (rule 2)
    [InlineData("cv-archive-originals", false, false)]
    [InlineData("cv-clean", true, false)]
    [InlineData("cv-archive", true, false)]
    [InlineData("media", true, false)]
    [InlineData("anything-else", false, false)]
    public void The_API_key_reads_only_what_users_may_see(string bucket, bool read, bool write) =>
        Assert.Equal((read, write), TalentReservoir.Infrastructure.Storage.GarageBootstrapper.ApiAccess(bucket));
}
