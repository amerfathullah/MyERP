using System;
using System.Collections.Generic;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.CRM.Entities;

public class Lead : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }

    public string LeadNumber { get; set; } = null!;
    public string FirstName { get; set; } = null!;
    public string? LastName { get; set; }
    public string? CompanyName { get; set; }
    public string? Email { get; set; }
    public string? Phone { get; set; }
    public string? MobileNo { get; set; }
    public string? JobTitle { get; set; }
    public string? Website { get; set; }

    public LeadStatus Status { get; private set; }
    public LeadSource Source { get; set; }

    /// <summary>
    /// When true, prevents conversions to Customer/Opportunity/Quotation (PR #60227 / commit 2e7807e09c).
    /// </summary>
    public bool Disabled { get; set; }

    // Location
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }

    // Qualification
    public string? Industry { get; set; }
    public decimal? AnnualRevenue { get; set; }
    public Guid? AssignedUserId { get; set; }

    // Conversion
    public Guid? ConvertedCustomerId { get; set; }
    public Guid? ConvertedOpportunityId { get; set; }

    public Guid CompanyId { get; set; }
    public string? Notes { get; set; }

    // Campaign & UTM tracking (per ERPNext Lead doctype utm_analytics_section)
    public string? CampaignName { get; set; }
    public string? UtmCampaign { get; set; }
    public string? UtmSource { get; set; }
    public string? UtmMedium { get; set; }

    protected Lead() { }

    public Lead(Guid id, Guid companyId, string leadNumber, string firstName, Guid? tenantId = null)
        : base(id)
    {
        CompanyId = companyId;
        LeadNumber = leadNumber;
        FirstName = firstName;
        Status = LeadStatus.New;
        TenantId = tenantId;
    }

    public string GetFullName() =>
        string.IsNullOrWhiteSpace(LastName) ? FirstName : $"{FirstName} {LastName}";

    /// <summary>Creates a note-thread entry for this Lead. Callers are responsible for persisting
    /// it via its own <see cref="CrmNote"/> repository — notes are independent aggregates, not a
    /// child collection of Lead, since the same note type is meant to attach to other parents too.</summary>
    public CrmNote AddNote(Guid noteId, string noteText, Guid addedByUserId) =>
        new(noteId, "Lead", Id, noteText, addedByUserId, TenantId);

    public void MarkOpen()
    {
        if (Status != LeadStatus.New)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = LeadStatus.Open;
    }

    public void MarkInterested()
    {
        if (Status is not (LeadStatus.New or LeadStatus.Open or LeadStatus.Replied))
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = LeadStatus.Interested;
    }

    public void Qualify()
    {
        if (Status is not (LeadStatus.Open or LeadStatus.Interested or LeadStatus.Replied))
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = LeadStatus.Qualified;
    }

    public void ConvertToOpportunity(Guid opportunityId)
    {
        if (Status is not (LeadStatus.Qualified or LeadStatus.Interested or LeadStatus.Open or LeadStatus.Replied))
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = LeadStatus.Converted;
        ConvertedOpportunityId = opportunityId;
    }

    /// <summary>
    /// Converts this Lead to a Customer.
    /// Per ERPNext PR #59907 / commit eb445464ca: leads in Do Not Contact status can also be converted to Customer.
    /// </summary>
    public void ConvertToCustomer(Guid customerId)
    {
        var canConvertFromOpportunity = Status == LeadStatus.Converted
            && ConvertedOpportunityId.HasValue
            && !ConvertedCustomerId.HasValue;

        if (!canConvertFromOpportunity
            && Status is not (LeadStatus.New or LeadStatus.Open or LeadStatus.Replied or LeadStatus.Interested or LeadStatus.Qualified or LeadStatus.DoNotContact))
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = LeadStatus.Converted;
        ConvertedCustomerId = customerId;
    }

    /// <summary>
    /// Reverts conversion when linked Customer is deleted (per ERPNext Customer on_trash gotcha #182).
    /// Resets status to Interested and clears ConvertedCustomerId.
    /// </summary>
    public void RevertCustomer()
    {
        if (Status == LeadStatus.Converted)
        {
            Status = LeadStatus.Interested;
            ConvertedCustomerId = null;
        }
    }

    public void MarkLost()
    {
        if (Status == LeadStatus.Converted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = LeadStatus.Lost;
    }

    public void MarkDoNotContact()
    {
        Status = LeadStatus.DoNotContact;
    }

    public void Reopen()
    {
        if (Status is not (LeadStatus.Lost or LeadStatus.DoNotContact))
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = LeadStatus.Open;
    }

    /// <summary>
    /// Resolves phone and mobile number to sync from a linked Contact to its Lead per ERPNext PR #63884
    /// (<c>crm/utils.py: get_lead_phone_numbers</c>): returns primary phone/mobile when set (or empty when
    /// no phone numbers exist), and falls back to the first contact phone number for both fields when none
    /// is marked primary.
    /// </summary>
    public static (string Phone, string MobileNo) ResolveLeadPhoneNumbers(
        string? primaryPhone,
        string? primaryMobileNo,
        IReadOnlyList<string>? contactPhoneNumbers)
    {
        if (!string.IsNullOrWhiteSpace(primaryPhone)
            || !string.IsNullOrWhiteSpace(primaryMobileNo)
            || contactPhoneNumbers == null
            || contactPhoneNumbers.Count == 0)
        {
            return (primaryPhone?.Trim() ?? string.Empty, primaryMobileNo?.Trim() ?? string.Empty);
        }

        var first = contactPhoneNumbers[0]?.Trim() ?? string.Empty;
        return (first, first);
    }
}
