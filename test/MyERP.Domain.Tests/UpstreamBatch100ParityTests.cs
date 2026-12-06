using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing;
using MyERP.Manufacturing.DomainServices;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 100:
/// - MaterialRequirementsPlanningAppService expands parent WarehouseId tree across Bins and Sales Orders.
/// - ReportingAppService.GetTrialBalanceForPartyAsync expands parent AccountId tree.
/// - ReservedStockReportAppService expands parent WarehouseId tree.
/// - SerialAndBatchSummaryAppService expands parent WarehouseId tree.
/// - SerialNoWarrantyExpiryAppService expands parent WarehouseId tree.
/// - StockLedgerEntriesOfCancelledVouchersAppService expands parent WarehouseId tree.
/// </summary>
public class UpstreamBatch100ParityTests
{
    [Fact]
    public async Task MaterialRequirementsPlanning_ExpandsParentWarehouse()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var parentWhId = Guid.NewGuid();
        var childWhId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var fromDate = new DateTime(2026, 9, 1);
        var toDate = new DateTime(2026, 9, 30);

        var parentWh = new Warehouse(parentWhId, companyId, "All WH") { IsGroup = true, IsActive = true };
        var childWh = new Warehouse(childWhId, companyId, "Plant A") { ParentWarehouseId = parentWhId, IsGroup = false, IsActive = true };
        var item = new Item(itemId, companyId, "MRP-100", "Bracket", ItemType.Goods) { IsActive = true, MaintainStock = true };
        var bin = new Bin(Guid.NewGuid(), itemId, childWhId);
        bin.UpdateActualQty(30m, 300m);

        var so = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-MRP-100", new DateTime(2026, 9, 10));
        so.AddItem(itemId, "Bracket", 50m, 10m, 0m);
        so.Items.First().WarehouseId = childWhId;
        so.Items.First().DeliveryDate = new DateTime(2026, 9, 15);
        so.Submit();

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        var bomRepo = Substitute.For<IRepository<BillOfMaterials, Guid>>();
        bomRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<BillOfMaterials>().AsQueryable()));
        var mpsRepo = Substitute.For<IRepository<MasterProductionSchedule, Guid>>();
        mpsRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<MasterProductionSchedule>().AsQueryable()));
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { so }.AsQueryable()));
        var woRepo = Substitute.For<IRepository<WorkOrder, Guid>>();
        woRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<WorkOrder>().AsQueryable()));
        var poRepo = Substitute.For<IRepository<PurchaseOrder, Guid>>();
        poRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<PurchaseOrder>().AsQueryable()));
        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { bin }.AsQueryable()));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentWh, childWh }.AsQueryable()));
        var numGen = Substitute.For<IDocumentNumberGenerator>();
        var leadTimeSvc = new MasterProductionScheduleService(itemRepo, bomRepo);

        var lazyProvider = Substitute.For<IAbpLazyServiceProvider>();
        lazyProvider.LazyGetService<IRepository<Warehouse, Guid>>().Returns(whRepo);

        var svc = new MaterialRequirementsPlanningAppService(
            itemRepo, bomRepo, mpsRepo, soRepo, woRepo, poRepo, binRepo, numGen, leadTimeSvc)
        {
            LazyServiceProvider = lazyProvider,
        };

        var report = await svc.GetReportAsync(new MaterialRequirementsPlanningFilterDto
        {
            CompanyId = companyId,
            WarehouseId = parentWhId,
            FromDate = fromDate,
            ToDate = toDate,
            BucketSize = MrpBucketSize.Monthly,
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].ItemCode.ShouldBe("MRP-100");
        report.Rows[0].CurrentStock.ShouldBe(30m);
        report.Rows[0].Buckets.Sum(b => b.GrossRequirements).ShouldBe(50m);
    }

    [Fact]
    public async Task TrialBalanceForParty_ExpandsParentAccount()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var parentAccId = Guid.NewGuid();
        var childAccId = Guid.NewGuid();
        var revAccId = Guid.NewGuid();

        var parentAcc = new Account(parentAccId, companyId, "1200", "Accounts Receivable", AccountType.Asset) { IsGroup = true };
        var childAcc = new Account(childAccId, companyId, "1210", "Local Debtors", AccountType.Asset);
        childAcc.SetParent(parentAccId);

        var customer = new Customer(customerId, companyId, "KL Buyer");
        var je = new JournalEntry(Guid.NewGuid(), companyId, Guid.NewGuid(), new DateTime(2026, 9, 12));
        je.AddLine(childAccId, isDebit: true, amount: 750m, partyType: "Customer", partyId: customerId);
        je.AddLine(revAccId, isDebit: false, amount: 750m);
        je.Post();

        var accRepo = Substitute.For<IRepository<Account, Guid>>();
        accRepo.GetListAsync(Arg.Any<Expression<Func<Account, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Account> { parentAcc, childAcc }));
        var jlRepo = Substitute.For<IRepository<JournalEntryLine, Guid>>();
        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.GetListAsync(Arg.Any<Expression<Func<JournalEntry, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<JournalEntry> { je }));
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { customer }.AsQueryable()));
        var supRepo = Substitute.For<IRepository<Supplier, Guid>>();
        var compRepo = Substitute.For<IRepository<Company, Guid>>();
        compRepo.FindAsync(companyId).Returns(Task.FromResult<Company?>(null));

        var svc = new ReportingAppService(accRepo, jlRepo, jeRepo, null!, custRepo, supRepo, compRepo);

        var report = await svc.GetTrialBalanceForPartyAsync(new PartyTrialBalanceRequestDto
        {
            CompanyId = companyId,
            PartyType = "Customer",
            AccountId = parentAccId,
            FromDate = new DateTime(2026, 9, 1),
            ToDate = new DateTime(2026, 9, 30),
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].PartyId.ShouldBe(customerId);
        report.Rows[0].Debit.ShouldBe(750m);
    }

    [Fact]
    public async Task ReservedStockReport_ExpandsParentWarehouse()
    {
        var companyId = Guid.NewGuid();
        var parentWhId = Guid.NewGuid();
        var childWhId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var now = DateTime.UtcNow.Date;

        var parentWh = new Warehouse(parentWhId, companyId, "All WH") { IsGroup = true, IsActive = true };
        var childWh = new Warehouse(childWhId, companyId, "Bay 3") { ParentWarehouseId = parentWhId, IsGroup = false, IsActive = true };
        var item = new Item(itemId, companyId, "RES-100", "Valve", ItemType.Goods);
        var bin = new Bin(Guid.NewGuid(), itemId, childWhId);
        bin.UpdateActualQty(20m, 400m);

        var sre = new StockReservationEntry(Guid.NewGuid(), companyId, itemId, childWhId, "SalesOrder", Guid.NewGuid(), 7m);
        sre.Submit();
        typeof(StockReservationEntry).GetProperty("CreationTime")!.SetValue(sre, now);

        var sreRepo = Substitute.For<IRepository<StockReservationEntry, Guid>>();
        sreRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { sre }.AsQueryable()));
        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { bin }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentWh, childWh }.AsQueryable()));
        var batchRepo = Substitute.For<IRepository<Batch, Guid>>();
        batchRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Batch>().AsQueryable()));

        var svc = new ReservedStockReportAppService(sreRepo, binRepo, itemRepo, whRepo, batchRepo);

        var report = await svc.GetReportAsync(new ReservedStockFilterDto
        {
            CompanyId = companyId,
            WarehouseId = parentWhId,
            FromDate = now.AddDays(-1),
            ToDate = now.AddDays(1),
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].WarehouseId.ShouldBe(childWhId);
        report.Rows[0].ReservedQty.ShouldBe(7m);
    }

    [Fact]
    public async Task SerialAndBatchSummary_ExpandsParentWarehouse()
    {
        var companyId = Guid.NewGuid();
        var parentWhId = Guid.NewGuid();
        var childWhId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var voucherId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 9, 12);

        var parentWh = new Warehouse(parentWhId, companyId, "All WH") { IsGroup = true, IsActive = true };
        var childWh = new Warehouse(childWhId, companyId, "QA Store") { ParentWarehouseId = parentWhId, IsGroup = false, IsActive = true };
        var item = new Item(itemId, companyId, "SB-100", "Chipset", ItemType.Goods);
        var bundle = new SerialAndBatchBundle(
            Guid.NewGuid(), companyId, itemId, childWhId,
            BundleTransactionType.Inward, "StockEntry", voucherId, postingDate);
        bundle.AddEntry(new SerialAndBatchEntry(Guid.NewGuid(), bundle.Id, 1m, 50m, serialNo: "SN-100-A"));

        var bundleRepo = Substitute.For<IRepository<SerialAndBatchBundle, Guid>>();
        bundleRepo.WithDetailsAsync(Arg.Any<Expression<Func<SerialAndBatchBundle, object>>[]>())
            .Returns(Task.FromResult(new[] { bundle }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetListAsync(Arg.Any<Expression<Func<Item, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Item> { item }));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentWh, childWh }.AsQueryable()));
        whRepo.GetListAsync(Arg.Any<Expression<Func<Warehouse, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Warehouse> { childWh }));
        var batchRepo = Substitute.For<IRepository<Batch, Guid>>();
        var seRepo = Substitute.For<IRepository<StockEntry, Guid>>();
        seRepo.GetListAsync(Arg.Any<Expression<Func<StockEntry, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<StockEntry>()));
        var prRepo = Substitute.For<IRepository<PurchaseReceipt, Guid>>();
        var dnRepo = Substitute.For<IRepository<DeliveryNote, Guid>>();
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        var srRepo = Substitute.For<IRepository<StockReconciliation, Guid>>();

        var svc = new SerialAndBatchSummaryAppService(
            bundleRepo, itemRepo, whRepo, batchRepo, seRepo, prRepo, dnRepo, siRepo, piRepo, srRepo);

        var report = await svc.GetReportAsync(new SerialAndBatchSummaryFilterDto
        {
            CompanyId = companyId,
            WarehouseId = parentWhId,
            FromDate = new DateTime(2026, 9, 1),
            ToDate = new DateTime(2026, 9, 30),
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].WarehouseName.ShouldBe("QA Store");
        report.Rows[0].SerialNo.ShouldBe("SN-100-A");
    }

    [Fact]
    public async Task SerialNoWarrantyExpiry_ExpandsParentWarehouse()
    {
        var companyId = Guid.NewGuid();
        var parentWhId = Guid.NewGuid();
        var childWhId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var parentWh = new Warehouse(parentWhId, companyId, "All WH") { IsGroup = true, IsActive = true };
        var childWh = new Warehouse(childWhId, companyId, "Service Hub") { ParentWarehouseId = parentWhId, IsGroup = false, IsActive = true };
        var item = new Item(itemId, companyId, "SNW-100", "Scanner", ItemType.Goods);
        var sn = new SerialNo(Guid.NewGuid(), itemId, "SCAN-100-01", companyId, childWhId)
        {
            WarrantyExpiryDate = DateTime.UtcNow.Date.AddDays(15),
        };

        var snRepo = Substitute.For<IRepository<SerialNo, Guid>>();
        snRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { sn }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetListAsync(Arg.Any<Expression<Func<Item, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Item> { item }));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentWh, childWh }.AsQueryable()));
        whRepo.GetListAsync(Arg.Any<Expression<Func<Warehouse, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Warehouse> { childWh }));
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();

        var svc = new SerialNoWarrantyExpiryAppService(snRepo, itemRepo, whRepo, custRepo);

        var report = await svc.GetReportAsync(new SerialNoWarrantyExpiryFilterDto
        {
            CompanyId = companyId,
            WarehouseId = parentWhId,
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].SerialNumber.ShouldBe("SCAN-100-01");
        report.Rows[0].WarehouseName.ShouldBe("Service Hub");
    }

    [Fact]
    public async Task StockLedgerEntriesOfCancelledVouchers_ExpandsParentWarehouse()
    {
        var companyId = Guid.NewGuid();
        var parentWhId = Guid.NewGuid();
        var childWhId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var seId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 9, 10);

        var parentWh = new Warehouse(parentWhId, companyId, "All WH") { IsGroup = true, IsActive = true };
        var childWh = new Warehouse(childWhId, companyId, "Audit WH") { ParentWarehouseId = parentWhId, IsGroup = false, IsActive = true };
        var item = new Item(itemId, companyId, "CAN-100", "Fuse", ItemType.Goods);

        var se = new StockEntry(seId, companyId, StockEntryType.MaterialReceipt, postingDate) { EntryNumber = "SE-CAN-100" };
        se.AddItem(itemId, 5m, targetWarehouseId: childWhId, valuationRate: 10m);
        se.Submit();
        se.Post();
        se.Cancel();

        var sle = new StockLedgerEntry(Guid.NewGuid(), companyId, itemId, childWhId, postingDate, 5m, 10m, 5m, 50m)
        {
            VoucherType = "StockEntry",
            VoucherId = seId,
        };

        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { sle }.AsQueryable()));
        var seRepo = Substitute.For<IRepository<StockEntry, Guid>>();
        seRepo.GetListAsync(Arg.Any<Expression<Func<StockEntry, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<StockEntry> { se }));
        var prRepo = Substitute.For<IRepository<PurchaseReceipt, Guid>>();
        var dnRepo = Substitute.For<IRepository<DeliveryNote, Guid>>();
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        var srRepo = Substitute.For<IRepository<StockReconciliation, Guid>>();
        var bundleRepo = Substitute.For<IRepository<SerialAndBatchBundle, Guid>>();
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetListAsync(Arg.Any<Expression<Func<Item, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Item> { item }));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentWh, childWh }.AsQueryable()));
        whRepo.GetListAsync(Arg.Any<Expression<Func<Warehouse, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Warehouse> { childWh }));
        var repostSvc = Substitute.For<IRepostItemValuationAppService>();

        var svc = new StockLedgerEntriesOfCancelledVouchersAppService(
            sleRepo, seRepo, prRepo, dnRepo, siRepo, piRepo, srRepo, bundleRepo, itemRepo, whRepo, repostSvc);

        var report = await svc.GetReportAsync(new StockLedgerEntriesOfCancelledVouchersFilterDto
        {
            CompanyId = companyId,
            WarehouseId = parentWhId,
            FromDate = new DateTime(2026, 9, 1),
            ToDate = new DateTime(2026, 9, 30),
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].WarehouseName.ShouldBe("Audit WH");
        report.Rows[0].VoucherNo.ShouldBe("SE-CAN-100");
    }
}
