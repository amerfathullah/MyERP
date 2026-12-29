using System;
using System.Collections.Generic;
using MyERP.Sales;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Sales.Entities;

/// <summary>
/// Customer master data.
/// Maps to ERPNext selling/doctype/customer.
/// </summary>
public class Customer : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    public string Name { get; private set; } = null!;
    public string? CustomerCode { get; set; }

    /// <summary>Tax Identification Number — required for LHDN e-Invoice.</summary>
    public string? Tin { get; set; }

    /// <summary>Business registration number (BRN/SSM).</summary>
    public string? RegistrationNumber { get; set; }

    /// <summary>SST registration number.</summary>
    public string? SstRegistrationNumber { get; set; }

    /// <summary>ID type for LHDN (e.g., BRN, NRIC, PASSPORT, ARMY).</summary>
    public string? IdType { get; set; }

    /// <summary>ID value corresponding to IdType.</summary>
    public string? IdValue { get; set; }

    public string? ContactPerson { get; set; }
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public string? Website { get; set; }

    // Address
    public string? Address { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? Country { get; set; }

    /// <summary>Default receivable account for this customer.</summary>
    public Guid? DefaultReceivableAccountId { get; set; }

    /// <summary>Default billing currency for this customer (e.g., "USD", "MYR").</summary>
    public string? DefaultCurrency { get; set; }

    public bool IsActive { get; set; } = true;

    /// <summary>Credit limit in company currency. 0 = no limit.</summary>
    public decimal CreditLimit { get; set; }

    /// <summary>
    /// SO-specific credit limit bypass — unlike CustomerCreditLimit.BypassCreditLimitCheck
    /// (a blanket bypass checked everywhere), this only skips the check at Sales Order submit.
    /// Delivery Note and Sales Invoice submit still enforce the credit limit normally.
    /// </summary>
    public bool BypassCreditLimitCheckAtSalesOrder { get; set; }

    /// <summary>For inter-company: the Company this customer represents (bidirectional link).</summary>
    public Guid? RepresentsCompanyId { get; set; }

    /// <summary>Customer group for categorization, defaults, and reporting.</summary>
    public Guid? CustomerGroupId { get; set; }

    /// <summary>Sales territory for this customer.</summary>
    public Guid? TerritoryId { get; set; }

    /// <summary>Loyalty program for automatic point earning on invoices.</summary>
    public Guid? LoyaltyProgramId { get; set; }

    /// <summary>Customer's current loyalty tier (updated on earn, return, and cancel per ERPNext).</summary>
    public string? LoyaltyProgramTier { get; set; }

    /// <summary>Default payment terms template (auto-applied to invoices for this customer).</summary>
    public Guid? DefaultPaymentTermsTemplateId { get; set; }

    /// <summary>Default Selling Price List — fetched onto new Sales Orders/Invoices for this customer.</summary>
    public Guid? DefaultPriceListId { get; set; }

    /// <summary>
    /// When true, this customer is restricted to specific companies (per PR #57258/#57352).
    /// Transactions in companies not in the AllowedCompanies list will be blocked.
    /// </summary>
    public bool RestrictToCompanies { get; set; }

    /// <summary>Allow Sales Invoice creation without a Sales Order for this customer (exempts the Selling Settings requirement).</summary>
    public bool SoRequired { get; set; }

    /// <summary>Frozen customers cannot be transacted with except by the company's frozen-entries role (ERPNext is_frozen).</summary>
    public bool IsFrozen { get; set; }

    /// <summary>Allow Sales Invoice creation without a Delivery Note for this customer (exempts the Selling Settings requirement).</summary>
    public bool DnRequired { get; set; }

    /// <summary>Source Lead ID if customer was converted from a Lead (PR #50665 / commit 310099f4cd).</summary>
    public Guid? LeadId { get; set; }

    /// <summary>Source Opportunity ID if customer was converted from an Opportunity (PR #50665 / commit 310099f4cd).</summary>
    public Guid? OpportunityId { get; set; }

    /// <summary>Source Prospect ID if customer was converted from a Prospect (PR #50665 / commit 310099f4cd).</summary>
    public Guid? ProspectId { get; set; }

    /// <summary>
    /// Blocks saving or submitting Sales Orders, Delivery Notes, Sales Invoices and POS Invoices for this customer.
    /// Maps to ERPNext selling/doctype/customer on_hold (PR #59303 / commit d75b957ce0).
    /// </summary>
    public bool OnHold { get; set; }

    /// <summary>
    /// Date until which the customer is on hold. Null = blocked indefinitely.
    /// Maps to ERPNext selling/doctype/customer release_date.
    /// </summary>
    public DateTime? ReleaseDate { get; set; }

    /// <summary>
    /// Whether customer is currently blocked (as of UTC today).
    /// Per ERPNext PR #63162 (<c>customer.py: is_customer_blocked</c>): released ON <see cref="ReleaseDate"/>
    /// (<c>today &lt; release_date</c> blocks).
    /// </summary>
    public bool IsBlocked => OnHold && (!ReleaseDate.HasValue || DateTime.UtcNow.Date < ReleaseDate.Value.Date);

    /// <summary>
    /// Whether customer is blocked as of the given date.
    /// Per ERPNext PR #63162: released on <see cref="ReleaseDate"/> (<c>asOfDate &lt; ReleaseDate</c> blocks).
    /// </summary>
    public bool IsBlockedOn(DateTime asOfDate)
    {
        if (!OnHold) return false;
        return !ReleaseDate.HasValue || asOfDate.Date < ReleaseDate.Value.Date;
    }

    /// <summary>
    /// Determines whether Customer On Hold blocking applies to a selling document per ERPNext PR #63162
    /// (<c>selling_controller.py: ensure_customer_is_not_blocked</c>):
    /// exempts Quotations, consolidated POS invoices (whose source POS invoices already passed),
    /// and return documents (Sales Return / Credit Note).
    /// </summary>
    public static bool ShouldEnforceHoldOnDocument(string? docType, bool isConsolidated, bool isReturn)
    {
        if (isConsolidated || isReturn)
            return false;

        if (string.Equals(docType?.Trim(), "Quotation", StringComparison.OrdinalIgnoreCase))
            return false;

        return true;
    }

    /// <summary>How often the customer is emailed a statement of accounts. Null = never, the default.</summary>
    public StatementFrequency? StatementFrequency { get; private set; }

    /// <summary>Date of the first scheduled statement; the later ones are counted from it.</summary>
    public DateTime? StatementStartDate { get; private set; }

    /// <summary>Statement date of the last scheduled statement that was sent. Kept when the schedule changes.</summary>
    public DateTime? LastStatementDate { get; set; }

    /// <summary>Opts the customer in to scheduled statement emails, or out when <paramref name="frequency"/> is null.</summary>
    public void SetStatementSchedule(StatementFrequency? frequency, DateTime? startDate)
    {
        if (frequency.HasValue && !startDate.HasValue)
            throw new ArgumentNullException(nameof(startDate));
        if (frequency.HasValue && string.IsNullOrWhiteSpace(Email))
            throw new BusinessException(MyERPDomainErrorCodes.RecipientEmailRequired)
                .WithData("reason", "Scheduled statements need the customer's email address");

        StatementFrequency = frequency;
        StatementStartDate = frequency.HasValue ? startDate!.Value.Date : null;
    }

    /// <summary>
    /// The scheduled statement date that is still to be sent on <paramref name="today"/>, or null.
    /// When several were missed only the latest is due, like ERPNext, which moves its next date past today.
    /// </summary>
    public DateTime? GetDueStatementDate(DateTime today)
    {
        if (StatementFrequency is not { } frequency || StatementStartDate is not { } start || start > today.Date)
            return null;

        DateTime latest;
        if (frequency is Sales.StatementFrequency.Monthly or Sales.StatementFrequency.Quarterly)
        {
            // Counted from the start date, so a schedule starting on the 31st returns to it after February
            var step = frequency == Sales.StatementFrequency.Monthly ? 1 : 3;
            var periods = ((today.Year - start.Year) * 12 + today.Month - start.Month) / step;
            latest = start.AddMonths(periods * step);
            if (latest > today.Date)
                latest = start.AddMonths((periods - 1) * step);
        }
        else
        {
            var step = frequency switch
            {
                Sales.StatementFrequency.Weekly => 7,
                Sales.StatementFrequency.Biweekly => 14,
                _ => 1,
            };
            latest = start.AddDays((today.Date - start).Days / step * step);
        }

        return LastStatementDate == null || latest > LastStatementDate ? latest : null;
    }

    protected Customer() { }

    public Customer(Guid id, Guid companyId, string name, Guid? tenantId = null) : base(id)
    {
        CompanyId = companyId;
        SetName(name);
        TenantId = tenantId;
    }

    public void SetName(string name)
    {
        Name = Check.NotNullOrWhiteSpace(name?.Trim(), nameof(name), CustomerConsts.MaxNameLength);
    }

    /// <summary>
    /// Returns true when uniqueness of <c>RepresentsCompany</c> for an internal customer must be enforced
    /// per ERPNext PR #63744 (<c>customer.py: validate_internal_customer</c>): disabled internal customers
    /// do not conflict with active ones.
    /// </summary>
    public static bool ShouldEnforceUniqueInternalCustomer(bool isInternalCustomer, bool isDisabled)
        => isInternalCustomer && !isDisabled;

    /// <summary>
    /// Validates that a customer's primary Contact or Address is linked to the Customer (or, on initial
    /// creation, to its source Lead / Opportunity / Prospect) per ERPNext PR #63744
    /// (<c>customer.py: validate_primary_contact_and_address</c>).
    /// </summary>
    public static void ValidatePrimaryEntityLink(
        string customerName,
        string linkedDocType,
        string linkedEntityName,
        bool isNewCustomer,
        IReadOnlySet<(string LinkDocType, string LinkName)>? existingDynamicLinks,
        string? leadName = null,
        string? opportunityName = null,
        string? prospectName = null)
    {
        if (string.IsNullOrWhiteSpace(linkedEntityName))
            return;

        var allowed = new HashSet<(string, string)> { ("Customer", customerName) };
        if (isNewCustomer)
        {
            if (!string.IsNullOrWhiteSpace(leadName)) allowed.Add(("Lead", leadName));
            if (!string.IsNullOrWhiteSpace(opportunityName)) allowed.Add(("Opportunity", opportunityName));
            if (!string.IsNullOrWhiteSpace(prospectName)) allowed.Add(("Prospect", prospectName));
        }

        var isLinked = existingDynamicLinks != null && existingDynamicLinks.Overlaps(allowed);
        if (!isLinked)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("docType", linkedDocType)
                .WithData("entityName", linkedEntityName)
                .WithData("customerName", customerName)
                .WithData("detail", $"{linkedDocType} {linkedEntityName} is not linked to Customer {customerName}");
        }
    }

    /// <summary>
    /// Determines whether fetching loyalty programs may auto-assign a single matching loyalty program
    /// to the Customer per ERPNext PR #63744 (<c>sales_invoice.py: get_loyalty_programs</c>): requires
    /// Customer write permission so read-only callers do not mutate customer master data.
    /// </summary>
    public static bool ShouldAutoAssignSingleLoyaltyProgram(bool hasCustomerWritePermission, int matchingProgramCount)
        => hasCustomerWritePermission && matchingProgramCount == 1;

    /// <summary>
    /// Resolves the mapped customer address per ERPNext PR #63744 (<c>customer/mapper.py: _set_missing_values</c>):
    /// falls back to the default active address when primary address is missing or disabled.
    /// </summary>
    public static Guid? ResolveMappedCustomerAddress(
        Guid? primaryAddressId,
        bool primaryAddressDisabled,
        Guid? defaultActiveAddressId)
    {
        if (primaryAddressId.HasValue && primaryAddressId.Value != Guid.Empty && !primaryAddressDisabled)
        {
            return primaryAddressId;
        }

        return defaultActiveAddressId;
    }
}
