using System;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 167):
/// - PR #63602 (commit 73ebedaed4): validate FromDate <= ToDate across 8 Manufacturing, Purchasing, and Sales report AppServices (9 endpoints).
/// - PR #64197 (commit ff63399b6c): SubcontractingReceipt books 0 service cost on return of rejected items and
///   inherits original receipt service cost per qty on return of accepted items.
/// </summary>
public class UpstreamBatch167ParityTests
{
    [Fact]
    public async Task ManufacturingPurchasingAndSalesReports_RejectFromDateAfterToDate_PR63602()
    {
        var companyId = Guid.NewGuid();
        var from = new DateTime(2026, 12, 31);
        var to = new DateTime(2026, 1, 1);

        // 1. Issued Items Against Work Order
        var issuedService = new IssuedItemsAgainstWorkOrderAppService(
            Substitute.For<IRepository<StockEntry, Guid>>(),
            Substitute.For<IRepository<WorkOrder, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>(),
            Substitute.For<IRepository<Bin, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => issuedService.GetReportAsync(new IssuedItemsAgainstWorkOrderRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 2. Job Card Summary
        var jcSummary = new JobCardSummaryAppService(
            Substitute.For<IRepository<JobCard, Guid>>(),
            Substitute.For<IRepository<WorkOrder, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<Workstation, Guid>>(),
            Substitute.For<IRepository<Operation, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => jcSummary.GetSummaryAsync(new JobCardSummaryRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 3. Process Loss Report
        var processLoss = new ProcessLossReportAppService(
            Substitute.For<IRepository<StockEntry, Guid>>(),
            Substitute.For<IRepository<WorkOrder, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => processLoss.GetReportAsync(new ProcessLossReportRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 4. Work Order Consumed Materials
        var consumed = new WorkOrderConsumedMaterialsAppService(
            Substitute.For<IRepository<WorkOrder, Guid>>(),
            Substitute.For<IRepository<StockEntry, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => consumed.GetReportAsync(new WorkOrderConsumedMaterialsRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 5. Work Order Summary
        var woSummary = new WorkOrderSummaryAppService(
            Substitute.For<IRepository<WorkOrder, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<SalesOrder, Guid>>(),
            Substitute.For<IRepository<ManufacturingSettings, Guid>>(),
            Substitute.For<IRepository<StockEntry, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => woSummary.GetSummaryAsync(new WorkOrderSummaryRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 6. Cost of Poor Quality Report
        var copq = new CostOfPoorQualityReportAppService(
            Substitute.For<IRepository<JobCard, Guid>>(),
            Substitute.For<IRepository<Operation, Guid>>(),
            Substitute.For<IRepository<Workstation, Guid>>(),
            Substitute.For<IRepository<WorkOrder, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => copq.GetReportAsync(new CostOfPoorQualityReportRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 7 & 8. Purchase Register + Item-Wise Purchase Register
        var purchaseRegister = new PurchaseRegisterAppService(
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<PaymentEntry, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => purchaseRegister.GetReportAsync(new RegisterFilterDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);
        (await Should.ThrowAsync<BusinessException>(() => purchaseRegister.GetItemWiseReportAsync(new ItemWiseRegisterFilterDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 9. Gross Profit Report
        var grossProfit = new GrossProfitReportAppService(
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            null!,
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => grossProfit.GetReportAsync(new GrossProfitRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);
    }

    [Fact]
    public void SubcontractingReceipt_RejectedReturnBooksZeroServiceCost_PR64197()
    {
        // Returning rejected items -> 0 service cost (rejected qty was received without service cost)
        SubcontractingReceipt.ResolveReturnRowServiceCostPerQty(
            isRejectedReturnRow: true,
            originalReceiptRowServiceCostPerQty: 25m).ShouldBe(0m);

        // Returning accepted items -> inherits original receipt row's service cost per qty
        SubcontractingReceipt.ResolveReturnRowServiceCostPerQty(
            isRejectedReturnRow: false,
            originalReceiptRowServiceCostPerQty: 25m).ShouldBe(25m);

        // Missing original cost -> 0 for rejected return, fallback for accepted return
        SubcontractingReceipt.ResolveReturnRowServiceCostPerQty(
            isRejectedReturnRow: true,
            originalReceiptRowServiceCostPerQty: null,
            fallbackServiceCostPerQty: 15m).ShouldBe(0m);
        SubcontractingReceipt.ResolveReturnRowServiceCostPerQty(
            isRejectedReturnRow: false,
            originalReceiptRowServiceCostPerQty: null,
            fallbackServiceCostPerQty: 15m).ShouldBe(15m);
    }
}
