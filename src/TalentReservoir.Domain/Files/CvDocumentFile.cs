using TalentReservoir.Domain.Common;

namespace TalentReservoir.Domain.Files;

/// <summary>Another file whose normalized text equals an existing document's (doc 03 §5.2): linked, not extracted again.</summary>
public sealed class CvDocumentFile : IOrgScoped
{
    public Guid OrgId { get; set; }
    public Guid DocumentId { get; set; }
    public required byte[] FileSha256 { get; set; }
    public DateTimeOffset LinkedAt { get; set; }
}
