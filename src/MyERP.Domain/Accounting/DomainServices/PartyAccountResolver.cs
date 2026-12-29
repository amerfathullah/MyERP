using System;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Accounting.DomainServices;

/// <summary>
/// Picks the receivable or payable account an invoice posts to (ERPNext debit_to / credit_to): the party's
/// own account when it has one in this company, else the company default. Payments already use the same
/// order, so both sides of a balance meet in one account.
/// </summary>
public class PartyAccountResolver : DomainService
{
    private readonly IRepository<Customer, Guid> _customerRepository;
    private readonly IRepository<Supplier, Guid> _supplierRepository;
    private readonly IRepository<Account, Guid> _accountRepository;

    public PartyAccountResolver(
        IRepository<Customer, Guid> customerRepository,
        IRepository<Supplier, Guid> supplierRepository,
        IRepository<Account, Guid> accountRepository)
    {
        _customerRepository = customerRepository;
        _supplierRepository = supplierRepository;
        _accountRepository = accountRepository;
    }

    /// <summary>Receivable account for a customer's invoice, or null when none is configured.</summary>
    public async Task<Guid?> ResolveReceivableAsync(Company company, Guid customerId, string? invoiceCurrency)
    {
        var customer = await _customerRepository.FindAsync(customerId);
        return await ResolveAsync(
            company, customer?.DefaultReceivableAccountId, company.DefaultReceivableAccountId, invoiceCurrency);
    }

    /// <summary>Payable account for a supplier's invoice, or null when none is configured.</summary>
    public async Task<Guid?> ResolvePayableAsync(Company company, Guid supplierId, string? invoiceCurrency)
    {
        var supplier = await _supplierRepository.FindAsync(supplierId);
        return await ResolveAsync(
            company, supplier?.DefaultPayableAccountId, company.DefaultPayableAccountId, invoiceCurrency);
    }

    private async Task<Guid?> ResolveAsync(
        Company company, Guid? partyAccountId, Guid? companyAccountId, string? invoiceCurrency)
    {
        if (partyAccountId is { } ownId && ownId != Guid.Empty)
        {
            var own = await _accountRepository.FindAsync(ownId);
            if (own != null && !own.IsGroup && own.CompanyId == company.Id)
            {
                ValidateCurrency(own, company, invoiceCurrency);
                return own.Id;
            }
        }

        if (companyAccountId is not { } defaultId || defaultId == Guid.Empty)
            return null;

        var companyAccount = await _accountRepository.FindAsync(defaultId);
        if (companyAccount != null)
            ValidateCurrency(companyAccount, company, invoiceCurrency);
        return defaultId;
    }

    /// <summary>
    /// Per ERPNext validate_party_account_currency(): a party account in a foreign currency only takes
    /// invoices in that currency, else its account-currency balance means nothing.
    /// </summary>
    private static void ValidateCurrency(Account account, Company company, string? invoiceCurrency)
    {
        if (string.IsNullOrWhiteSpace(account.Currency)
            || string.Equals(account.Currency, company.CurrencyCode, StringComparison.OrdinalIgnoreCase)
            || string.Equals(account.Currency, invoiceCurrency, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
            .WithData("detail", $"Party account {account.AccountCode} {account.AccountName} is in {account.Currency}. "
                + $"It only accepts invoices in {account.Currency}, not {invoiceCurrency ?? company.CurrencyCode}.");
    }
}
