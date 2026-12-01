using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Accounting.DomainServices;
using MyERP.Permissions;
using Volo.Abp;
using Volo.Abp.Application.Services;

namespace MyERP.Accounting;

/// <summary>
/// Exposes Payment Ledger Entry repost operations for manual admin-triggered rebuilds.
/// The PaymentLedgerRepostService domain service handles the actual rebuild logic.
/// </summary>
[Authorize(MyERPPermissions.Accounts.Edit)]
public class PaymentLedgerRepostAppService : ApplicationService, IPaymentLedgerRepostAppService
{
    private static readonly HashSet<string> AllowedVoucherTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "SalesInvoice",
        "PurchaseInvoice",
        "PaymentEntry",
        "JournalEntry",
    };

    private readonly PaymentLedgerRepostService _repostService;

    public PaymentLedgerRepostAppService(PaymentLedgerRepostService repostService)
    {
        _repostService = repostService;
    }

    public async Task<PaymentLedgerRepostResultDto> RepostAsync(RepostPaymentLedgerDto input)
    {
        // Per ERPNext commit dcedc80553: voucher_type and voucher_no (VoucherId) are mandatory
        if (input.CompanyId == Guid.Empty)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "CompanyId is required for Payment Ledger repost.");

        if (string.IsNullOrWhiteSpace(input.VoucherType) || !AllowedVoucherTypes.Contains(input.VoucherType.Trim()))
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "A valid VoucherType (SalesInvoice, PurchaseInvoice, PaymentEntry, JournalEntry) is required.");

        if (input.VoucherId == Guid.Empty)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "VoucherId is required for Payment Ledger repost.");

        var count = await _repostService.RepostForVoucherAsync(input.CompanyId, input.VoucherType.Trim(), input.VoucherId);
        return new PaymentLedgerRepostResultDto
        {
            TotalVouchers = 1,
            SuccessCount = count > 0 ? 1 : 0,
            FailedCount = 0,
        };
    }

    public async Task<PaymentLedgerRepostResultDto> RepostForCompanyAsync(RepostPaymentLedgerForCompanyDto input)
    {
        if (input.CompanyId == Guid.Empty)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "CompanyId is required for Payment Ledger repost.");

        var result = await _repostService.RepostForCompanyAsync(input.CompanyId, input.FromDate);
        return new PaymentLedgerRepostResultDto
        {
            TotalVouchers = result.TotalVouchers,
            SuccessCount = result.SuccessCount,
            FailedCount = result.FailedCount,
            HasErrors = result.HasErrors,
            Errors = result.Errors,
        };
    }
}
