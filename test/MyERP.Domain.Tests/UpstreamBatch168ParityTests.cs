using System;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.CRM;
using MyERP.CRM.Entities;
using MyERP.Inventory.Entities;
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
/// Upstream ERPNext parity tests (Batch 168):
/// - PR #63602 (commit 73ebedaed4): validate FromDate <= ToDate across 8 Sales, Purchasing, and CRM report AppServices (9 endpoints).
/// </summary>
public class UpstreamBatch168ParityTests
{
    [Fact]
    public async Task SalesPurchasingAndCrmReports_RejectFromDateAfterToDate_PR63602()
    {
        var companyId = Guid.NewGuid();
        var from = new DateTime(2026, 12, 31);
        var to = new DateTime(2026, 1, 1);

        // 1 & 2. Sales Register + Item-Wise Sales Register
        var salesRegister = new SalesRegisterAppService(
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<PaymentEntry, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => salesRegister.GetReportAsync(new RegisterFilterDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);
        (await Should.ThrowAsync<BusinessException>(() => salesRegister.GetItemWiseReportAsync(new ItemWiseSalesRegisterFilterDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 3. Customer Ledger Summary
        var customerLedger = new CustomerLedgerSummaryAppService(
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<PaymentEntry, Guid>>(),
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => customerLedger.GetReportAsync(new CustomerLedgerSummaryRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 4. Customer Revenue
        var customerRevenue = new CustomerRevenueAppService(
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => customerRevenue.GetReportAsync(new RegisterFilterDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 5. Supplier Ledger Summary
        var supplierLedger = new SupplierLedgerSummaryAppService(
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<PaymentEntry, Guid>>(),
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => supplierLedger.GetReportAsync(new SupplierLedgerSummaryRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 6. Supplier Payment Summary
        var supplierPayment = new SupplierPaymentSummaryAppService(
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => supplierPayment.GetReportAsync(new RegisterFilterDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 7. Supplier Delivery Performance
        var supplierDelivery = new SupplierDeliveryPerformanceAppService(
            Substitute.For<IRepository<PurchaseOrder, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => supplierDelivery.GetReportAsync(new RegisterFilterDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 8. Purchase Analytics
        var purchaseAnalytics = new PurchaseAnalyticsAppService(
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => purchaseAnalytics.GetReportAsync(new PurchaseAnalyticsRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 9. Campaign Efficiency
        var campaignEfficiency = new CampaignEfficiencyAppService(
            Substitute.For<IRepository<Lead, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Opportunity, Guid>>(),
            Substitute.For<IRepository<Quotation, Guid>>(),
            Substitute.For<IRepository<SalesOrder, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => campaignEfficiency.GetReportAsync(new CampaignEfficiencyFilterDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);
    }
}
