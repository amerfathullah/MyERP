using System;
using System.Collections.Generic;
using System.Linq;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.CRM.Entities;

/// <summary>
/// A single note-thread entry attachable to a Lead (and, in future, other CRM parents).
/// Distinct from the flat free-text Notes field already on Lead/Opportunity/Prospect/Contract —
/// this models a chronological, multi-author note thread. Maps to ERPNext CRM Note child table.
/// </summary>
public class CrmNote : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }

    /// <summary>Parent entity type, e.g. "Lead", "Opportunity".</summary>
    public string ParentType { get; set; } = null!;
    public Guid ParentId { get; set; }

    public string NoteText { get; set; } = null!;
    public Guid AddedByUserId { get; set; }
    public DateTime AddedOn { get; set; }

    protected CrmNote() { }

    public CrmNote(Guid id, string parentType, Guid parentId, string noteText, Guid addedByUserId, Guid? tenantId = null)
        : base(id)
    {
        ParentType = Check.NotNullOrWhiteSpace(parentType, nameof(parentType), CrmNoteConsts.MaxParentTypeLength);
        ParentId = Check.NotDefaultOrNull<Guid>(parentId, nameof(parentId));
        NoteText = Check.NotNullOrWhiteSpace(noteText, nameof(noteText), CrmNoteConsts.MaxNoteTextLength);
        AddedByUserId = addedByUserId;
        AddedOn = DateTime.UtcNow;
        TenantId = tenantId;
    }

    public void UpdateNoteText(string noteText)
    {
        NoteText = Check.NotNullOrWhiteSpace(noteText, nameof(noteText), CrmNoteConsts.MaxNoteTextLength);
    }

    /// <summary>
    /// Resolves <c>(AddedByUserId, AddedOn)</c> for a newly added CRM note per ERPNext commit e3757ac8bf
    /// (<c>CRMNote.set_note_author</c> / <c>get_lead_notes</c>):
    /// preserves supplied original attribution ONLY when an identical note exists on one of the document's
    /// <paramref name="sourceLeadIds"/> (<c>ParentType == "Lead"</c>), preventing forged or cross-lead
    /// attribution from unrelated Leads or Opportunities.
    /// </summary>
    public static (Guid AddedByUserId, DateTime AddedOn) ResolveNoteAttribution(
        string noteText,
        Guid? suppliedAddedByUserId,
        DateTime? suppliedAddedOn,
        Guid currentUserId,
        DateTime currentUtcNow,
        IReadOnlySet<Guid>? sourceLeadIds,
        IEnumerable<CrmNoteAttributionCandidate>? existingNotes)
    {
        if (suppliedAddedByUserId.HasValue
            && suppliedAddedByUserId.Value != Guid.Empty
            && suppliedAddedOn.HasValue
            && sourceLeadIds != null
            && sourceLeadIds.Count > 0
            && existingNotes != null)
        {
            var matched = existingNotes.Any(n =>
                string.Equals(n.ParentType, "Lead", StringComparison.OrdinalIgnoreCase)
                && sourceLeadIds.Contains(n.ParentId)
                && string.Equals(n.NoteText, noteText, StringComparison.Ordinal)
                && n.AddedByUserId == suppliedAddedByUserId.Value
                && n.AddedOn == suppliedAddedOn.Value);

            if (matched)
            {
                return (suppliedAddedByUserId.Value, suppliedAddedOn.Value);
            }
        }

        return (currentUserId, currentUtcNow);
    }
}

public readonly record struct CrmNoteAttributionCandidate(
    string ParentType,
    Guid ParentId,
    string NoteText,
    Guid AddedByUserId,
    DateTime AddedOn);
