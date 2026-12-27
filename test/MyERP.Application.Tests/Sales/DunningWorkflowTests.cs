using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Sales;

/// <summary>
/// Runs dunning notices from draft to payment through the application services
/// (accounts/doctype/dunning/dunning.py, sales_invoice/mapper.py: create_dunning).
/// </summary>
public abstract class DunningWorkflowTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    private static readonly DateTime Today = DateTime.UtcNow.Date;

    private sealed record Setup(
        Guid CompanyId, Guid CustomerId, Guid ItemId, Guid ReceivableId, Guid BankId, Guid IncomeId, Guid FeeIncomeId, Guid TypeId);

    [Fact]
    public async Task Payment_BooksChargesToIncomeOnce_AndCancellingItReopensTheNotice()
    {
        var setup = await SeedAsync();
        var invoiceId = await AddInvoiceAsync(setup, "SI-DW-1", 1000m, Today.AddDays(-10));
        var dunning = await InUow<IDunningAppService, DunningDto>(s => s.CreateFromSalesInvoiceAsync(invoiceId));

        // 1000 at 36.5% a year for 10 days, plus the fee of the default type
        dunning.DunningTypeId.ShouldBe(setup.TypeId);
        dunning.InterestAmount.ShouldBe(10m);
        dunning.DunningFee.ShouldBe(50m);
        dunning.IncomeAccountId.ShouldBe(setup.FeeIncomeId);
        await InUow<IDunningAppService, DunningDto>(s => s.SubmitAsync(dunning.Id));
        (await NetCreditAsync(setup.CompanyId, setup.FeeIncomeId)).ShouldBe(0m);

        var paymentId = await PayAsync(dunning.Id);
        (await NetCreditAsync(setup.CompanyId, setup.FeeIncomeId)).ShouldBe(60m);
        (await NetCreditAsync(setup.CompanyId, setup.ReceivableId)).ShouldBe(1000m);
        (await NetCreditAsync(setup.CompanyId, setup.BankId)).ShouldBe(-1060m);
        (await GetAsync(dunning.Id)).Status.ShouldBe((int)DocumentStatus.Posted);

        await UnreconcileAndCancelAsync(paymentId, invoiceId);
        (await NetCreditAsync(setup.CompanyId, setup.FeeIncomeId)).ShouldBe(0m);
        var reopened = await GetAsync(dunning.Id);
        reopened.Status.ShouldBe((int)DocumentStatus.Submitted);
        reopened.UnpaidDunningAmount.ShouldBe(60m);
    }

    [Fact]
    public async Task PaidLaterNotice_SettlesTheEarlierOne()
    {
        var setup = await SeedAsync();
        var invoiceId = await AddInvoiceAsync(setup, "SI-DW-2", 1000m, Today.AddDays(-10));
        var first = await InUow<IDunningAppService, DunningDto>(s => s.CreateFromSalesInvoiceAsync(invoiceId));
        await InUow<IDunningAppService, DunningDto>(s => s.SubmitAsync(first.Id));
        var second = await InUow<IDunningAppService, DunningDto>(s => s.CreateFromSalesInvoiceAsync(invoiceId));
        second.DunningLevel.ShouldBe(2);
        await InUow<IDunningAppService, DunningDto>(s => s.SubmitAsync(second.Id));

        var paymentId = await PayAsync(second.Id);
        var superseded = await GetAsync(first.Id);
        superseded.Status.ShouldBe((int)DocumentStatus.Posted);
        superseded.SupersededById.ShouldBe(second.Id);
        superseded.PaidDunningAmount.ShouldBe(0m);

        var refused = await Should.ThrowAsync<BusinessException>(
            () => InUow<IPaymentEntryAppService, CreatePaymentEntryDto>(s => s.GetPaymentEntryTemplateAsync("Dunning", first.Id)));
        refused.Data["detail"]!.ToString()!.ShouldContain("already been settled");

        await UnreconcileAndCancelAsync(paymentId, invoiceId);
        var reopened = await GetAsync(first.Id);
        reopened.Status.ShouldBe((int)DocumentStatus.Submitted);
        reopened.SupersededById.ShouldBeNull();
        (await GetAsync(second.Id)).Status.ShouldBe((int)DocumentStatus.Submitted);
    }

    [Fact]
    public async Task Level_CountsNoticesOfTheSameInvoiceOnly()
    {
        var setup = await SeedAsync();
        var dunned = await AddInvoiceAsync(setup, "SI-DW-3A", 100m, Today.AddDays(-20));
        var untouched = await AddInvoiceAsync(setup, "SI-DW-3B", 100m, Today.AddDays(-5));
        var first = await InUow<IDunningAppService, DunningDto>(s => s.CreateFromSalesInvoiceAsync(dunned));
        await InUow<IDunningAppService, DunningDto>(s => s.SubmitAsync(first.Id));

        (await InUow<IDunningAppService, DunningDto>(s => s.CreateFromSalesInvoiceAsync(untouched))).DunningLevel.ShouldBe(1);
        var rows = await InUow<IDunningAppService, List<OverduePaymentLookupDto>>(s => s.GetOverduePaymentsAsync(
            new GetOverduePaymentsInput { CompanyId = setup.CompanyId, CustomerId = setup.CustomerId, PostingDate = Today }));
        rows.Select(r => (r.InvoiceNumber, r.DunningLevel)).ShouldBe([("SI-DW-3A", 2), ("SI-DW-3B", 1)]);
    }

    [Fact]
    public async Task ForeignInvoiceWithInstallments_DunsOverdueOnesAndConvertsTheFee()
    {
        var setup = await SeedAsync();
        var invoiceId = await AddInvoiceAsync(setup, "SI-DW-4", 300m, Today.AddDays(20), "USD", 5m);
        Guid overdueId = Guid.NewGuid();
        await WithUnitOfWorkAsync(async () =>
        {
            var schedules = GetRequiredService<IRepository<PaymentScheduleEntry, Guid>>();
            await schedules.InsertAsync(new PaymentScheduleEntry(
                overdueId, "SalesInvoice", invoiceId, Today.AddDays(-10), 50m, 150m, "First half"));
            await schedules.InsertAsync(new PaymentScheduleEntry(
                Guid.NewGuid(), "SalesInvoice", invoiceId, Today.AddDays(20), 50m, 150m, "Second half"));
        });

        var dunning = await InUow<IDunningAppService, DunningDto>(s => s.CreateFromSalesInvoiceAsync(invoiceId));
        dunning.Currency.ShouldBe("USD");
        dunning.TotalOutstanding.ShouldBe(150m);
        dunning.DunningFee.ShouldBe(10m); // 50 in company currency
        dunning.OverduePayments.Single().PaymentScheduleId.ShouldBe(overdueId);
        dunning.OverduePayments.Single().InterestAmount.ShouldBe(1.5m);

        // The whole invoice cannot be dunned while it has installments
        await Should.ThrowAsync<BusinessException>(() => InUow<IDunningAppService, DunningDto>(s => s.CreateAsync(
            Input(setup, invoiceId, 150m, Today.AddDays(-10)))));
    }

    [Fact]
    public async Task Draft_CanBeChangedAndDeleted_AndKeepsOnlyLetterTextTheUserWrote()
    {
        var setup = await SeedAsync();
        var invoiceId = await AddInvoiceAsync(setup, "SI-DW-5", 1000m, Today.AddDays(-10));
        var draft = await InUow<IDunningAppService, DunningDto>(s => s.CreateAsync(Input(setup, invoiceId, 1000m, Today.AddDays(-10))));
        draft.CustomerName.ShouldBe("Dunning Customer");
        draft.BodyText.ShouldBe("Dear Dunning Customer, MYR 1,060.00 is due. {{ unknown }}");
        draft.ClosingText.ShouldBe("Dunning Workflow Co");

        var change = Input(setup, invoiceId, 500m, Today.AddDays(-10));
        change.DunningFee = 0m;
        change.BodyText = draft.BodyText;
        change.ClosingText = "Call us.";
        await InUow<IDunningAppService, DunningDto>(s => s.UpdateAsync(draft.Id, change));
        var changed = await GetAsync(draft.Id);
        changed.OverduePayments.Single().OutstandingAmount.ShouldBe(500m);
        changed.DunningFee.ShouldBe(0m);
        changed.InterestAmount.ShouldBe(5m);
        changed.BodyText.ShouldBe("Dear Dunning Customer, MYR 505.00 is due. {{ unknown }}");
        changed.ClosingText.ShouldBe("Call us.");

        change.Language = "ms";
        change.BodyText = null;
        await InUow<IDunningAppService, DunningDto>(s => s.UpdateAsync(draft.Id, change));
        (await GetAsync(draft.Id)).BodyText.ShouldBe("Kepada Dunning Customer");

        await WithUnitOfWorkAsync(() => GetRequiredService<IDunningAppService>().DeleteAsync(draft.Id));
        (await InUow<IRepository<Dunning, Guid>, bool>(async r => await r.FindAsync(draft.Id) == null)).ShouldBeTrue();
    }

    [Fact]
    public async Task Submit_RefusesADraftWhoseInvoiceWasPaidMeanwhile_AndLocksTheNotice()
    {
        var setup = await SeedAsync();
        var invoiceId = await AddInvoiceAsync(setup, "SI-DW-6", 1000m, Today.AddDays(-10));
        var draft = await InUow<IDunningAppService, DunningDto>(s => s.CreateFromSalesInvoiceAsync(invoiceId));
        await SetPaidAsync(invoiceId, 1000m);
        await Should.ThrowAsync<BusinessException>(() => InUow<IDunningAppService, DunningDto>(s => s.SubmitAsync(draft.Id)));

        await SetPaidAsync(invoiceId, 0m);
        await InUow<IDunningAppService, DunningDto>(s => s.SubmitAsync(draft.Id));
        await Should.ThrowAsync<BusinessException>(() => InUow<IDunningAppService, DunningDto>(
            s => s.UpdateAsync(draft.Id, Input(setup, invoiceId, 1000m, Today.AddDays(-10)))));
        await Should.ThrowAsync<BusinessException>(
            () => WithUnitOfWorkAsync(() => GetRequiredService<IDunningAppService>().DeleteAsync(draft.Id)));
    }

    private async Task<Setup> SeedAsync()
    {
        Setup? setup = null;
        await WithUnitOfWorkAsync(async () =>
        {
            var companies = GetRequiredService<IRepository<Company, Guid>>();
            var accounts = GetRequiredService<IRepository<Account, Guid>>();
            var company = await companies.InsertAsync(
                new Company(Guid.NewGuid(), "Dunning Workflow Co") { CurrencyCode = "MYR" }, autoSave: true);
            await GetRequiredService<IRepository<FiscalYear, Guid>>().InsertAsync(new FiscalYear(
                Guid.NewGuid(), company.Id, "FY", Today.AddYears(-1), Today.AddYears(1)), autoSave: true);
            await GetRequiredService<IRepository<DocumentSeries, Guid>>().InsertAsync(new DocumentSeries(
                Guid.NewGuid(), company.Id, "PE Series", "PaymentEntry", "PE-DW-"), autoSave: true);

            async Task<Guid> AddAccountAsync(string code, string name, AccountType type, AccountSubType? subType = null)
            {
                var account = new Account(Guid.NewGuid(), company.Id, code, name, type) { Currency = "MYR" };
                if (subType.HasValue)
                    account.AccountSubType = subType.Value;
                return (await accounts.InsertAsync(account, autoSave: true)).Id;
            }

            var receivable = await AddAccountAsync("1130", "Receivable", AccountType.Asset, AccountSubType.AccountsReceivable);
            var bank = await AddAccountAsync("1120", "Cash", AccountType.Asset, AccountSubType.CashAccount);
            var income = await AddAccountAsync("4100", "Sales", AccountType.Revenue);
            var feeIncome = await AddAccountAsync("4200", "Late Fees", AccountType.Revenue);
            company.DefaultReceivableAccountId = receivable;
            company.DefaultBankAccountId = bank;
            company.DefaultIncomeAccountId = income;
            await companies.UpdateAsync(company, autoSave: true);

            var customer = await GetRequiredService<IRepository<Customer, Guid>>().InsertAsync(
                new Customer(Guid.NewGuid(), company.Id, "Dunning Customer") { DefaultReceivableAccountId = receivable }, autoSave: true);
            var item = await GetRequiredService<IRepository<Item, Guid>>().InsertAsync(
                new Item(Guid.NewGuid(), company.Id, "DW-SRV", "Consulting", ItemType.Service) { MaintainStock = false }, autoSave: true);
            var type = new DunningType(Guid.NewGuid(), company.Id, "First Notice")
            {
                IsDefault = true,
                DunningFee = 50m,
                RateOfInterest = 36.5m,
                IncomeAccountId = feeIncome,
            };
            type.SetLetterText(
            [
                ("en", true, "Dear {{ customer_name }}, {{ currency }} {{doc.grand_total}} is due. {{ unknown }}", "{{ company }}"),
                ("ms", false, "Kepada {{ customer_name }}", null),
            ]);
            await GetRequiredService<IRepository<DunningType, Guid>>().InsertAsync(type, autoSave: true);
            setup = new Setup(company.Id, customer.Id, item.Id, receivable, bank, income, feeIncome, type.Id);
        });
        return setup!;
    }

    private async Task<Guid> AddInvoiceAsync(
        Setup setup, string number, decimal amount, DateTime dueDate, string currency = "MYR", decimal rate = 1m)
    {
        var invoice = new SalesInvoice(Guid.NewGuid(), setup.CompanyId, setup.CustomerId, number, Today.AddDays(-30))
        {
            CurrencyCode = currency,
            ExchangeRate = rate,
            DebitToAccountId = setup.ReceivableId,
            DueDate = dueDate,
        };
        invoice.AddItem(setup.ItemId, "Consulting", 1m, amount, 0m);
        invoice.Submit();
        await WithUnitOfWorkAsync(() => GetRequiredService<IRepository<SalesInvoice, Guid>>().InsertAsync(invoice));
        return invoice.Id;
    }

    private Task SetPaidAsync(Guid invoiceId, decimal amount) => WithUnitOfWorkAsync(async () =>
    {
        var invoices = GetRequiredService<IRepository<SalesInvoice, Guid>>();
        var invoice = await invoices.GetAsync(invoiceId);
        invoice.AmountPaid = amount;
        await invoices.UpdateAsync(invoice);
    });

    private static UpdateDunningDto Input(Setup setup, Guid invoiceId, decimal outstanding, DateTime dueDate) => new()
    {
        CompanyId = setup.CompanyId,
        CustomerId = setup.CustomerId,
        PostingDate = Today,
        DunningTypeId = setup.TypeId,
        OverduePayments =
        [
            new CreateDunningOverdueDto { SalesInvoiceId = invoiceId, OutstandingAmount = outstanding, DueDate = dueDate },
        ],
    };

    private async Task<Guid> PayAsync(Guid dunningId)
    {
        Guid paymentId = Guid.Empty;
        await WithUnitOfWorkAsync(async () =>
        {
            var payments = GetRequiredService<IPaymentEntryAppService>();
            var payment = await payments.CreateAsync(await payments.GetPaymentEntryTemplateAsync("Dunning", dunningId));
            paymentId = payment.Id;
            await payments.SubmitAsync(paymentId);
            await payments.PostAsync(paymentId);
        });
        return paymentId;
    }

    private Task UnreconcileAndCancelAsync(Guid paymentId, Guid invoiceId) => WithUnitOfWorkAsync(async () =>
    {
        await GetRequiredService<IPaymentReconciliationAppService>().UnreconcileAsync(new UnreconcileDto
        {
            PaymentVoucherType = "PaymentEntry",
            PaymentVoucherId = paymentId,
            InvoiceVoucherType = "SalesInvoice",
            InvoiceVoucherId = invoiceId,
        });
        await GetRequiredService<IPaymentEntryAppService>().CancelAsync(paymentId);
    });

    private Task<DunningDto> GetAsync(Guid id) => InUow<IDunningAppService, DunningDto>(s => s.GetAsync(id));

    private Task<decimal> NetCreditAsync(Guid companyId, Guid accountId)
        => InUow<IRepository<JournalEntry, Guid>, decimal>(async r => (await r.WithDetailsAsync(j => j.Lines))
            .Where(j => j.CompanyId == companyId && j.Status == DocumentStatus.Posted)
            .ToList()
            .SelectMany(j => j.Lines)
            .Where(l => l.AccountId == accountId)
            .Sum(l => l.IsDebit ? -l.Amount : l.Amount));

    private async Task<TResult> InUow<TService, TResult>(Func<TService, Task<TResult>> action) where TService : notnull
    {
        TResult result = default!;
        await WithUnitOfWorkAsync(async () => result = await action(GetRequiredService<TService>()));
        return result;
    }
}
