using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Dtos;
using MyERP.EInvoice;
using MyERP.EInvoice.Entities;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using MyERP.Tax;
using MyERP.Tax.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 169):
/// - PR #63602 (commit 73ebedaed4): validate FromDate <= ToDate across core Accounting, Tax, and LHDN E-Invoice report AppServices (11 endpoints).
/// - PR #66608 (commit 8c77b85c3d): wire party account (Receivable/Payable) rejection live in LandedCostVoucherAppService and TaxChargesTemplateAppService.
/// </summary>
public class UpstreamBatch169ParityTests
{
    [Fact]
    public async Task AccountingTaxAndEInvoiceReports_RejectFromDateAfterToDate_PR63602()
    {
        var companyId = Guid.NewGuid();
        var partyId = Guid.NewGuid();
        var from = new DateTime(2026, 12, 31);
        var to = new DateTime(2026, 1, 1);

        // 1-5. ReportingAppService (5 endpoints)
        var reporting = new ReportingAppService(
            Substitute.For<IRepository<Account, Guid>>(),
            Substitute.For<IRepository<JournalEntryLine, Guid>>(),
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            null!,
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>());

        (await Should.ThrowAsync<BusinessException>(() => reporting.GetProfitLossAsync(new ProfitLossRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        (await Should.ThrowAsync<BusinessException>(() => reporting.GetTrialBalanceForPartyAsync(new PartyTrialBalanceRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        (await Should.ThrowAsync<BusinessException>(() => reporting.GetFinancialRatiosAsync(new FinancialRatiosRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        (await Should.ThrowAsync<BusinessException>(() => reporting.GetGeneralAndPaymentLedgerComparisonAsync(
            new GeneralPaymentLedgerComparisonRequestDto
            {
                CompanyId = companyId,
                PeriodStartDate = from,
                PeriodEndDate = to,
            }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        (await Should.ThrowAsync<BusinessException>(() => reporting.GetProfitabilityAnalysisAsync(
            new ProfitabilityAnalysisRequestDto
            {
                CompanyId = companyId,
                FromDate = from,
                ToDate = to,
            }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 6. Cash Flow Statement
        var cashFlow = new CashFlowStatementAppService(
            null!,
            Substitute.For<IRepository<Account, Guid>>(),
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            Substitute.For<IRepository<JournalEntryLine, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => cashFlow.GetCashFlowStatementAsync(new CashFlowRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 7-8. Statement of Accounts (Customer & Supplier)
        var soa = new StatementOfAccountsAppService(
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<PaymentEntry, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => soa.GetCustomerStatementAsync(partyId, companyId, from, to)))
            .Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);
        (await Should.ThrowAsync<BusinessException>(() => soa.GetSupplierStatementAsync(partyId, companyId, from, to)))
            .Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 9. Budget Variance Report
        var budgetVariance = new BudgetVarianceReportAppService(
            Substitute.For<IRepository<Budget, Guid>>(),
            Substitute.For<IRepository<Account, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            null!);
        (await Should.ThrowAsync<BusinessException>(() => budgetVariance.GetReportAsync(new BudgetVarianceRequestDto
        {
            CompanyId = companyId,
            FiscalYearId = Guid.NewGuid(),
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 10. Tax Summary Report
        var taxSummary = new TaxSummaryReportAppService(
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<TransactionTaxRow, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<TaxCategory, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => taxSummary.GetTaxSummaryAsync(companyId, from, to)))
            .Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 11. LHDN E-Invoice VAT Report
        var eInvoice = new EInvoiceAppService(
            null!,
            null!,
            null!,
            null!,
            null!,
            null!,
            Substitute.For<IRepository<EInvoiceSubmission, Guid>>(),
            Substitute.For<IRepository<EInvoiceConsolidation, Guid>>(),
            Substitute.For<IRepository<LhdnSuccessLog, Guid>>(),
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>(),
            Substitute.For<ISettingProvider>());
        (await Should.ThrowAsync<BusinessException>(() => eInvoice.GetVatReportAsync(new LhdnVatReportRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);
    }

    [Theory]
    [InlineData(AccountSubType.AccountsReceivable, "Receivable")]
    [InlineData(AccountSubType.AccountsPayable, "Payable")]
    public async Task LandedCostVoucherCreate_RejectsPartyAccountAsChargeExpense_PR66608(
        AccountSubType partySubType,
        string expectedLabel)
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var prId = Guid.NewGuid();
        var partyAccountId = Guid.NewGuid();

        var pr = new PurchaseReceipt(prId, companyId, Guid.NewGuid(), Guid.NewGuid(), "PR-0001", new DateTime(2026, 6, 1));
        pr.AddItem(itemId, "Widget", 5m, 100m, 0m);
        pr.Submit();

        var partyAccount = new Account(partyAccountId, companyId, "1200", "Debtors", AccountType.Asset)
        {
            AccountSubType = partySubType,
        };

        var prRepo = Substitute.For<IRepository<PurchaseReceipt, Guid>>();
        prRepo.GetAsync(prId).Returns(pr);

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.GetQueryableAsync().Returns(new[] { partyAccount }.AsQueryable());

        var numberGenerator = Substitute.For<IDocumentNumberGenerator>();
        numberGenerator.GenerateAsync("LCV", companyId, Arg.Any<DateTime?>()).Returns("LCV-0001");

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetListAsync(Arg.Any<System.Linq.Expressions.Expression<Func<Item, bool>>>())
            .Returns(new List<Item>());
        var itemValidation = new ItemTransactionValidationService(itemRepo);

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());

        var currentTenant = Substitute.For<ICurrentTenant>();
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<Account, Guid>>().Returns(accountRepo);
        lazy.LazyGetRequiredService<ItemTransactionValidationService>().Returns(itemValidation);
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(currentTenant);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);
        lazy.LazyGetService<ICurrentTenant>(Arg.Any<Func<IServiceProvider, object>>()).Returns(currentTenant);

        var service = new LandedCostVoucherAppService(
            Substitute.For<IRepository<LandedCostVoucher, Guid>>(),
            Substitute.For<IRepository<SerialNo, Guid>>(),
            prRepo,
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            null!,
            null!,
            null!,
            numberGenerator)
        {
            LazyServiceProvider = lazy,
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateLandedCostVoucherDto
        {
            CompanyId = companyId,
            PostingDate = new DateTime(2026, 6, 2),
            Items =
            [
                new CreateLandedCostItemDto
                {
                    ReceiptId = prId,
                    ReceiptType = "PurchaseReceipt",
                    ItemId = itemId,
                    Quantity = 5m,
                    Amount = 500m,
                },
            ],
            Charges =
            [
                new CreateLandedCostChargeDto
                {
                    Description = "Freight",
                    ExpenseAccountId = partyAccountId,
                    Amount = 50m,
                },
            ],
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain(expectedLabel);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Expense Account");
    }

    [Theory]
    [InlineData(AccountSubType.AccountsReceivable, "Receivable")]
    [InlineData(AccountSubType.AccountsPayable, "Payable")]
    public async Task TaxChargesTemplateCreateAndUpdate_RejectsPartyAccountAsTaxAccount_PR66608(
        AccountSubType partySubType,
        string expectedLabel)
    {
        var companyId = Guid.NewGuid();
        var partyAccountId = Guid.NewGuid();
        var templateId = Guid.NewGuid();

        var partyAccount = new Account(partyAccountId, companyId, "2100", "Creditors", AccountType.Liability)
        {
            AccountSubType = partySubType,
        };

        var existingTemplate = new TaxChargesTemplate(templateId, companyId, "SST 6%", TaxTemplateType.Selling);
        var templateRepo = Substitute.For<IRepository<TaxChargesTemplate, Guid>>();
        templateRepo.WithDetailsAsync(Arg.Any<System.Linq.Expressions.Expression<Func<TaxChargesTemplate, object>>[]>())
            .Returns(new[] { existingTemplate }.AsQueryable());

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.GetQueryableAsync().Returns(new[] { partyAccount }.AsQueryable());

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());

        var currentTenant = Substitute.For<ICurrentTenant>();
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<Account, Guid>>().Returns(accountRepo);
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(currentTenant);

        var service = new TaxChargesTemplateAppService(templateRepo)
        {
            LazyServiceProvider = lazy,
        };

        var dto = new CreateTaxChargesTemplateDto
        {
            CompanyId = companyId,
            Name = "SST 6%",
            TemplateType = TaxTemplateType.Selling,
            Rows = new List<CreateTaxChargesTemplateRowDto>
            {
                new()
                {
                    ChargeType = "On Net Total",
                    Rate = 6m,
                    AccountId = partyAccountId,
                    Description = "SST",
                },
            },
        };

        var createEx = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(dto));
        createEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (createEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain(expectedLabel);
        (createEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Tax Account");

        var updateEx = await Should.ThrowAsync<BusinessException>(() => service.UpdateAsync(templateId, dto));
        updateEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (updateEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain(expectedLabel);
        (updateEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Tax Account");
    }
}
