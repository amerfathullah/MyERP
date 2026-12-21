using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.CRM.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.CRM.DomainServices;

/// <summary>
/// Lead Manager — handles auto-status transitions, email uniqueness, and contact auto-creation.
/// 
/// Per ERPNext lead.py:
/// - Status auto-detection: first email → Open (if New)
/// - Email uniqueness: configurable via CRM Settings (duplicate leads blocked)
/// - Contact auto-creation: on qualify/convert, creates Contact entity from Lead fields
/// - Lead→Customer inference: company_name set → Company type, else Individual
/// 
/// Per gotcha #2656: Lead Management - status auto-detection, email uniqueness, contact auto-creation
/// </summary>
public class LeadManager : DomainService
{
    private readonly IRepository<Lead, Guid> _leadRepository;

    public LeadManager(IRepository<Lead, Guid> leadRepository)
    {
        _leadRepository = leadRepository;
    }

    /// <summary>
    /// Validates email uniqueness for the lead.
    /// Per ERPNext: prevents duplicate leads with the same email address.
    /// </summary>
    public async Task ValidateEmailUniquenessAsync(string? email, Guid? excludeLeadId = null)
    {
        if (string.IsNullOrWhiteSpace(email)) return;

        var query = await _leadRepository.GetQueryableAsync();
        var duplicate = query.Any(l =>
            l.Email == email
            && l.Status != LeadStatus.Converted
            && l.Status != LeadStatus.DoNotContact
            && (!excludeLeadId.HasValue || l.Id != excludeLeadId.Value));

        if (duplicate)
        {
            throw new BusinessException("MyERP:03022")
                .WithData("email", email);
        }
    }

    /// <summary>
    /// Auto-advances status from New to Open on first interaction (email/reply).
    /// Per ERPNext: set_status checks for any Communication → auto-transitions to Open.
    /// Only fires when current status is New.
    /// </summary>
    public static void AutoAdvanceOnInteraction(Lead lead)
    {
        if (lead.Status == LeadStatus.New)
        {
            lead.MarkOpen();
        }
    }

    /// <summary>
    /// Determines the customer type based on Lead fields.
    /// Per ERPNext: company_name → "Company" type, else "Individual".
    /// </summary>
    public static string InferCustomerType(Lead lead) =>
        !string.IsNullOrWhiteSpace(lead.CompanyName) ? "Company" : "Individual";

    /// <summary>
    /// Builds a Contact creation data payload from Lead fields.
    /// Per ERPNext: on qualify/convert, creates Contact with first/last name, email, phone.
    /// Returns null if Lead has no contact information.
    /// </summary>
    public static ContactFromLead? BuildContactFromLead(Lead lead)
    {
        if (string.IsNullOrWhiteSpace(lead.Email) && string.IsNullOrWhiteSpace(lead.Phone)
            && string.IsNullOrWhiteSpace(lead.MobileNo))
            return null;

        return new ContactFromLead
        {
            FirstName = lead.FirstName,
            LastName = lead.LastName,
            Email = lead.Email,
            Phone = lead.Phone,
            MobileNo = lead.MobileNo,
            CompanyName = lead.CompanyName,
        };
    }

    /// <summary>
    /// Resolves <c>AddedBy</c> and <c>AddedOn</c> authorship on CRM Notes per ERPNext PRs #72114 &amp; #72160
    /// (<c>crm/utils.py: CRMNote.set_note_authors</c> &amp; <c>get_lead_notes</c>):
    /// - Existing saved notes always keep their original <c>(AddedBy, AddedOn)</c> (preventing spoofing on edit).
    /// - Newly added notes keep supplied <c>(AddedBy, AddedOn)</c> ONLY when both are set and the exact
    ///   <c>(Note, AddedBy, AddedOn)</c> exists on a source Lead of the document; otherwise stamps
    ///   <paramref name="currentUser"/> and <paramref name="now"/>.
    /// </summary>
    public static IReadOnlyList<CrmNoteAuthorState> ResolveCrmNoteAuthors(
        IReadOnlyList<CrmNoteAuthorState>? currentNotes,
        IReadOnlyDictionary<Guid, CrmNoteAuthorState>? previousSavedNotes,
        IReadOnlySet<CrmNoteKey>? sourceLeadNoteKeys,
        string currentUser,
        DateTime now)
    {
        if (currentNotes == null || currentNotes.Count == 0)
        {
            return Array.Empty<CrmNoteAuthorState>();
        }

        var result = new List<CrmNoteAuthorState>(currentNotes.Count);
        foreach (var row in currentNotes)
        {
            if (row.NoteId != Guid.Empty
                && previousSavedNotes != null
                && previousSavedNotes.TryGetValue(row.NoteId, out var saved))
            {
                result.Add(row with { AddedBy = saved.AddedBy, AddedOn = saved.AddedOn });
                continue;
            }

            var isCopiedFromSourceLead = !string.IsNullOrWhiteSpace(row.AddedBy)
                && row.AddedOn.HasValue
                && sourceLeadNoteKeys != null
                && sourceLeadNoteKeys.Contains(new CrmNoteKey(row.Note ?? string.Empty, row.AddedBy.Trim(), row.AddedOn.Value));

            if (isCopiedFromSourceLead)
            {
                result.Add(row);
            }
            else
            {
                result.Add(row with { AddedBy = currentUser, AddedOn = now });
            }
        }

        return result;
    }

    /// <summary>
    /// Extracts the source Lead IDs eligible for copied CRM Note authorship lookup per ERPNext PR #72160
    /// (<c>Opportunity.get_source_leads</c> &amp; <c>Prospect.get_source_leads</c>).
    /// </summary>
    public static IReadOnlyList<Guid> GetSourceLeadIdsForCrmNotes(
        string? documentType,
        string? opportunityFrom = null,
        Guid? partyId = null,
        IEnumerable<Guid>? prospectLeadIds = null)
    {
        if (string.Equals(documentType?.Trim(), "Opportunity", StringComparison.OrdinalIgnoreCase))
        {
            return string.Equals(opportunityFrom?.Trim(), "Lead", StringComparison.OrdinalIgnoreCase)
                && partyId.HasValue && partyId.Value != Guid.Empty
                ? new[] { partyId.Value }
                : Array.Empty<Guid>();
        }

        if (string.Equals(documentType?.Trim(), "Prospect", StringComparison.OrdinalIgnoreCase))
        {
            return prospectLeadIds?.Where(id => id != Guid.Empty).Distinct().ToList()
                ?? (IReadOnlyList<Guid>)Array.Empty<Guid>();
        }

        return Array.Empty<Guid>();
    }

    /// <summary>
    /// Validates that a Lead's email address does not match the Lead Owner user's email address
    /// (comparing against the owner's email rather than opaque user ID) per ERPNext PR #69638
    /// (<c>lead.py: validate_email_id</c>).
    /// </summary>
    public static void ValidateLeadEmailNotOwnerEmail(string? leadEmail, string? leadOwnerEmail)
    {
        if (string.IsNullOrWhiteSpace(leadEmail) || string.IsNullOrWhiteSpace(leadOwnerEmail))
        {
            return;
        }

        if (string.Equals(leadEmail.Trim(), leadOwnerEmail.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", "email")
                .WithData("detail", "Lead Owner cannot be same as the Lead Email Address.");
        }
    }

    /// <summary>
    /// Resolves the Contact full name created during portal signup when checking whether a user's
    /// resolved email already has a linked Contact on the alternate party type (<c>Customer</c> / <c>Supplier</c>)
    /// per ERPNext PR #69638 (<c>portal/utils.py: create_customer_or_supplier</c>).
    /// </summary>
    public static string ResolvePortalPartyContactFullName(
        string fullName,
        string targetPartyType,
        bool existsInAlternatePartyType)
    {
        var baseName = fullName?.Trim() ?? string.Empty;
        if (!existsInAlternatePartyType || string.IsNullOrWhiteSpace(targetPartyType))
        {
            return baseName;
        }

        return $"{baseName}-{targetPartyType.Trim()}";
    }

    private const int PhoneNumberMatchLength = 10;
    private const int MinimumPhoneNumberLength = 7;

    /// <summary>
    /// Extracts digits from a phone number and strips leading zeros per ERPNext PR #61489
    /// (<c>crm/doctype/utils.py: strip_number</c>), e.g. <c>"+91 78883-83332"</c> → <c>"917888383332"</c>.
    /// </summary>
    public static string? StripPhoneNumberDigits(string? number)
    {
        if (string.IsNullOrWhiteSpace(number))
        {
            return null;
        }

        var digits = new string(number.Where(char.IsDigit).ToArray()).TrimStart('0');
        return digits.Length == 0 ? null : digits;
    }

    /// <summary>
    /// Returns the trailing 10 digits (minimum 7) used to compare Call Log phone numbers across
    /// varying country/trunk prefixes per ERPNext PR #61489 (<c>crm/doctype/utils.py: get_phone_number_key</c>).
    /// </summary>
    public static string? GetNormalizedPhoneNumberKey(string? number)
    {
        var digits = StripPhoneNumberDigits(number);
        if (string.IsNullOrEmpty(digits) || digits.Length < MinimumPhoneNumberLength)
        {
            return null;
        }

        return digits.Length <= PhoneNumberMatchLength
            ? digits
            : digits[^PhoneNumberMatchLength..];
    }

    /// <summary>
    /// Matches candidate Lead/Contact records whose phone numbers normalize to the same trailing key
    /// as <paramref name="incomingNumber"/> per ERPNext PR #61489.
    /// </summary>
    public static IReadOnlyList<T> MatchRecordsByPhoneNumber<T>(
        string? incomingNumber,
        IEnumerable<(T RecordId, string? Phone)>? candidates)
        where T : notnull
    {
        var key = GetNormalizedPhoneNumberKey(incomingNumber);
        if (key == null || candidates == null)
        {
            return Array.Empty<T>();
        }

        var seen = new HashSet<T>();
        var matches = new List<T>();
        foreach (var (recordId, phone) in candidates)
        {
            if (GetNormalizedPhoneNumberKey(phone) == key && seen.Add(recordId))
            {
                matches.Add(recordId);
            }
        }

        return matches;
    }

    /// <summary>
    /// Validates that an Opportunity's Contact and Address remain linked to the Opportunity's party
    /// whenever either link or the party changes per ERPNext PR #60177 (<c>opportunity.py: validate_party_contact_and_address</c>).
    /// </summary>
    public static void ValidateOpportunityContactAndAddressLinkedToParty(
        string partyType,
        string partyName,
        bool partyChanged,
        (string? Name, bool Changed, bool IsLinkedToParty) contact,
        (string? Name, bool Changed, bool IsLinkedToParty) address)
    {
        if (string.IsNullOrWhiteSpace(partyName))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(contact.Name) && (contact.Changed || partyChanged) && !contact.IsLinkedToParty)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Contact {contact.Name.Trim()} is not linked to {partyType} {partyName.Trim()}.");
        }

        if (!string.IsNullOrWhiteSpace(address.Name) && (address.Changed || partyChanged) && !address.IsLinkedToParty)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Address {address.Name.Trim()} is not linked to {partyType} {partyName.Trim()}.");
        }
    }

    /// <summary>
    /// Strips HTML tags from public Contact Us form subjects per ERPNext PR #60809
    /// (<c>templates/utils.py: send_message</c>) to prevent HTML injection in Lead/Opportunity subjects.
    /// </summary>
    public static string SanitizeContactFormSubject(string? subject)
    {
        if (string.IsNullOrWhiteSpace(subject))
        {
            return "Website Query";
        }

        var stripped = System.Text.RegularExpressions.Regex.Replace(subject, "<[^>]*>", string.Empty).Trim();
        return string.IsNullOrEmpty(stripped) ? "Website Query" : stripped;
    }
}

public readonly record struct CrmNoteKey(string Note, string AddedBy, DateTime AddedOn);

public sealed record CrmNoteAuthorState(
    Guid NoteId,
    string Note,
    string? AddedBy,
    DateTime? AddedOn);

/// <summary>
/// Contact creation data derived from a Lead.
/// </summary>
public record ContactFromLead
{
    public string FirstName { get; init; } = null!;
    public string? LastName { get; init; }
    public string? Email { get; init; }
    public string? Phone { get; init; }
    public string? MobileNo { get; init; }
    public string? CompanyName { get; init; }
}
