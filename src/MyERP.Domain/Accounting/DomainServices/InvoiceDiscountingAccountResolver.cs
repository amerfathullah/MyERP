using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Sales.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Accounting.DomainServices;

/// <summary>
/// Tells every payment path which receivable account a discounted Sales Invoice currently sits in, per ERPNext
/// invoice_discounting.py get_party_account_based_on_invoice_discounting().
/// </summary>
public class InvoiceDiscountingAccountResolver : DomainService
{
    private readonly IRepository<InvoiceDiscounting, Guid> _discountingRepository;
    private readonly IRepository<SalesInvoice, Guid> _salesInvoiceRepository;
    private readonly IRepository<Account, Guid> _accountRepository;

    public InvoiceDiscountingAccountResolver(
        IRepository<InvoiceDiscounting, Guid> discountingRepository,
        IRepository<SalesInvoice, Guid> salesInvoiceRepository,
        IRepository<Account, Guid> accountRepository)
    {
        _discountingRepository = discountingRepository;
        _salesInvoiceRepository = salesInvoiceRepository;
        _accountRepository = accountRepository;
    }

    /// <summary>The account to credit when this invoice is paid, or null when it is not discounted.</summary>
    public async Task<Guid?> GetPartyAccountAsync(Guid salesInvoiceId)
    {
        var latest = (await _discountingRepository.WithDetailsAsync(d => d.Invoices))
            .Where(d => d.Status != InvoiceDiscountingStatus.Draft
                && d.Status != InvoiceDiscountingStatus.Cancelled
                && d.Invoices.Any(i => i.SalesInvoiceId == salesInvoiceId))
            .OrderByDescending(d => d.CreationTime)
            .FirstOrDefault();
        var accountId = InvoiceDiscountingService.ResolvePartyAccountForDiscounting(latest);
        return accountId == Guid.Empty ? null : accountId;
    }

    /// <summary>
    /// Per ERPNext payment_entry.py validate_reference_documents(): a payment against a discounted invoice must
    /// use the account the discounting moved it to, else that account never clears.
    /// </summary>
    public async Task ValidatePartyAccountAsync(IEnumerable<Guid> salesInvoiceIds, Guid partyAccountId)
    {
        var ids = salesInvoiceIds.Distinct().ToList();
        if (ids.Count == 0) return;

        var discounted = (await _salesInvoiceRepository.GetQueryableAsync())
            .Where(si => ids.Contains(si.Id) && si.IsDiscounted)
            .Select(si => new { si.Id, si.InvoiceNumber })
            .ToList();
        foreach (var invoice in discounted)
        {
            var expectedId = await GetPartyAccountAsync(invoice.Id);
            if (expectedId == null || expectedId == partyAccountId) continue;

            var expected = await _accountRepository.FindAsync(expectedId.Value);
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Sales Invoice {invoice.InvoiceNumber} is discounted. Use party account {expected?.AccountCode} {expected?.AccountName} for its payment.");
        }
    }
}
