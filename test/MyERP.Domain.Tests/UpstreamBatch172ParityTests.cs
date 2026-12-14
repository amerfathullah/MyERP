using System;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.CRM.Entities;
using MyERP.Inventory.Entities;
using MyERP.Notification.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 172):
/// - PR #63602 (commit 73ebedaed4): validate FromDate <= ToDate across the final 10 Aging, Sales, and Trends report AppServices (11 endpoints).
/// </summary>
public class UpstreamBatch172ParityTests
{
    [Fact]
    public async Task AgingSalesAndTrendsReports_RejectFromDateAfterToDate_PR63602()
    {
        var companyId = Guid.NewGuid();
        var from = new DateTime(2026, 12, 31);
        var to = new DateTime(2026, 1, 1);

        // 1-2. Aging Report (Receivables & Payables)
        var aging = new AgingReportAppService(
            null!,
            Substitute.For<IRepository<AppNotification, Guid>>());
        var agingInput = new AgingReportRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        };
        (await Should.ThrowAsync<BusinessException>(() => aging.GetReceivablesAgingAsync(agingInput)))
            .Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);
        (await Should.ThrowAsync<BusinessException>(() => aging.GetPayablesAgingAsync(agingInput)))
            .Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 3. Sales Person Wise Transaction Summary
        var spSummary = new SalesPersonWiseTransactionSummaryAppService(
            Substitute.For<IRepository<SalesTeamEntry, Guid>>(),
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<SalesOrder, Guid>>(),
            Substitute.For<IRepository<DeliveryNote, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Territory, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>(),
            Substitute.For<IRepository<SalesPerson, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => spSummary.GetReportAsync(new GetSalesPersonWiseTransactionSummaryInput
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 4. Territory Wise Sales
        var territorySales = new TerritoryWiseSalesAppService(
            Substitute.For<IRepository<Territory, Guid>>(),
            Substitute.For<IRepository<Opportunity, Guid>>(),
            Substitute.For<IRepository<Quotation, Guid>>(),
            Substitute.For<IRepository<SalesOrder, Guid>>(),
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => territorySales.GetReportAsync(new GetTerritoryWiseSalesInput
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 5. Delivery Note Trends
        var dnTrends = new DeliveryNoteTrendsAppService(
            Substitute.For<IRepository<DeliveryNote, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => dnTrends.GetReportAsync(new DeliveryNoteTrendsRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 6. Quotation Trends
        var qTrends = new QuotationTrendsAppService(
            Substitute.For<IRepository<Quotation, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => qTrends.GetReportAsync(new QuotationTrendsRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 7. Sales Invoice Trends
        var siTrends = new SalesInvoiceTrendsAppService(
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => siTrends.GetReportAsync(new SalesInvoiceTrendsRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 8. Sales Order Trends
        var soTrends = new SalesOrderTrendsAppService(
            Substitute.For<IRepository<SalesOrder, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => soTrends.GetReportAsync(new SalesOrderTrendsRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 9. Purchase Invoice Trends
        var piTrends = new PurchaseInvoiceTrendsAppService(
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => piTrends.GetReportAsync(new PurchaseInvoiceTrendsRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 10. Purchase Order Trends
        var poTrends = new PurchaseOrderTrendsAppService(
            Substitute.For<IRepository<PurchaseOrder, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => poTrends.GetReportAsync(new PurchaseOrderTrendsRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 11. Purchase Receipt Trends
        var prTrends = new PurchaseReceiptTrendsAppService(
            Substitute.For<IRepository<PurchaseReceipt, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => prTrends.GetReportAsync(new PurchaseReceiptTrendsRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);
    }
}
