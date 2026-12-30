using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Core;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Sales.Entities;

/// <summary>
/// POS Opening Entry — records the start of a POS cashier shift.
/// Per ERPNext accounts/doctype/pos_opening_entry:
/// - One open entry per POS Profile + one per user (enforced).
/// - Records opening balance per payment mode (initial float/cash).
/// - Must be closed via POS Closing Entry before opening a new one.
/// - Cannot cancel while unconsolidated invoices exist.
/// Per DO-NOT: "Allow multiple POS sessions for same profile or same user"
/// </summary>
public class PosOpeningEntry : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }
    public Guid PosProfileId { get; set; }
    public Guid UserId { get; set; }

    public DateTime OpeningDate { get; set; }
    public DateTime OpeningTime { get; set; }

    public PosOpeningStatus Status { get; private set; } = PosOpeningStatus.Open;

    /// <summary>Linked closing entry ID when shift is closed.</summary>
    public Guid? PosClosingEntryId { get; set; }

    private readonly List<PosOpeningPayment> _payments = new();
    public IReadOnlyList<PosOpeningPayment> Payments => _payments.AsReadOnly();

    protected PosOpeningEntry() { }

    public PosOpeningEntry(Guid id, Guid companyId, Guid posProfileId, Guid userId, Guid? tenantId = null,
        DateTime? openingDate = null, DateTime? openingTime = null)
        : base(id)
    {
        CompanyId = companyId;
        PosProfileId = posProfileId;
        UserId = userId;
        // Per ERPNext PR #63506 / commit fa940f8e71: allow backdated POS sessions
        OpeningDate = (openingDate ?? MalaysiaTime.Now).Date;
        OpeningTime = openingTime ?? (openingDate ?? MalaysiaTime.Now);
        TenantId = tenantId;
    }

    /// <summary>
    /// Records the initial cash/payment float for this payment mode.
    /// Per ERPNext PR #62496 (<c>pos_opening_entry.py: validate_balance_details</c>):
    /// rejects negative opening amounts and duplicate modes of payment.
    /// </summary>
    public void AddOpeningBalance(Guid modeOfPaymentId, string modeName, decimal openingAmount)
    {
        if (Status != PosOpeningStatus.Open)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        if (openingAmount < 0m)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("modeName", modeName ?? string.Empty)
                .WithData("openingAmount", openingAmount)
                .WithData("detail", $"Opening Amount for {modeName} cannot be negative.");

        var isDuplicate = _payments.Any(p =>
            (modeOfPaymentId != Guid.Empty && p.ModeOfPaymentId == modeOfPaymentId)
            || (!string.IsNullOrWhiteSpace(modeName)
                && string.Equals(p.ModeName?.Trim(), modeName.Trim(), StringComparison.OrdinalIgnoreCase)));
        if (isDuplicate)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("modeName", modeName ?? string.Empty)
                .WithData("detail", $"Mode of Payment {modeName} is added more than once.");

        _payments.Add(new PosOpeningPayment(Guid.NewGuid(), Id, modeOfPaymentId, modeName, openingAmount));
    }

    /// <summary>
    /// Closes this opening entry (links to a POS Closing Entry).
    /// </summary>
    public void Close(Guid closingEntryId)
    {
        if (Status != PosOpeningStatus.Open)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        PosClosingEntryId = closingEntryId;
        Status = PosOpeningStatus.Closed;
    }

    /// <summary>
    /// Reopens a shift whose POS Closing Entry was cancelled, so it can be closed again.
    /// Per ERPNext <c>pos_closing_entry.update_opening_entry(for_cancel=True)</c>.
    /// </summary>
    public void Reopen()
    {
        if (Status != PosOpeningStatus.Closed)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        PosClosingEntryId = null;
        Status = PosOpeningStatus.Open;
    }

    /// <summary>
    /// Cancels this opening entry. Only allowed while Open: a Closed shift is owned by its POS
    /// Closing Entry, which must be cancelled first (that reopens the shift).
    /// Per ERPNext PR #46909 / commit 6fae98afda: status is updated to Cancelled on cancel.
    /// Per DO-NOT: "Cancel POS Opening Entry while unconsolidated invoices exist"
    /// </summary>
    public void Cancel()
    {
        if (Status != PosOpeningStatus.Open)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("reason", "Cancel the linked POS Closing Entry before cancelling this POS Opening Entry");

        Status = PosOpeningStatus.Cancelled;
    }

    /// <summary>Total opening float across all payment modes.</summary>
    public decimal TotalOpeningAmount => _payments.Sum(p => p.OpeningAmount);

    /// <summary>
    /// Determines whether an opening entry is outdated relative to <paramref name="currentSystemDateTime"/>
    /// in the system timezone (ERPNext PR #71586: <c>pos_controller.js:check_outdated_pos_opening_entry</c>).
    /// Comparing calendar dates in the system timezone avoids false positives across user/server timezone offsets.
    /// </summary>
    public static bool IsOutdatedForSystemDate(DateTime periodStartDate, DateTime currentSystemDateTime) =>
        periodStartDate.Date != currentSystemDateTime.Date;

    /// <summary>Instance helper delegating to <see cref="IsOutdatedForSystemDate"/>.</summary>
    public bool IsOutdated(DateTime currentSystemDateTime) =>
        IsOutdatedForSystemDate(OpeningTime, currentSystemDateTime);

    /// <summary>
    /// Validates before creating a POS Opening Entry that the user holds create permission on the
    /// configured POS invoice type (ERPNext PR #71587: <c>pos_controller.js:get_invoice_doctype</c>),
    /// throwing a clear message instead of failing after opening entry creation.
    /// </summary>
    public static void ValidateCanCreatePosInvoiceType(string invoiceDocType, bool canCreateInvoiceType)
    {
        if (canCreateInvoiceType)
            return;

        var label = string.IsNullOrWhiteSpace(invoiceDocType) ? "POS Invoice" : invoiceDocType.Trim();
        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
            .WithData("invoiceDocType", label)
            .WithData("detail", $"You do not have permission to create {label}.");
    }

    /// <summary>
    /// Validates that the cashier is listed under the POS Profile's Applicable for Users when the
    /// profile restricts users per ERPNext PR #62496 (<c>pos_opening_entry.py: validate_cashier_of_pos_profile</c>).
    /// </summary>
    public static void ValidateCashierAssignedToProfile(
        Guid cashierUserId,
        IEnumerable<Guid>? profileAllowedUserIds,
        string profileName)
    {
        var allowed = profileAllowedUserIds?.Where(id => id != Guid.Empty).ToList();
        if (allowed == null || allowed.Count == 0)
            return;

        if (!allowed.Contains(cashierUserId))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("userId", cashierUserId)
                .WithData("profileName", profileName ?? string.Empty)
                .WithData("detail", $"User {cashierUserId} is not in Applicable for Users of POS Profile {profileName}.");
        }
    }
}

public class PosOpeningPayment : CreationAuditedEntity<Guid>
{
    public Guid PosOpeningEntryId { get; set; }
    public Guid ModeOfPaymentId { get; set; }
    public string ModeName { get; set; } = null!;
    public decimal OpeningAmount { get; set; }

    protected PosOpeningPayment() { }

    public PosOpeningPayment(Guid id, Guid openingEntryId, Guid modeOfPaymentId, string modeName, decimal openingAmount)
        : base(id)
    {
        PosOpeningEntryId = openingEntryId;
        ModeOfPaymentId = modeOfPaymentId;
        ModeName = modeName;
        OpeningAmount = openingAmount;
    }
}

public enum PosOpeningStatus
{
    Open = 0,
    Closed = 1,
    Cancelled = 2,
}
