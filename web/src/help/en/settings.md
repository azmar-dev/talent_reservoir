# Settings

Settings that shape how candidate data is read and searched, for everyone in your organization.

## Skills & synonyms {#skills}

The skills found in CVs, with how many candidates have each. Different people write the same skill differently ("MS Excel", "Excel", "Microsoft Excel"). Merging tells {{product}} they are the same.

1. Type in **Find a skill** to narrow the list.
2. On the skill to retire, choose the skill to keep in **Merge into**, then click **Merge**.

After merging:

- the retired skill becomes a **synonym** of the kept one ("synonym of Excel"), and its own synonyms follow,
- candidates who had the retired skill now have the kept one, so profiles, scoring and search filters treat them as one,
- new CVs that mention the synonym get the kept skill.

Merging cannot be undone from this page, so check the names first.

## File lifecycle and networks {#later}

Coming in a later release:

- **File lifecycle:** what happens to old CV *files* (not the candidate data, which is always kept): move them to compressed storage, or remove the file bytes after a number of months.
- **Allowed networks:** the office and VPN address ranges from which {{product}} may be used.
