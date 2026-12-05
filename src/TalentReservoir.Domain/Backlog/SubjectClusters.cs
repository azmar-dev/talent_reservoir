using System.Security.Cryptography;
using System.Text;

namespace TalentReservoir.Domain.Backlog;

/// <summary>A subject key and the backlog emails that have it.</summary>
public sealed record SubjectGroup(string Key, int Emails, DateTimeOffset First, DateTimeOffset Last);

/// <summary>Similar subject keys, labelled by the most frequent one (doc 03 §7: "Accountant (214 emails, Jan–Mar 2024)").</summary>
public sealed record SubjectCluster(string Id, string Label, int Emails, DateTimeOffset First, DateTimeOffset Last, IReadOnlyList<SubjectGroup> Members);

/// <summary>
/// Groups subject keys (ADR 0015). Leader clustering: keys are taken from the most to the least frequent; each joins
/// the most similar existing cluster whose leader is at least <see cref="Threshold"/> alike, or starts a new one. The
/// result is deterministic for the same input, frequent spellings lead, and rare typos join them. Empty keys ("CV",
/// "Application") carry no role and are left out.
/// </summary>
public static class SubjectClusters
{
    public const double Threshold = 0.6;

    public static List<SubjectCluster> Build(IEnumerable<SubjectGroup> groups, double threshold = Threshold)
    {
        var ordered = groups.Where(g => g.Key.Length > 0).OrderByDescending(g => g.Emails).ThenBy(g => g.Key, StringComparer.Ordinal).ToList();
        var leaders = new List<(string Key, SubjectKey.KeyProfile Profile, List<SubjectGroup> Members)>();
        foreach (var g in ordered)
        {
            var best = -1;
            var bestScore = threshold;
            var profile = new SubjectKey.KeyProfile(g.Key);
            for (var i = 0; i < leaders.Count; i++)
            {
                var score = SubjectKey.Similarity(profile, leaders[i].Profile);
                if (score >= bestScore && (best < 0 || score > bestScore))
                {
                    best = i;
                    bestScore = score;
                }
            }
            if (best < 0) leaders.Add((g.Key, profile, [g]));
            else leaders[best].Members.Add(g);
        }
        return [.. leaders
            .Select(l => new SubjectCluster(IdFor(l.Key), l.Key, l.Members.Sum(m => m.Emails), l.Members.Min(m => m.First), l.Members.Max(m => m.Last), l.Members))
            .OrderByDescending(c => c.Emails).ThenBy(c => c.Label, StringComparer.Ordinal)];
    }

    /// <summary>Stable while the leading key stays the same: a short hash, so a cluster can be linked to.</summary>
    public static string IdFor(string leaderKey) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(leaderKey)))[..12];
}
