using System;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Accounting.Entities;

/// <summary>
/// Mode of Payment — payment method (Cash, Credit Card, Wire Transfer, Bank Draft, Cheque).
/// Links to a default GL account per company for automatic posting.
/// </summary>
public class ModeOfPayment : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }

    public string Name { get; set; } = null!;

    /// <summary>Type: Cash, Bank, General.</summary>
    public string Type { get; set; } = "Bank";

    public bool IsActive { get; set; } = true;

    /// <summary>Default GL account for this payment mode (per company).</summary>
    public Guid? DefaultAccountId { get; set; }

    /// <summary>Company this default account belongs to.</summary>
    public Guid? CompanyId { get; set; }

    protected ModeOfPayment() { }

    public ModeOfPayment(Guid id, string name, string type, Guid? tenantId = null)
        : base(id)
    {
        Name = Check.NotNullOrWhiteSpace(name, nameof(name), 100);
        Type = type;
        TenantId = tenantId;
    }

    /// <summary>
    /// Enforces both Mode of Payment and resolved Bank/Cash Account select permissions when resolving
    /// a payment mode's default account (ERPNext PR #70638: <c>check_mode_of_payment_permission</c>
    /// + <c>get_bank_cash_account</c>).
    /// </summary>
    public static void ValidateBankCashAccountLookupPermissions(
        string modeOfPaymentName,
        bool canSelectModeOfPayment,
        string? resolvedAccountName,
        bool canSelectAccount)
    {
        if (!canSelectModeOfPayment)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("modeOfPayment", modeOfPaymentName)
                .WithData("detail", $"You do not have permission to select Mode of Payment {modeOfPaymentName}");
        }

        if (!string.IsNullOrWhiteSpace(resolvedAccountName) && !canSelectAccount)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("account", resolvedAccountName)
                .WithData("detail", $"You do not have permission to select Account {resolvedAccountName}");
        }
    }
}
