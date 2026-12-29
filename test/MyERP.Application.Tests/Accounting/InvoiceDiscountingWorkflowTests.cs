using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Accounting;

/// <summary>
/// End-to-end Invoice Discounting tests matching ERPNext invoice_discounting.py:
/// Draft CRUD, Sanction (AR Credit swap + IsDiscounted + SI cancel guard),
/// Disburse (Bank/Charges/Loan + AR Credit -> AR Discounted + PE routing),
/// Settle (Loan repayment + unpaid AR Discounted -> AR Unpaid + PE routing),
/// and Cancel reversal across both Disbursement and Sanction JEs.
/// </summary>
public abstract class InvoiceDiscountingWorkflowTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    private static readonly DateTime Today = DateTime.UtcNow.Date;

    private sealed record Setup(
        Guid CompanyId,
        Guid CustomerId,
        Guid ItemId,
        Guid ReceivableId,
        Guid IncomeId,
        Guid BankId,
        Guid BankChargesId,
        Guid ShortTermLoanId,
        Guid ArCreditId,
        Guid ArDiscountedId,
        Guid ArUnpaidId,
        Guid CostCenterId);

    [Fact]
    public async Task FullLifecycle_Sanction_Disburse_Settle_PostsAllGlReclassifications_AndRoutesPayments()
    {
        var setup = await SeedAsync("Discounting Lifecycle Co");
        var si = await CreatePostInvoiceAsync(setup, Today, 1000m);

        // Eligible list returns the invoice and respects filters
        var eligible = await InUow<IInvoiceDiscountingAppService, List<InvoiceForDiscountingDto>>(
            s => s.GetEligibleInvoicesAsync(setup.CompanyId, fromDate: Today.AddDays(-1), toDate: Today.AddDays(1), minAmount: 500m, maxAmount: 2000m));
        eligible.Select(e => e.InvoiceId).ShouldContain(si.Id);

        var draft = await InUow<IInvoiceDiscountingAppService, InvoiceDiscountingDto>(s => s.CreateAsync(new CreateInvoiceDiscountingDto
        {
            CompanyId = setup.CompanyId,
            PostingDate = Today,
            ShortTermLoanAccountId = setup.ShortTermLoanId,
            BankAccountId = setup.BankId,
            BankChargesAccountId = setup.BankChargesId,
            AccountsReceivableCreditAccountId = setup.ArCreditId,
            AccountsReceivableDiscountedAccountId = setup.ArDiscountedId,
            AccountsReceivableUnpaidAccountId = setup.ArUnpaidId,
            Invoices = [new CreateInvoiceDiscountingInvoiceDto { SalesInvoiceId = si.Id, OutstandingAmount = 1000m }],
        }));

        // GetListAsync must include pledged Invoices and account display names
        var list = await InUow<IInvoiceDiscountingAppService, PagedResultDto<InvoiceDiscountingDto>>(
            s => s.GetListAsync(new PagedAndSortedResultRequestDto { MaxResultCount = 20 }, setup.CompanyId));
        var listed = list.Items.Single(x => x.Id == draft.Id);
        listed.Invoices.Count.ShouldBe(1);
        listed.Invoices[0].SalesInvoiceId.ShouldBe(si.Id);
        listed.BankAccountName.ShouldNotBeNullOrWhiteSpace();

        // 1. Submit (Draft -> Sanctioned): DR AR Credit 1000 / CR Receivable 1000, sets IsDiscounted = true
        var sanctioned = await InUow<IInvoiceDiscountingAppService, InvoiceDiscountingDto>(
            s => s.SubmitAsync(draft.Id, new SubmitInvoiceDiscountingDto { LoanStartDate = Today, LoanPeriodDays = 60 }));
        sanctioned.Status.ShouldBe((int)InvoiceDiscountingStatus.Sanctioned);
        sanctioned.SanctionJournalEntryId.ShouldNotBeNull();

        (await NetDebitAsync(setup.CompanyId, setup.ArCreditId)).ShouldBe(1000m);
        (await NetDebitAsync(setup.CompanyId, setup.ReceivableId)).ShouldBe(0m); // 1000 from SI - 1000 from Sanction

        var siAfterSanction = await InUow<ISalesInvoiceAppService, SalesInvoiceDto>(s => s.GetAsync(si.Id));
        siAfterSanction.IsDiscounted.ShouldBeTrue();

        // Cannot cancel Sales Invoice while actively discounted
        await Should.ThrowAsync<BusinessException>(() =>
            WithUnitOfWorkAsync(() => GetRequiredService<ISalesInvoiceAppService>().CancelAsync(si.Id)));

        // Rejects bank charges > TotalAmount without mutating status or posting JE
        await Should.ThrowAsync<BusinessException>(() =>
            WithUnitOfWorkAsync(() => GetRequiredService<IInvoiceDiscountingAppService>().DisburseAsync(
                draft.Id, new DisburseInvoiceDiscountingDto { BankCharges = 1500m })));

        // 2. Disburse (Sanctioned -> Disbursed):
        // DR Bank 950 + DR BankCharges 50 / CR ShortTermLoan 1000
        // AND DR AR Discounted 1000 / CR AR Credit 1000
        var disbursed = await InUow<IInvoiceDiscountingAppService, InvoiceDiscountingDto>(
            s => s.DisburseAsync(draft.Id, new DisburseInvoiceDiscountingDto { BankCharges = 50m, DisbursementDate = Today }));
        disbursed.Status.ShouldBe((int)InvoiceDiscountingStatus.Disbursed);
        disbursed.DisbursementJournalEntryId.ShouldNotBeNull();

        (await NetDebitAsync(setup.CompanyId, setup.BankId)).ShouldBe(950m);
        (await NetDebitAsync(setup.CompanyId, setup.BankChargesId)).ShouldBe(50m);
        (await NetDebitAsync(setup.CompanyId, setup.ShortTermLoanId)).ShouldBe(-1000m);
        (await NetDebitAsync(setup.CompanyId, setup.ArCreditId)).ShouldBe(0m);
        (await NetDebitAsync(setup.CompanyId, setup.ArDiscountedId)).ShouldBe(1000m);

        // Payment Entry template for discounted SI routes PaidFrom to AR Discounted
        var peTemplateDisbursed = await InUow<IPaymentEntryAppService, CreatePaymentEntryDto>(
            s => s.GetPaymentEntryTemplateAsync("SalesInvoice", si.Id));
        peTemplateDisbursed.PaidFromAccountId.ShouldBe(setup.ArDiscountedId);

        // PLE outstanding must follow GL reclassification to AR Discounted so payment reconciliation works
        await WithUnitOfWorkAsync(async () =>
        {
            var pleService = GetRequiredService<MyERP.Accounting.DomainServices.PaymentLedgerService>();
            (await pleService.GetOutstandingAsync("SalesInvoice", si.Id, setup.ReceivableId)).ShouldBe(0m);
            (await pleService.GetOutstandingAsync("SalesInvoice", si.Id, setup.ArCreditId)).ShouldBe(0m);
            (await pleService.GetOutstandingAsync("SalesInvoice", si.Id, setup.ArDiscountedId)).ShouldBe(1000m);
        });

        // 3. Settle (Disbursed -> Settled) while SI still unpaid:
        // DR ShortTermLoan 1000 / CR Bank 1000
        // AND DR AR Unpaid 1000 / CR AR Discounted 1000
        var settled = await InUow<IInvoiceDiscountingAppService, InvoiceDiscountingDto>(
            s => s.SettleAsync(draft.Id, Today.AddDays(10)));
        settled.Status.ShouldBe((int)InvoiceDiscountingStatus.Settled);
        settled.SettlementJournalEntryId.ShouldNotBeNull();

        (await NetDebitAsync(setup.CompanyId, setup.ShortTermLoanId)).ShouldBe(0m);
        (await NetDebitAsync(setup.CompanyId, setup.BankId)).ShouldBe(-50m); // +950 disbursed - 1000 repaid
        (await NetDebitAsync(setup.CompanyId, setup.ArDiscountedId)).ShouldBe(0m);
        (await NetDebitAsync(setup.CompanyId, setup.ArUnpaidId)).ShouldBe(1000m);

        // PLE outstanding must now sit on AR Unpaid
        await WithUnitOfWorkAsync(async () =>
        {
            var pleService = GetRequiredService<MyERP.Accounting.DomainServices.PaymentLedgerService>();
            (await pleService.GetOutstandingAsync("SalesInvoice", si.Id, setup.ArDiscountedId)).ShouldBe(0m);
            (await pleService.GetOutstandingAsync("SalesInvoice", si.Id, setup.ArUnpaidId)).ShouldBe(1000m);
        });

        // Payment Entry template after settlement routes PaidFrom to AR Unpaid
        var peTemplateSettled = await InUow<IPaymentEntryAppService, CreatePaymentEntryDto>(
            s => s.GetPaymentEntryTemplateAsync("SalesInvoice", si.Id));
        peTemplateSettled.PaidFromAccountId.ShouldBe(setup.ArUnpaidId);
    }

    [Fact]
    public async Task CancelDisbursed_ReversesBothJes_ClearsIsDiscounted_AndAllowsDraftEditDelete()
    {
        var setup = await SeedAsync("Discounting Cancel Co");
        var si = await CreatePostInvoiceAsync(setup, Today, 800m);

        // Create Draft, Update Draft, then Delete Draft
        var draftToDelete = await InUow<IInvoiceDiscountingAppService, InvoiceDiscountingDto>(s => s.CreateAsync(new CreateInvoiceDiscountingDto
        {
            CompanyId = setup.CompanyId,
            PostingDate = Today,
            ShortTermLoanAccountId = setup.ShortTermLoanId,
            BankAccountId = setup.BankId,
            BankChargesAccountId = setup.BankChargesId,
            AccountsReceivableCreditAccountId = setup.ArCreditId,
            AccountsReceivableDiscountedAccountId = setup.ArDiscountedId,
            AccountsReceivableUnpaidAccountId = setup.ArUnpaidId,
            Invoices = [new CreateInvoiceDiscountingInvoiceDto { SalesInvoiceId = si.Id, OutstandingAmount = 500m }],
        }));

        var edited = await InUow<IInvoiceDiscountingAppService, InvoiceDiscountingDto>(s => s.UpdateAsync(draftToDelete.Id, new CreateInvoiceDiscountingDto
        {
            CompanyId = setup.CompanyId,
            PostingDate = Today,
            ShortTermLoanAccountId = setup.ShortTermLoanId,
            BankAccountId = setup.BankId,
            BankChargesAccountId = setup.BankChargesId,
            AccountsReceivableCreditAccountId = setup.ArCreditId,
            AccountsReceivableDiscountedAccountId = setup.ArDiscountedId,
            AccountsReceivableUnpaidAccountId = setup.ArUnpaidId,
            Invoices = [new CreateInvoiceDiscountingInvoiceDto { SalesInvoiceId = si.Id, OutstandingAmount = 800m }],
        }));
        edited.TotalAmount.ShouldBe(800m);

        await WithUnitOfWorkAsync(() => GetRequiredService<IInvoiceDiscountingAppService>().DeleteAsync(draftToDelete.Id));

        // Recreate, Submit, Disburse, then Cancel -> reverses BOTH JEs and unsets IsDiscounted
        var doc = await InUow<IInvoiceDiscountingAppService, InvoiceDiscountingDto>(s => s.CreateAsync(new CreateInvoiceDiscountingDto
        {
            CompanyId = setup.CompanyId,
            PostingDate = Today,
            ShortTermLoanAccountId = setup.ShortTermLoanId,
            BankAccountId = setup.BankId,
            BankChargesAccountId = setup.BankChargesId,
            AccountsReceivableCreditAccountId = setup.ArCreditId,
            AccountsReceivableDiscountedAccountId = setup.ArDiscountedId,
            AccountsReceivableUnpaidAccountId = setup.ArUnpaidId,
            Invoices = [new CreateInvoiceDiscountingInvoiceDto { SalesInvoiceId = si.Id, OutstandingAmount = 800m }],
        }));
        await WithUnitOfWorkAsync(() => GetRequiredService<IInvoiceDiscountingAppService>().SubmitAsync(
            doc.Id, new SubmitInvoiceDiscountingDto { LoanStartDate = Today, LoanPeriodDays = 30 }));
        await WithUnitOfWorkAsync(() => GetRequiredService<IInvoiceDiscountingAppService>().DisburseAsync(
            doc.Id, new DisburseInvoiceDiscountingDto { BankCharges = 25m, DisbursementDate = Today }));

        // Delete is rejected once submitted
        await Should.ThrowAsync<BusinessException>(() =>
            WithUnitOfWorkAsync(() => GetRequiredService<IInvoiceDiscountingAppService>().DeleteAsync(doc.Id)));

        var cancelled = await InUow<IInvoiceDiscountingAppService, InvoiceDiscountingDto>(s => s.CancelAsync(doc.Id));
        cancelled.Status.ShouldBe((int)InvoiceDiscountingStatus.Cancelled);

        // Every discounting GL account nets cleanly back to 0, Receivable restored to 800
        (await NetDebitAsync(setup.CompanyId, setup.ArCreditId)).ShouldBe(0m);
        (await NetDebitAsync(setup.CompanyId, setup.ArDiscountedId)).ShouldBe(0m);
        (await NetDebitAsync(setup.CompanyId, setup.ShortTermLoanId)).ShouldBe(0m);
        (await NetDebitAsync(setup.CompanyId, setup.BankId)).ShouldBe(0m);
        (await NetDebitAsync(setup.CompanyId, setup.BankChargesId)).ShouldBe(0m);
        (await NetDebitAsync(setup.CompanyId, setup.ReceivableId)).ShouldBe(800m);

        var siAfterCancel = await InUow<ISalesInvoiceAppService, SalesInvoiceDto>(s => s.GetAsync(si.Id));
        siAfterCancel.IsDiscounted.ShouldBeFalse();
    }

    [Fact]
    public async Task SettledInvoice_StaysPledged_AndIsPaidFromTheAccountItSitsIn()
    {
        var setup = await SeedAsync("Discounting Settled Co");
        var si = await CreatePostInvoiceAsync(setup, Today, 1000m);

        // A draft reserves nothing: the invoice is still offered elsewhere
        var doc = await CreateDraftAsync(setup, si.Id, 1000m);
        (await EligibleIdsAsync(setup)).ShouldContain(si.Id);

        await SubmitAndDisburseAsync(doc.Id);
        await WithUnitOfWorkAsync(() => GetRequiredService<IInvoiceDiscountingAppService>().SettleAsync(doc.Id, Today));

        (await EligibleIdsAsync(setup)).ShouldNotContain(si.Id);
        await RejectedAsync<IInvoiceDiscountingAppService>(s => s.CreateAsync(DraftInput(setup, si.Id, 1000m)));
        await RejectedAsync<ISalesInvoiceAppService>(s => s.CancelAsync(si.Id));

        // Crediting the invoice's own receivable would leave AR Unpaid open for good
        var wrong = await PaymentFromTemplateAsync(si.Id);
        wrong.PaidFromAccountId = setup.ReceivableId;
        var error = await RejectedAsync<IPaymentEntryAppService>(s => CreateSubmitPostAsync(s, wrong));
        error.Data["detail"]!.ToString()!.ShouldContain("AR Unpaid");

        var payment = await PaymentFromTemplateAsync(si.Id);
        await WithUnitOfWorkAsync(() => CreateSubmitPostAsync(GetRequiredService<IPaymentEntryAppService>(), payment));

        (await NetDebitAsync(setup.CompanyId, setup.ArUnpaidId)).ShouldBe(0m);
        (await NetDebitAsync(setup.CompanyId, setup.ReceivableId)).ShouldBe(0m);
        (await InUow<ISalesInvoiceAppService, SalesInvoiceDto>(s => s.GetAsync(si.Id))).AmountPaid.ShouldBe(1000m);
    }

    [Fact]
    public async Task PaymentRequest_OfDisbursedInvoice_ClearsArDiscounted()
    {
        var setup = await SeedAsync("Discounting Request Co");
        var si = await CreatePostInvoiceAsync(setup, Today, 1000m);
        var doc = await CreateDraftAsync(setup, si.Id, 1000m);
        await SubmitAndDisburseAsync(doc.Id);

        var request = await InUow<IPaymentRequestAppService, PaymentRequestDto>(s => s.CreateAsync(new CreatePaymentRequestDto
        {
            CompanyId = setup.CompanyId,
            ReferenceDoctype = "SalesInvoice",
            ReferenceId = si.Id,
            PartyId = setup.CustomerId,
            GrandTotal = 1000m,
            PaymentGateway = "FPX",
        }));
        await WithUnitOfWorkAsync(() => GetRequiredService<IPaymentRequestAppService>().SubmitAsync(request.Id));
        await WithUnitOfWorkAsync(() => GetRequiredService<IPaymentRequestAppService>().PayAsync(request.Id));

        (await NetDebitAsync(setup.CompanyId, setup.ArDiscountedId)).ShouldBe(0m);
        (await NetDebitAsync(setup.CompanyId, setup.ReceivableId)).ShouldBe(0m);
    }

    [Fact]
    public async Task CancellingLoanJournals_StepsStatusBack_OneAtATime()
    {
        var setup = await SeedAsync("Discounting Journal Cancel Co");
        var si = await CreatePostInvoiceAsync(setup, Today, 1000m);
        var doc = await CreateDraftAsync(setup, si.Id, 1000m);
        await SubmitAndDisburseAsync(doc.Id);
        var settled = await InUow<IInvoiceDiscountingAppService, InvoiceDiscountingDto>(s => s.SettleAsync(doc.Id, Today));

        // Out of order, or undone by a reversal the document would not know about
        await RejectedAsync<IJournalEntryAppService>(s => s.CancelAsync(settled.SanctionJournalEntryId!.Value));
        await RejectedAsync<IJournalEntryAppService>(s => s.CancelAsync(settled.DisbursementJournalEntryId!.Value));
        await RejectedAsync<IJournalEntryAppService>(s => s.CreateReversalAsync(settled.SettlementJournalEntryId!.Value));
        (await NetDebitAsync(setup.CompanyId, setup.ArUnpaidId)).ShouldBe(1000m);

        await WithUnitOfWorkAsync(() => GetRequiredService<IJournalEntryAppService>().CancelAsync(settled.SettlementJournalEntryId!.Value));
        var disbursed = await InUow<IInvoiceDiscountingAppService, InvoiceDiscountingDto>(s => s.GetAsync(doc.Id));
        disbursed.Status.ShouldBe((int)InvoiceDiscountingStatus.Disbursed);
        disbursed.SettlementJournalEntryId.ShouldBeNull();
        (await NetDebitAsync(setup.CompanyId, setup.ArDiscountedId)).ShouldBe(1000m);
        (await PaymentFromTemplateAsync(si.Id)).PaidFromAccountId.ShouldBe(setup.ArDiscountedId);

        await WithUnitOfWorkAsync(() => GetRequiredService<IJournalEntryAppService>().CancelAsync(settled.DisbursementJournalEntryId!.Value));
        var sanctioned = await InUow<IInvoiceDiscountingAppService, InvoiceDiscountingDto>(s => s.GetAsync(doc.Id));
        sanctioned.Status.ShouldBe((int)InvoiceDiscountingStatus.Sanctioned);
        sanctioned.BankCharges.ShouldBe(0m);
        (await NetDebitAsync(setup.CompanyId, setup.ArCreditId)).ShouldBe(1000m);
        (await NetDebitAsync(setup.CompanyId, setup.BankId)).ShouldBe(0m);

        await WithUnitOfWorkAsync(() => GetRequiredService<IInvoiceDiscountingAppService>().CancelAsync(doc.Id));
        (await NetDebitAsync(setup.CompanyId, setup.ReceivableId)).ShouldBe(1000m);
        await WithUnitOfWorkAsync(() => GetRequiredService<ISalesInvoiceAppService>().CancelAsync(si.Id));
        (await NetDebitAsync(setup.CompanyId, setup.ReceivableId)).ShouldBe(0m);
    }

    private static CreateInvoiceDiscountingDto DraftInput(Setup setup, Guid invoiceId, decimal amount) => new()
    {
        CompanyId = setup.CompanyId,
        PostingDate = Today,
        ShortTermLoanAccountId = setup.ShortTermLoanId,
        BankAccountId = setup.BankId,
        BankChargesAccountId = setup.BankChargesId,
        AccountsReceivableCreditAccountId = setup.ArCreditId,
        AccountsReceivableDiscountedAccountId = setup.ArDiscountedId,
        AccountsReceivableUnpaidAccountId = setup.ArUnpaidId,
        Invoices = [new CreateInvoiceDiscountingInvoiceDto { SalesInvoiceId = invoiceId, OutstandingAmount = amount }],
    };

    private Task<InvoiceDiscountingDto> CreateDraftAsync(Setup setup, Guid invoiceId, decimal amount)
        => InUow<IInvoiceDiscountingAppService, InvoiceDiscountingDto>(s => s.CreateAsync(DraftInput(setup, invoiceId, amount)));

    private async Task SubmitAndDisburseAsync(Guid id)
    {
        await WithUnitOfWorkAsync(() => GetRequiredService<IInvoiceDiscountingAppService>().SubmitAsync(
            id, new SubmitInvoiceDiscountingDto { LoanStartDate = Today, LoanPeriodDays = 60 }));
        await WithUnitOfWorkAsync(() => GetRequiredService<IInvoiceDiscountingAppService>().DisburseAsync(
            id, new DisburseInvoiceDiscountingDto { BankCharges = 50m, DisbursementDate = Today }));
    }

    private async Task<List<Guid>> EligibleIdsAsync(Setup setup)
        => (await InUow<IInvoiceDiscountingAppService, List<InvoiceForDiscountingDto>>(s => s.GetEligibleInvoicesAsync(setup.CompanyId)))
            .Select(e => e.InvoiceId).ToList();

    private async Task<CreatePaymentEntryDto> PaymentFromTemplateAsync(Guid invoiceId)
    {
        var template = await InUow<IPaymentEntryAppService, CreatePaymentEntryDto>(s => s.GetPaymentEntryTemplateAsync("SalesInvoice", invoiceId));
        template.ReferenceNumber = "TRF-1";
        template.ReferenceDate = Today;
        return template;
    }

    private static async Task CreateSubmitPostAsync(IPaymentEntryAppService service, CreatePaymentEntryDto input)
    {
        var created = await service.CreateAsync(input);
        await service.SubmitAsync(created.Id);
        await service.PostAsync(created.Id);
    }

    private Task<BusinessException> RejectedAsync<TService>(Func<TService, Task> action) where TService : notnull
        => Should.ThrowAsync<BusinessException>(() => WithUnitOfWorkAsync(() => action(GetRequiredService<TService>())));

    private async Task<SalesInvoiceDto> CreatePostInvoiceAsync(Setup setup, DateTime issueDate, decimal amount)
    {
        return await InUow<ISalesInvoiceAppService, SalesInvoiceDto>(async s =>
        {
            var created = await s.CreateAsync(new CreateSalesInvoiceDto
            {
                CompanyId = setup.CompanyId,
                CustomerId = setup.CustomerId,
                IssueDate = issueDate,
                CostCenterId = setup.CostCenterId,
                Items =
                [
                    new CreateSalesInvoiceItemDto { ItemId = setup.ItemId, Description = "Goods", Quantity = 1m, UnitPrice = amount, TaxAmount = 0m },
                ],
            });
            await s.SubmitAsync(created.Id);
            return await s.PostAsync(created.Id);
        });
    }

    private async Task<Setup> SeedAsync(string companyName)
    {
        Setup? setup = null;
        await WithUnitOfWorkAsync(async () =>
        {
            var companies = GetRequiredService<IRepository<Company, Guid>>();
            var accounts = GetRequiredService<IRepository<Account, Guid>>();
            var rules = GetRequiredService<IRepository<AccountingRule, Guid>>();

            var company = await companies.InsertAsync(
                new Company(Guid.NewGuid(), companyName) { CurrencyCode = "MYR" }, autoSave: true);

            await GetRequiredService<IRepository<FiscalYear, Guid>>().InsertAsync(
                new FiscalYear(Guid.NewGuid(), company.Id, "FY", Today.AddYears(-1), Today.AddYears(1)), autoSave: true);
            await GetRequiredService<IRepository<DocumentSeries, Guid>>().InsertAsync(
                new DocumentSeries(Guid.NewGuid(), company.Id, "SI Series", "SalesInvoice", "SI-ID-"), autoSave: true);
            await GetRequiredService<IRepository<DocumentSeries, Guid>>().InsertAsync(
                new DocumentSeries(Guid.NewGuid(), company.Id, "PE Series", "PaymentEntry", "PE-ID-"), autoSave: true);

            async Task<Guid> AddAccountAsync(string code, string name, AccountType type, AccountSubType? subType = null)
            {
                var acc = new Account(Guid.NewGuid(), company.Id, code, name, type) { Currency = "MYR" };
                if (subType.HasValue) acc.AccountSubType = subType.Value;
                return (await accounts.InsertAsync(acc, autoSave: true)).Id;
            }

            var receivable = await AddAccountAsync("1130", "Accounts Receivable", AccountType.Asset, AccountSubType.AccountsReceivable);
            var arCredit = await AddAccountAsync("1131", "AR Credit", AccountType.Asset, AccountSubType.AccountsReceivable);
            var arDiscounted = await AddAccountAsync("1132", "AR Discounted", AccountType.Asset, AccountSubType.AccountsReceivable);
            var arUnpaid = await AddAccountAsync("1133", "AR Unpaid", AccountType.Asset, AccountSubType.AccountsReceivable);
            var bank = await AddAccountAsync("1120", "Main Bank", AccountType.Asset, AccountSubType.BankAccount);
            var shortTermLoan = await AddAccountAsync("2150", "Short Term Loan", AccountType.Liability);
            var income = await AddAccountAsync("4100", "Sales Revenue", AccountType.Revenue);
            var bankCharges = await AddAccountAsync("5220", "Bank Charges", AccountType.Expense);

            var costCenter = await GetRequiredService<IRepository<CostCenter, Guid>>().InsertAsync(
                new CostCenter(Guid.NewGuid(), company.Id, "Main CC"), autoSave: true);

            company.DefaultReceivableAccountId = receivable;
            company.DefaultBankAccountId = bank;
            company.DefaultIncomeAccountId = income;
            company.DefaultExpenseAccountId = bankCharges;
            company.DefaultCostCenterId = costCenter.Id;
            await companies.UpdateAsync(company, autoSave: true);

            await rules.InsertAsync(
                new AccountingRule(Guid.NewGuid(), company.Id, "AR Debit", "SalesInvoice", isDebit: true, AccountSource.CustomerReceivable, AmountSource.GrandTotal) { SortOrder = 1 }, autoSave: true);
            await rules.InsertAsync(
                new AccountingRule(Guid.NewGuid(), company.Id, "Sales Credit", "SalesInvoice", isDebit: false, AccountSource.ItemIncome, AmountSource.NetTotal) { SortOrder = 2 }, autoSave: true);

            var customer = await GetRequiredService<IRepository<Customer, Guid>>().InsertAsync(
                new Customer(Guid.NewGuid(), company.Id, "Discounting Customer") { DefaultReceivableAccountId = receivable }, autoSave: true);

            var item = await GetRequiredService<IRepository<Item, Guid>>().InsertAsync(
                new Item(Guid.NewGuid(), company.Id, "ID-ITEM", "Goods", ItemType.Service) { MaintainStock = false }, autoSave: true);

            setup = new Setup(company.Id, customer.Id, item.Id, receivable, income, bank, bankCharges, shortTermLoan, arCredit, arDiscounted, arUnpaid, costCenter.Id);
        });
        return setup!;
    }

    private Task<decimal> NetDebitAsync(Guid companyId, Guid accountId)
        => InUow<IRepository<JournalEntry, Guid>, decimal>(async r => (await r.WithDetailsAsync(j => j.Lines))
            .Where(j => j.CompanyId == companyId && j.Status == DocumentStatus.Posted)
            .ToList()
            .SelectMany(j => j.Lines)
            .Where(l => l.AccountId == accountId)
            .Sum(l => l.IsDebit ? l.Amount : -l.Amount));

    private async Task<TResult> InUow<TService, TResult>(Func<TService, Task<TResult>> action) where TService : notnull
    {
        TResult result = default!;
        await WithUnitOfWorkAsync(async () => result = await action(GetRequiredService<TService>()));
        return result;
    }
}
