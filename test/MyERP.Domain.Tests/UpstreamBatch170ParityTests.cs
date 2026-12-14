using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory;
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
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 170):
/// - PR #63602 (commit 73ebedaed4): validate FromDate <= ToDate across 9 Inventory report AppServices.
/// - PR #66608 (commit 8c77b85c3d): reject Receivable/Payable party accounts in ItemTaxTemplateAppService Create/Update.
/// </summary>
public class UpstreamBatch170ParityTests
{
    [Fact]
    public async Task InventoryReports_RejectFromDateAfterToDate_PR63602()
    {
        var companyId = Guid.NewGuid();
        var from = new DateTime(2026, 12, 31);
        var to = new DateTime(2026, 1, 1);

        // 1. Stock Ledger Movement Summary
        var stockLedger = new StockLedgerAppService(
            Substitute.For<IRepository<StockLedgerEntry, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => stockLedger.GetStockMovementSummaryAsync(companyId, from, to)))
            .Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 2. Stock Balance (Batch-Wise Balance)
        var stockBalance = new StockBalanceAppService(
            Substitute.For<IRepository<Bin, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>(),
            Substitute.For<IRepository<StockLedgerEntry, Guid>>(),
            Substitute.For<IRepository<Batch, Guid>>(),
            null!);
        (await Should.ThrowAsync<BusinessException>(() => stockBalance.GetBatchWiseBalanceAsync(new GetBatchWiseBalanceRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 3. Available Serial No Report
        var availableSerial = new AvailableSerialNoReportAppService(
            Substitute.For<IRepository<StockLedgerEntry, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>(),
            Substitute.For<IRepository<SerialNo, Guid>>(),
            Substitute.For<IRepository<SerialAndBatchBundle, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => availableSerial.GetReportAsync(new AvailableSerialNoFilterDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 4. Batch Item Expiry Status
        var batchExpiry = new BatchItemExpiryStatusAppService(
            Substitute.For<IRepository<Batch, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<StockLedgerEntry, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => batchExpiry.GetReportAsync(new BatchItemExpiryStatusRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 5. Negative Batch Report
        var negativeBatch = new NegativeBatchReportAppService(
            Substitute.For<IRepository<StockLedgerEntry, Guid>>(),
            Substitute.For<IRepository<SerialAndBatchBundle, Guid>>(),
            Substitute.For<IRepository<Batch, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => negativeBatch.GetReportAsync(new NegativeBatchFilterDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 6. Requested Items To Transfer
        var requestedTransfer = new RequestedItemsToTransferAppService(
            Substitute.For<IRepository<MaterialRequest, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => requestedTransfer.GetReportAsync(new RequestedItemsToTransferFilterDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 7. Reserved Stock Report
        var reservedStock = new ReservedStockReportAppService(
            Substitute.For<IRepository<StockReservationEntry, Guid>>(),
            Substitute.For<IRepository<Bin, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>(),
            Substitute.For<IRepository<Batch, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => reservedStock.GetReportAsync(new ReservedStockFilterDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 8. Serial and Batch Summary
        var serialBatchSummary = new SerialAndBatchSummaryAppService(
            Substitute.For<IRepository<SerialAndBatchBundle, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>(),
            Substitute.For<IRepository<Batch, Guid>>(),
            Substitute.For<IRepository<StockEntry, Guid>>(),
            Substitute.For<IRepository<PurchaseReceipt, Guid>>(),
            Substitute.For<IRepository<DeliveryNote, Guid>>(),
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<StockReconciliation, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => serialBatchSummary.GetReportAsync(new SerialAndBatchSummaryFilterDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 9. Stock Ledger Entries of Cancelled Vouchers
        var cancelledSle = new StockLedgerEntriesOfCancelledVouchersAppService(
            Substitute.For<IRepository<StockLedgerEntry, Guid>>(),
            Substitute.For<IRepository<StockEntry, Guid>>(),
            Substitute.For<IRepository<PurchaseReceipt, Guid>>(),
            Substitute.For<IRepository<DeliveryNote, Guid>>(),
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<StockReconciliation, Guid>>(),
            Substitute.For<IRepository<SerialAndBatchBundle, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>(),
            Substitute.For<IRepostItemValuationAppService>());
        (await Should.ThrowAsync<BusinessException>(() => cancelledSle.GetReportAsync(new StockLedgerEntriesOfCancelledVouchersFilterDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);
    }

    [Theory]
    [InlineData(AccountSubType.AccountsReceivable, "Receivable")]
    [InlineData(AccountSubType.AccountsPayable, "Payable")]
    public async Task ItemTaxTemplateCreateAndUpdate_RejectsPartyAccountAsTaxAccount_PR66608(
        AccountSubType partySubType,
        string expectedLabel)
    {
        var companyId = Guid.NewGuid();
        var partyAccountId = Guid.NewGuid();
        var templateId = Guid.NewGuid();

        var partyAccount = new Account(partyAccountId, companyId, "1200", "Debtors", AccountType.Asset)
        {
            AccountSubType = partySubType,
        };

        var existingTemplate = new ItemTaxTemplate(templateId, companyId, "SST 10%");
        var templateRepo = Substitute.For<IRepository<ItemTaxTemplate, Guid>>();
        templateRepo.WithDetailsAsync().Returns(new[] { existingTemplate }.AsQueryable());

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.GetQueryableAsync().Returns(new[] { partyAccount }.AsQueryable());
        accountRepo.GetListAsync(Arg.Any<System.Linq.Expressions.Expression<Func<Account, bool>>>())
            .Returns(new List<Account> { partyAccount });

        var restrictionRepo = Substitute.For<IRepository<CompanyRestrictionEntry, Guid>>();
        restrictionRepo.GetQueryableAsync().Returns(Array.Empty<CompanyRestrictionEntry>().AsQueryable());

        var companyRestriction = new CompanyRestrictionValidationService(
            restrictionRepo,
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            accountRepo,
            Substitute.For<IRepository<Warehouse, Guid>>());

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(companyRestriction);
        lazy.LazyGetService<IRepository<Account, Guid>>().Returns(accountRepo);

        var service = new ItemTaxTemplateAppService(templateRepo)
        {
            LazyServiceProvider = lazy,
        };

        var details = new[]
        {
            new CreateItemTaxTemplateDetailDto
            {
                TaxAccountId = partyAccountId,
                TaxRate = 10m,
                NotApplicable = false,
            },
        };

        var createEx = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateItemTaxTemplateDto
        {
            CompanyId = companyId,
            Title = "SST 10%",
            Details = details,
        }));
        createEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (createEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain(expectedLabel);
        (createEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Tax Account");

        var updateEx = await Should.ThrowAsync<BusinessException>(() => service.UpdateAsync(templateId, new UpdateItemTaxTemplateDto
        {
            Title = "SST 10% Updated",
            IsDisabled = false,
            Details = details,
        }));
        updateEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (updateEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain(expectedLabel);
        (updateEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Tax Account");
    }
}
