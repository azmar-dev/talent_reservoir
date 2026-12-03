using MimeKit;

namespace TalentReservoir.Infrastructure.Messaging;

/// <summary>
/// One definition of an acceptable address for every place that stores one: a bare addr-spec that
/// MimeKit parses back to the same string. Stops addresses that would later fail to send (and block
/// the outbox) and any header injection (review M2).
/// </summary>
public static class EmailAddressRules
{
    public static bool IsValid(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 254 || value.Trim() != value) return false;
        if (value.AsSpan().IndexOfAny('\r', '\n') >= 0 || value.Contains('"', StringComparison.Ordinal)) return false;
        return MailboxAddress.TryParse(ParserOptions.Default, value, out var mailbox)
               && string.IsNullOrEmpty(mailbox.Name)
               && string.Equals(mailbox.Address, value, StringComparison.Ordinal)
               && value.IndexOf('@', StringComparison.Ordinal) is > 0 and var at && at < value.Length - 1;
    }
}
