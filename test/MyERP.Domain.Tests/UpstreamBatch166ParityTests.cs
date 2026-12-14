using System;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Identity;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 166):
/// - PR #63602 (commit 73ebedaed4): validate FromDate <= ToDate across 9 core Accounting & Inventory report AppServices.
/// </summary>
public class UpstreamBatch166ParityTests
{
    [Fact]
    public async Task CoreAccountingAndInventoryReports_RejectFromDateAfterToDate_PR63602()
    {
        var companyId = Guid.NewGuid();
        var from = new DateTime(2026, 12, 31);
        var to = new DateTime(2026, 1, 1);

        // 1. General Ledger
        var glService = new GeneralLedgerAppService(
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            Substitute.For<IRepository<Account, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => glService.GetReportAsync(new GeneralLedgerFilterDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 2. Profit & Loss by Cost Center
        var plService = new ProfitLossByCostCenterAppService(
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            Substitute.For<IRepository<CostCenter, Guid>>(),
            Substitute.For<IRepository<Account, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => plService.GetReportAsync(companyId, from, to)))
            .Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 3. Batch-Wise Balance History
        var batchHistoryService = new BatchWiseBalanceHistoryAppService(
            Substitute.For<IRepository<StockLedgerEntry, Guid>>(),
            Substitute.For<IRepository<SerialAndBatchBundle, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>(),
            Substitute.For<IRepository<Batch, Guid>>(),
            Substitute.For<IRepository<StockReservationEntry, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => batchHistoryService.GetReportAsync(new BatchWiseBalanceHistoryFilterDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 4. Serial and Batch-Wise Stock Balance
        var sbBalanceService = new SerialAndBatchWiseStockBalanceAppService(
            Substitute.For<IRepository<StockLedgerEntry, Guid>>(),
            Substitute.For<IRepository<SerialAndBatchBundle, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>(),
            Substitute.For<IRepository<Batch, Guid>>(),
            Substitute.For<IRepository<SerialNo, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => sbBalanceService.GetReportAsync(new SerialAndBatchWiseStockBalanceFilterDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 5. Serial No Ledger
        var snLedgerService = new SerialNoLedgerAppService(
            Substitute.For<IRepository<StockLedgerEntry, Guid>>(),
            Substitute.For<IRepository<SerialAndBatchBundle, Guid>>(),
            Substitute.For<IRepository<SerialNo, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => snLedgerService.GetReportAsync(new SerialNoLedgerFilterDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 6. Inventory Turnover
        var turnoverService = new InventoryTurnoverAppService(
            Substitute.For<IRepository<StockLedgerEntry, Guid>>(),
            Substitute.For<IRepository<Bin, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => turnoverService.GetReportAsync(companyId, from, to)))
            .Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 7. Item-Wise Consumption
        var consumptionService = new ItemWiseConsumptionAppService(
            Substitute.For<IRepository<StockLedgerEntry, Guid>>(),
            Substitute.For<IRepository<StockEntry, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => consumptionService.GetReportAsync(new ItemWiseConsumptionRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 8. Landed Cost Report
        var landedCostService = new LandedCostReportAppService(
            Substitute.For<IRepository<LandedCostVoucher, Guid>>(),
            Substitute.For<IRepository<PurchaseReceipt, Guid>>(),
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<StockEntry, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => landedCostService.GetReportAsync(new LandedCostReportFilterDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 9. Quality Inspection Summary
        var qiSummaryService = new QualityInspectionSummaryAppService(
            Substitute.For<IRepository<QualityInspection, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<IdentityUser, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => qiSummaryService.GetReportAsync(new QualityInspectionSummaryRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);
    }
}
