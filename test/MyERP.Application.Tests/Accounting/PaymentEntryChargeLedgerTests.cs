using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Accounting;

/// <summary>
/// Ledger of a payment of 100 with a charge of 10, posted through the application service.
/// Expected balances follow ERPNext payment_entry/services/gl_composer.py: the bank moves by the paid
/// amount and, for a charge outside it, by the charge as well (added or deducted). The party moves by the
/// paid amount less the signed charges inside it (payment_entry.py: get_included_taxes).
/// </summary>
public abstract class PaymentEntryChargeLedgerTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    private static readonly DateTime Today = DateTime.UtcNow.Date;

    // Net debit per account
    [Theory]
    [InlineData(PaymentType.Receive, TaxAddDeduct.Deduct, false, 90, -100, 10)]
    [InlineData(PaymentType.Receive, TaxAddDeduct.Deduct, true, 100, -110, 10)]
    [InlineData(PaymentType.Receive, TaxAddDeduct.Add, false, 110, -100, -10)]
    [InlineData(PaymentType.Receive, TaxAddDeduct.Add, true, 100, -90, -10)]
    [InlineData(PaymentType.Pay, TaxAddDeduct.Deduct, false, -90, 100, -10)]
    [InlineData(PaymentType.Pay, TaxAddDeduct.Deduct, true, -100, 110, -10)]
    [InlineData(PaymentType.Pay, TaxAddDeduct.Add, false, -110, 100, 10)]
    [InlineData(PaymentType.Pay, TaxAddDeduct.Add, true, -100, 90, 10)]
    public async Task Charge_MovesBankPartyAndChargeAccounts_AndCancellingClearsThem(
        PaymentType paymentType, TaxAddDeduct addDeduct, bool included, int bank, int party, int charge)
    {
        var isReceive = paymentType == PaymentType.Receive;
        Guid companyId = default, bankId = default, partyAccountId = default, chargeId = default, partyId = default;
        await WithUnitOfWorkAsync(async () =>
        {
            var accounts = GetRequiredService<IRepository<Account, Guid>>();
            var company = await GetRequiredService<IRepository<Company, Guid>>().InsertAsync(
                new Company(Guid.NewGuid(), "Payment Charge Co") { CurrencyCode = "MYR" }, autoSave: true);
            companyId = company.Id;
            await GetRequiredService<IRepository<FiscalYear, Guid>>().InsertAsync(new FiscalYear(
                Guid.NewGuid(), companyId, "FY", Today.AddYears(-1), Today.AddYears(1)), autoSave: true);
            await GetRequiredService<IRepository<DocumentSeries, Guid>>().InsertAsync(new DocumentSeries(
                Guid.NewGuid(), companyId, "PE Series", "PaymentEntry", "PE-CH-"), autoSave: true);

            async Task<Guid> AddAccountAsync(string code, string name, AccountType type, AccountSubType? subType = null)
            {
                var account = new Account(Guid.NewGuid(), companyId, code, name, type) { Currency = "MYR" };
                if (subType.HasValue)
                    account.AccountSubType = subType.Value;
                return (await accounts.InsertAsync(account, autoSave: true)).Id;
            }

            bankId = await AddAccountAsync("1120", "Cash", AccountType.Asset, AccountSubType.CashAccount);
            chargeId = await AddAccountAsync("6100", "Bank Charges", AccountType.Expense);
            if (isReceive)
            {
                partyAccountId = await AddAccountAsync("1130", "Receivable", AccountType.Asset, AccountSubType.AccountsReceivable);
                partyId = (await GetRequiredService<IRepository<Customer, Guid>>().InsertAsync(
                    new Customer(Guid.NewGuid(), companyId, "Charge Customer") { DefaultReceivableAccountId = partyAccountId },
                    autoSave: true)).Id;
            }
            else
            {
                partyAccountId = await AddAccountAsync("2110", "Payable", AccountType.Liability, AccountSubType.AccountsPayable);
                partyId = (await GetRequiredService<IRepository<Supplier, Guid>>().InsertAsync(
                    new Supplier(Guid.NewGuid(), companyId, "Charge Supplier"), autoSave: true)).Id;
            }
        });

        PaymentEntryDto payment = null!;
        await WithUnitOfWorkAsync(async () => payment = await GetRequiredService<IPaymentEntryAppService>().CreateAsync(
            new CreatePaymentEntryDto
            {
                CompanyId = companyId,
                PaymentType = paymentType,
                PostingDate = Today,
                PaidAmount = 100m,
                PaidFromAccountId = isReceive ? partyAccountId : bankId,
                PaidToAccountId = isReceive ? bankId : partyAccountId,
                PartyType = isReceive ? "Customer" : "Supplier",
                PartyId = partyId,
                Taxes =
                [
                    new PaymentEntryTaxDto
                    {
                        AccountId = chargeId,
                        ChargeType = PaymentTaxChargeType.Actual,
                        TaxAmount = 10m,
                        AddDeductTax = addDeduct,
                        IncludedInPaidAmount = included,
                    },
                ],
            }));
        await WithUnitOfWorkAsync(() => GetRequiredService<IPaymentEntryAppService>().SubmitAsync(payment.Id));
        await WithUnitOfWorkAsync(async () =>
            payment = await GetRequiredService<IPaymentEntryAppService>().PostAsync(payment.Id));

        (await BalancesAsync()).ShouldBe((bank, party, charge));
        // Bank matching and clearance compare the statement with this amount
        (isReceive ? payment.ReceivedAmountAfterTax : payment.PaidAmountAfterTax).ShouldBe(Math.Abs(bank));

        await WithUnitOfWorkAsync(() => GetRequiredService<IPaymentEntryAppService>().CancelAsync(payment.Id));
        (await BalancesAsync()).ShouldBe((0m, 0m, 0m));

        async Task<(decimal Bank, decimal Party, decimal Charge)> BalancesAsync()
        {
            (decimal, decimal, decimal) balances = default;
            await WithUnitOfWorkAsync(async () =>
            {
                var lines = (await GetRequiredService<IRepository<JournalEntry, Guid>>().WithDetailsAsync(j => j.Lines))
                    .Where(j => j.CompanyId == companyId && j.Status == DocumentStatus.Posted)
                    .ToList()
                    .SelectMany(j => j.Lines)
                    .ToList();
                decimal NetDebit(Guid accountId) =>
                    lines.Where(l => l.AccountId == accountId).Sum(l => l.IsDebit ? l.Amount : -l.Amount);
                balances = (NetDebit(bankId), NetDebit(partyAccountId), NetDebit(chargeId));
            });
            return balances;
        }
    }
}
