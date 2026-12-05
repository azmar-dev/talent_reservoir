namespace TalentReservoir.Infrastructure.Demo;

/// <summary>One generated historical application email; <see cref="Job"/> is the hidden truth (-1: names no job).</summary>
public sealed record SyntheticEmail(string Subject, string FromName, DateTimeOffset ReceivedAt, int Job);

/// <summary>
/// A synthetic historical mailbox (rule 8: no real data) for the backlog acceptance test and <c>seed-backlog</c>
/// (doc 10 Phase 9: "2,000 emails with 8 hidden jobs"). Each hidden job has its own wording, synonyms and a date
/// range; subjects mix reply prefixes, sender names, reference numbers, typos and casing, and about 8 % name no job
/// at all ("My CV", "Application").
/// </summary>
public static class SyntheticBacklog
{
    /// <summary>Title, other ways people wrote it, and the months the job was open (relative to the backlog start).</summary>
    public static readonly (string Title, string[] Words, int FromMonth, int ToMonth)[] Jobs =
    [
        ("Accountant", ["Accountant", "Accountant", "Accounting officer", "Accountant post"], 0, 3),
        ("Software Engineer", ["Software Engineer", "Software Developer", "Software Engineer", "Backend developer"], 1, 6),
        ("Civil Engineer", ["Civil Engineer", "Civil Engineer", "Site engineer (civil)", "Civil Engineering"], 2, 5),
        ("HR Officer", ["HR Officer", "Human Resources Officer", "HR Officer", "Human Resources"], 4, 8),
        ("Sales Representative", ["Sales Representative", "Sales Rep", "Sales Representative", "Sales executive"], 3, 9),
        ("Data Analyst", ["Data Analyst", "Data Analyst", "Data analysis", "Business Data Analyst"], 6, 10),
        ("Logistics Coordinator", ["Logistics Coordinator", "Logistics coordinator", "Logistic Coordinator", "Supply chain coordinator"], 7, 11),
        ("Graphic Designer", ["Graphic Designer", "Graphic designer", "Graphics Designer", "Designer (graphic)"], 8, 12),
    ];

    private static readonly string[] Prefixes = ["", "", "", "", "RE: ", "Re: ", "FW: ", "Fwd: ", "RE: RE: "];

    private static readonly string[] Forms =
    [
        "{0}", "{0}", "Application for {0}", "Application for the {0} position", "Applying for {0} vacancy", "{0} - CV", "CV - {0}",
        "{0} application", "Job application: {0}", "{0} vacancy (ref {2})", "{1} - {0}", "{0} | {1}", "Application – {0} – {1}",
        "Re {0} job ref {2}/{3}", "Interested in the {0} role", "{0} position {3}", "Resume for {0}",
    ];

    private static readonly string[] NoJob = ["CV", "My CV", "Application", "Job application", "Resume attached", "", "Hello", "Please find my CV attached"];

    private static readonly string[] First = ["Avery", "Jordan", "Riley", "Morgan", "Casey", "Taylor", "Rowan", "Quinn", "Emerson", "Hayden", "Lena", "Omar", "Soren", "Yara", "Ilya", "Milan", "Kai", "Dana"];
    private static readonly string[] Last = ["Ashdown", "Brightwell", "Carrow", "Dunmore", "Ellery", "Fairbank", "Greaves", "Holloway", "Kerrigan", "Larkin", "Mowbray", "Northcott", "Pemberton", "Stanmore"];

    public static List<SyntheticEmail> Generate(int count, DateTimeOffset start, int seed = 7)
    {
        var random = new Random(seed);
        var emails = new List<SyntheticEmail>(count);
        for (var i = 0; i < count; i++)
        {
            var name = $"{First[random.Next(First.Length)]} {Last[random.Next(Last.Length)]}";
            var noJob = random.NextDouble() < 0.08;
            var job = noJob ? random.Next(Jobs.Length) : Weighted(random);
            var (_, words, from, to) = Jobs[job];
            var received = start.AddMonths(from).AddDays(random.NextDouble() * Math.Max(1, (to - from) * 30));
            string subject;
            if (noJob)
            {
                subject = NoJob[random.Next(NoJob.Length)] + (random.NextDouble() < 0.4 ? " - " + name : "");
            }
            else
            {
                var role = words[random.Next(words.Length)];
                if (random.NextDouble() < 0.08) role = Typo(role, random);
                role = random.Next(4) switch { 0 => role.ToLowerInvariant(), 1 => role.ToUpperInvariant(), _ => role };
                subject = string.Format(System.Globalization.CultureInfo.InvariantCulture, Forms[random.Next(Forms.Length)],
                    role, name, random.Next(10, 99), received.Year);
            }
            subject = Prefixes[random.Next(Prefixes.Length)] + subject;
            emails.Add(new SyntheticEmail(subject.Trim(), name, received, noJob ? -1 : job));
        }
        return emails;
    }

    /// <summary>Some jobs drew many more applicants than others, as in real mailboxes.</summary>
    private static int Weighted(Random random)
    {
        int[] weights = [22, 18, 12, 10, 14, 9, 8, 7];
        var roll = random.Next(weights.Sum());
        for (var i = 0; i < weights.Length; i++)
        {
            if (roll < weights[i]) return i;
            roll -= weights[i];
        }
        return 0;
    }

    /// <summary>One letter dropped or doubled, the way subjects are mistyped.</summary>
    private static string Typo(string word, Random random)
    {
        var letters = Enumerable.Range(1, Math.Max(1, word.Length - 2)).Where(i => char.IsLetter(word[i])).ToList();
        if (letters.Count == 0) return word;
        var at = letters[random.Next(letters.Count)];
        return random.Next(2) == 0 ? word.Remove(at, 1) : word.Insert(at, word[at].ToString());
    }
}
