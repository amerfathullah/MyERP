using System;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.CRM;
using MyERP.CRM.Entities;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing;
using MyERP.Manufacturing.Entities;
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
/// Upstream ERPNext parity tests (Batch 171):
/// - PR #63602 (commit 73ebedaed4): validate FromDate <= ToDate across 10 Purchasing, Manufacturing, CRM, and Sales report AppServices (15 endpoints).
/// </summary>
public class UpstreamBatch171ParityTests
{
    [Fact]
    public async Task PurchasingManufacturingCrmAndSalesReports_RejectFromDateAfterToDate_PR63602()
    {
        var companyId = Guid.NewGuid();
        var from = new DateTime(2026, 12, 31);
        var to = new DateTime(2026, 1, 1);

        // 1. Material Requests Without Supplier Quotations
        var mrWithoutSq = new MaterialRequestsWithoutSupplierQuotationsAppService(
            Substitute.For<IRepository<MaterialRequest, Guid>>(),
            Substitute.For<IRepository<SupplierQuotation, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => mrWithoutSq.GetReportAsync(new MaterialRequestsWithoutSupplierQuotationsFilterDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 2. Requested Items To Order And Receive
        var requestedToOrder = new RequestedItemsToOrderAndReceiveAppService(
            Substitute.For<IRepository<MaterialRequest, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => requestedToOrder.GetReportAsync(new RequestedItemsFilterDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 3-5. Subcontracting Inward Report (3 endpoints)
        var inwardReport = new SubcontractingInwardReportAppService(
            Substitute.For<IRepository<SubcontractingInwardOrder, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<SalesOrder, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>());
        var inwardFilter = new SubcontractingInwardReportFilterDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        };
        (await Should.ThrowAsync<BusinessException>(() => inwardReport.GetItemsToBeDeliveredReportAsync(inwardFilter)))
            .Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);
        (await Should.ThrowAsync<BusinessException>(() => inwardReport.GetOrderSummaryReportAsync(inwardFilter)))
            .Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);
        (await Should.ThrowAsync<BusinessException>(() => inwardReport.GetRawMaterialsToBeReceivedReportAsync(inwardFilter)))
            .Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 6. BOM Variance Report
        var bomVariance = new BomVarianceReportAppService(
            Substitute.For<IRepository<WorkOrder, Guid>>(),
            Substitute.For<IRepository<BillOfMaterials, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => bomVariance.GetReportAsync(new BomVarianceReportRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 7-9. Sales Pipeline AppService (3 endpoints)
        var salesPipeline = new SalesPipelineAppService(
            Substitute.For<IRepository<Lead, Guid>>(),
            Substitute.For<IRepository<Opportunity, Guid>>(),
            Substitute.For<IRepository<Quotation, Guid>>(),
            Substitute.For<IRepository<SalesOrder, Guid>>(),
            Substitute.For<IRepository<SalesStage, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => salesPipeline.GetOpportunitySummaryBySalesStageAsync(
            new GetOpportunitySummaryBySalesStageRequestDto
            {
                CompanyId = companyId,
                FromDate = from,
                ToDate = to,
            }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);
        (await Should.ThrowAsync<BusinessException>(() => salesPipeline.GetFirstResponseTimeReportAsync(
            new GetFirstResponseTimeReportRequestDto
            {
                CompanyId = companyId,
                FromDate = from,
                ToDate = to,
            }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);
        (await Should.ThrowAsync<BusinessException>(() => salesPipeline.GetLostOpportunityReportAsync(
            new GetLostOpportunityReportRequestDto
            {
                CompanyId = companyId,
                FromDate = from,
                ToDate = to,
            }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 10-11. Sales Analytics (2 endpoints)
        var salesAnalytics = new SalesAnalyticsAppService(
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => salesAnalytics.GetReportAsync(new SalesAnalyticsRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);
        (await Should.ThrowAsync<BusinessException>(() => salesAnalytics.GetCustomerAcquisitionAndLoyaltyReportAsync(
            new CustomerAcquisitionAndLoyaltyInputDto
            {
                CompanyId = companyId,
                FromDate = from,
                ToDate = to,
            }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 12. Lost Quotations
        var lostQuotations = new LostQuotationsAppService(
            Substitute.For<IRepository<Quotation, Guid>>(),
            Substitute.For<IRepository<QuotationLostReasonDetail, Guid>>(),
            Substitute.For<IRepository<QuotationLostReason, Guid>>(),
            Substitute.For<IRepository<CompetitorDetail, Guid>>(),
            Substitute.For<IRepository<Competitor, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => lostQuotations.GetReportAsync(new GetLostQuotationsReportInput
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 13. Payment Terms Status for Sales Order
        var paymentTermsStatus = new PaymentTermsStatusForSalesOrderAppService(
            Substitute.For<IRepository<SalesOrder, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<PaymentTermsTemplate, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => paymentTermsStatus.GetReportAsync(new PaymentTermsStatusForSalesOrderRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 14. Pending SO Items for Purchase Request
        var pendingSo = new PendingSoItemsForPurchaseRequestAppService(
            Substitute.For<IRepository<SalesOrder, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<MaterialRequest, Guid>>(),
            null!);
        (await Should.ThrowAsync<BusinessException>(() => pendingSo.GetReportAsync(new PendingSoItemsForPurchaseRequestRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        // 15. Sales Payment Summary
        var salesPayment = new SalesPaymentSummaryAppService(
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>(),
            Substitute.For<IRepository<PosProfile, Guid>>(),
            Substitute.For<IRepository<PaymentEntry, Guid>>());
        (await Should.ThrowAsync<BusinessException>(() => salesPayment.GetReportAsync(new SalesPaymentSummaryFilterDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);
    }
}
