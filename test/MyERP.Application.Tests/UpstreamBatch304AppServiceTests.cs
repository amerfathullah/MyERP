using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

public class UpstreamBatch304AppServiceTests
{
    #region PR #65307 — Do not count Stock Reconciliation as consumption in stock reports

    [Fact]
    public async Task ItemWiseConsumptionAppService_ExcludesStockReconciliationEntries()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var whId = Guid.NewGuid();
        var issueEntryId = Guid.NewGuid();
        var recoId = Guid.NewGuid();

        var item = new Item(itemId, companyId, "ITEM-CONSUME", "Consumable Bolt", ItemType.Goods)
        {
            Uom = "Nos",
        };

        var sles = new List<StockLedgerEntry>
        {
            // Real material issue consumption (-5)
            new StockLedgerEntry(
                Guid.NewGuid(), companyId, itemId, whId,
                new DateTime(2026, 12, 10), TimeSpan.Zero,
                -5m, 10m, 5m, 50m,
                voucherType: "StockEntry", voucherId: issueEntryId),
            // Stock Reconciliation downward count (-20) must NOT be counted as consumption (PR #65307)
            new StockLedgerEntry(
                Guid.NewGuid(), companyId, itemId, whId,
                new DateTime(2026, 12, 11), TimeSpan.Zero,
                -20m, 10m, 0m, 0m,
                voucherType: "StockReconciliation", voucherId: recoId)
            {
                IsAdjustmentEntry = false,
            },
        };

        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(Task.FromResult(sles.AsQueryable()));

        var seRepo = Substitute.For<IRepository<StockEntry, Guid>>();
        seRepo.GetQueryableAsync().Returns(Task.FromResult(new List<StockEntry>().AsQueryable()));

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.WithDetailsAsync(Arg.Any<Expression<Func<Item, object>>[]>())
            .Returns(Task.FromResult(new List<Item> { item }.AsQueryable()));

        var supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supplierRepo.GetQueryableAsync().Returns(Task.FromResult(new List<Supplier>().AsQueryable()));

        var service = new ItemWiseConsumptionAppService(sleRepo, seRepo, itemRepo, supplierRepo);
        var report = await service.GetReportAsync(new ItemWiseConsumptionRequestDto
        {
            CompanyId = companyId,
            FromDate = new DateTime(2026, 12, 1),
            ToDate = new DateTime(2026, 12, 31),
        });

        report.Rows.Count.ShouldBe(1);
        report.Rows[0].ConsumedQty.ShouldBe(5m);
        report.Rows[0].ConsumedAmount.ShouldBe(50m);
    }

    [Fact]
    public async Task ItemwiseRecommendedReorderLevelAppService_ExcludesStockReconciliationAndPurchaseReturns()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var whId = Guid.NewGuid();

        var company = new Company(companyId, "Test Co");
        var item = new Item(itemId, companyId, "ITEM-REORDER", "Filter Cartridge", ItemType.Goods)
        {
            Uom = "Nos",
            MaintainStock = true,
            LeadTimeDays = 5,
            SafetyStock = 2m,
        };

        var sles = new List<StockLedgerEntry>
        {
            // Real consumption (-10)
            new StockLedgerEntry(
                Guid.NewGuid(), companyId, itemId, whId,
                new DateTime(2026, 12, 5), TimeSpan.Zero,
                -10m, 10m, 20m, 200m,
                voucherType: "StockEntry", voucherId: Guid.NewGuid()),
            // Stock Reconciliation (-30) must NOT count as consumption (PR #65307)
            new StockLedgerEntry(
                Guid.NewGuid(), companyId, itemId, whId,
                new DateTime(2026, 12, 6), TimeSpan.Zero,
                -30m, 10m, 10m, 100m,
                voucherType: "StockReconciliation", voucherId: Guid.NewGuid()),
            // Purchase Receipt return (-15) must NOT count as consumption
            new StockLedgerEntry(
                Guid.NewGuid(), companyId, itemId, whId,
                new DateTime(2026, 12, 7), TimeSpan.Zero,
                -15m, 10m, 5m, 50m,
                voucherType: "PurchaseReceipt", voucherId: Guid.NewGuid()),
        };

        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(Task.FromResult(sles.AsQueryable()));

        var seRepo = Substitute.For<IRepository<StockEntry, Guid>>();
        seRepo.GetQueryableAsync().Returns(Task.FromResult(new List<StockEntry>().AsQueryable()));

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new List<Item> { item }.AsQueryable()));

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Company?>(company));

        var service = new ItemwiseRecommendedReorderLevelAppService(sleRepo, seRepo, itemRepo, companyRepo);
        var report = await service.GetReportAsync(new ItemwiseRecommendedReorderLevelFilterDto
        {
            CompanyId = companyId,
            FromDate = new DateTime(2026, 12, 1),
            ToDate = new DateTime(2026, 12, 10),
        });

        report.Rows.Count.ShouldBe(1);
        report.Rows[0].ConsumedQty.ShouldBe(10m);
        report.Rows[0].TotalOutgoing.ShouldBe(10m);
    }

    #endregion
}
