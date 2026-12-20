using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

public class UpstreamBatch236ParityTests
{
    [Fact]
    public async Task SalesAnalyticsAppService_GetReportAsync_IncludesTimestampedInvoicesOnToDate()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var customer = new Customer(customerId, companyId, "Acme Co");
        var invoice = new SalesInvoice(
            Guid.NewGuid(), companyId, customerId, "SINV-2026-500",
            new DateTime(2026, 6, 30, 17, 30, 0));
        invoice.AddItem(itemId, "Widget", 4m, 50m, 0m);
        invoice.Submit();
        invoice.Post();

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { invoice }.AsQueryable()));

        var customerRepo = Substitute.For<IRepository<Customer, Guid>>();
        customerRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { customer }.AsQueryable()));

        var service = new SalesAnalyticsAppService(
            siRepo,
            customerRepo,
            Substitute.For<IRepository<Item, Guid>>());

        // Timestamped invoice on June 30 17:30 must be included when ToDate is June 30 00:00
        var report = await service.GetReportAsync(new SalesAnalyticsRequestDto
        {
            CompanyId = companyId,
            FromDate = new DateTime(2026, 6, 1),
            ToDate = new DateTime(2026, 6, 30),
            PeriodType = AnalyticsPeriodType.Monthly,
            GroupBy = AnalyticsGroupBy.Customer,
        });

        report.Rows.Count.ShouldBe(1);
        report.GrandTotal.ShouldBe(200m);
    }

    [Fact]
    public async Task PurchaseAnalyticsAppService_GetReportAsync_IncludesTimestampedInvoicesOnToDate()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var supplier = new Supplier(supplierId, companyId, "Supply Co");
        var invoice = new PurchaseInvoice(
            Guid.NewGuid(), companyId, supplierId, "PINV-2026-500",
            new DateTime(2026, 6, 30, 17, 30, 0));
        invoice.AddItem(itemId, "Steel", 3m, 100m, 0m);
        invoice.Submit();
        invoice.Post();

        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { invoice }.AsQueryable()));

        var supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supplierRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { supplier }.AsQueryable()));

        var service = new PurchaseAnalyticsAppService(
            piRepo,
            supplierRepo,
            Substitute.For<IRepository<Item, Guid>>());

        var report = await service.GetReportAsync(new PurchaseAnalyticsRequestDto
        {
            CompanyId = companyId,
            FromDate = new DateTime(2026, 6, 1),
            ToDate = new DateTime(2026, 6, 30),
            PeriodType = AnalyticsPeriodType.Monthly,
            GroupBy = AnalyticsGroupBy.Customer,
        });

        report.Rows.Count.ShouldBe(1);
        report.GrandTotal.ShouldBe(300m);
    }

    [Fact]
    public async Task InventoryTurnoverAppService_GetReportAsync_IncludesTimestampedSlesOnToDate()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();

        var item = new Item(itemId, companyId, "ITM-TURN", "Bolt", ItemType.Goods);
        var wh = new Warehouse(warehouseId, companyId, "Main WH");
        var bin = new Bin(Guid.NewGuid(), itemId, warehouseId)
        {
            ActualQty = 10m,
            ValuationRate = 25m,
            StockValue = 250m,
        };
        var sle = new StockLedgerEntry(
            Guid.NewGuid(), companyId, itemId, warehouseId,
            postingDate: new DateTime(2026, 6, 30, 19, 0, 0),
            quantityChange: -5m,
            valuationRate: 25m,
            balanceQuantity: 10m,
            balanceValue: 250m)
        {
            StockValueDifference = -125m,
            VoucherType = "DeliveryNote",
            VoucherId = Guid.NewGuid(),
        };

        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { sle }.AsQueryable()));

        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { bin }.AsQueryable()));

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { wh }.AsQueryable()));

        var service = new InventoryTurnoverAppService(sleRepo, binRepo, itemRepo, whRepo);

        var report = await service.GetReportAsync(
            companyId,
            new DateTime(2026, 6, 1),
            new DateTime(2026, 6, 30));

        report.Items.Count.ShouldBe(1);
        report.Items[0].ConsumedQty.ShouldBe(5m);
        report.Items[0].ConsumedValue.ShouldBe(125m);
    }
}
