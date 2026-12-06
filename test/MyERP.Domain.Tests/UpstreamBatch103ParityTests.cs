using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing;
using MyERP.Manufacturing.Entities;
using MyERP.Manufacturing.Services;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Authorization;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.ObjectMapping;
using Volo.Abp.Users;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch103ParityTests
{
    [Fact]
    public void WorkOrderProductionService_AdjustJobCardSecondaryItems_OverproductionSkippedAndProrated_PR71005()
    {
        var service = new WorkOrderProductionService(Substitute.For<IRepository<WorkOrder, Guid>>());
        var itemId = Guid.NewGuid();
        var bomSecId = Guid.NewGuid();
        var items = new List<JobCardSecondaryItemSummary>
        {
            new(itemId, "Scrap Metal", "Scrap", StockQty: 10m, StockUom: "Nos", SecondaryItemType.Scrap, bomSecId),
        };

        // 1) Overproduction past Job Card completed qty (pendingJobCardQty <= 0) => skip all secondary items
        var emptyWhenOverproduced = service.AdjustJobCardSecondaryItemsForProduction(
            items, fgCompletedQty: 5m, pendingJobCardQty: 0m);
        emptyWhenOverproduced.ShouldBeEmpty();

        // 2) Partial overproduction (fgCompletedQty=8 > pendingJobCardQty=5) caps prorating at pendingJobCardQty (5/5 = 100%)
        //    minus already used (4) => 6 remaining, NOT 6 * 8/5 = 9.6
        var used = new Dictionary<(Guid, SecondaryItemType, Guid?), decimal>
        {
            [(itemId, SecondaryItemType.Scrap, bomSecId)] = 4m,
        };
        var capped = service.AdjustJobCardSecondaryItemsForProduction(
            items, fgCompletedQty: 8m, pendingJobCardQty: 5m, usedSecondaryItems: used);
        capped.Count.ShouldBe(1);
        capped[0].StockQty.ShouldBe(6m);

        // 3) Whole-number UOM applies Math.Ceiling after 9dp noise rounding, then rounds to precision
        var fractional = new List<JobCardSecondaryItemSummary>
        {
            new(itemId, "Scrap Piece", "Scrap", StockQty: 7m, StockUom: "Nos", SecondaryItemType.Scrap, bomSecId),
        };
        var wholeUoms = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Nos" };
        var ceiled = service.AdjustJobCardSecondaryItemsForProduction(
            fractional, fgCompletedQty: 1m, pendingJobCardQty: 3m, wholeNumberUoms: wholeUoms);
        ceiled.Count.ShouldBe(1);
        ceiled[0].StockQty.ShouldBe(3m); // 7 * 1/3 = 2.3333... -> ceil = 3
    }

    [Fact]
    public async Task BatchAppService_GetAvailableBatches_PosReservationCountsStockUomAndGroupWarehouse_PR70644()
    {
        var companyId = Guid.NewGuid();
        var parentWhId = Guid.NewGuid();
        var childWhId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var batchId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        var parentWh = new Warehouse(parentWhId, companyId, "All Warehouses") { IsGroup = true };
        var childWh = new Warehouse(childWhId, companyId, "Store-A") { ParentWarehouseId = parentWhId };

        var batch = new Batch(batchId, itemId, "BATCH-POS-UOM");
        var item = new Item(itemId, companyId, "ITEM-BOX", "Boxed Item", ItemType.Goods);

        var sle = new StockLedgerEntry(
            Guid.NewGuid(), companyId, itemId, childWhId,
            DateTime.UtcNow.Date.AddDays(-1), TimeSpan.Zero,
            50m, 10m, 50m, 500m,
            "StockEntry", Guid.NewGuid())
        {
            BatchId = batchId,
        };

        // Direct non-bundled POS invoice selling 2 Boxes with ConversionFactor = 10 => 20 Stock Qty reserved
        var posInv = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "POS-001", DateTime.UtcNow.Date)
        {
            IsPos = true,
            UpdateStock = false,
            WarehouseId = childWhId,
        };
        posInv.AddItem(itemId, "Boxed Item", quantity: 2m, unitPrice: 100m, taxAmount: 0m);
        var posItem = posInv.Items.First();
        posItem.BatchId = batchId;
        posItem.Uom = "Box";
        posItem.StockUom = "Nos";
        posItem.ConversionFactor = 10m;
        posInv.Submit();

        var batchRepo = Substitute.For<IRepository<Batch, Guid>>();
        batchRepo.GetQueryableAsync().Returns(new[] { batch }.AsQueryable());

        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(new[] { sle }.AsQueryable());

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(new[] { parentWh, childWh }.AsQueryable());

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(new[] { item }.AsQueryable());

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(new[] { posInv }.AsQueryable());

        var sreRepo = Substitute.For<IRepository<StockReservationEntry, Guid>>();
        sreRepo.GetQueryableAsync().Returns(Array.Empty<StockReservationEntry>().AsQueryable());

        var bundleRepo = Substitute.For<IRepository<SerialAndBatchBundle, Guid>>();
        bundleRepo.GetQueryableAsync().Returns(Array.Empty<SerialAndBatchBundle>().AsQueryable());

        var seAppService = Substitute.For<IStockEntryAppService>();

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<Item, Guid>>().Returns(itemRepo);
        lazy.LazyGetService<IRepository<StockReservationEntry, Guid>>().Returns(sreRepo);
        lazy.LazyGetService<IRepository<SalesInvoice, Guid>>().Returns(siRepo);
        lazy.LazyGetService<IRepository<SerialAndBatchBundle, Guid>>().Returns(bundleRepo);

        var service = new BatchAppService(batchRepo, sleRepo, whRepo, seAppService, bundleRepo)
        {
            LazyServiceProvider = lazy,
        };

        // Query using PARENT group warehouse — child warehouse POS reservation must be deducted in stock UOM (20, not 2)
        var result = await service.GetAvailableBatchesAsync(new GetAvailableBatchesDto
        {
            CompanyId = companyId,
            WarehouseId = parentWhId,
            ItemId = itemId,
        });

        result.Count.ShouldBe(1);
        result[0].BalanceQuantity.ShouldBe(50m);
        result[0].ReservedQuantity.ShouldBe(20m);
        result[0].AvailableQuantity.ShouldBe(30m);
    }

    [Fact]
    public async Task PurchaseRegister_ItemWise_EmptyItemIdReturnsBlankItemCode_PR71054()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var issueDate = new DateTime(2026, 12, 1);

        var pi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PINV-BLANK-1", issueDate);
        pi.AddItem(Guid.NewGuid(), "Freight Misc", 1m, 50m, 0m);
        pi.Submit();
        pi.Post();
        pi.Items.First().ItemId = Guid.Empty;

        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.WithDetailsAsync(Arg.Any<Expression<Func<PurchaseInvoice, object>>[]>())
            .Returns(new[] { pi }.AsQueryable());

        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.GetQueryableAsync().Returns(Array.Empty<PaymentEntry>().AsQueryable());

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Array.Empty<Item>().AsQueryable());

        var service = new PurchaseRegisterAppService(piRepo, peRepo, itemRepository: itemRepo);

        var report = await service.GetItemWiseReportAsync(new ItemWiseRegisterFilterDto
        {
            CompanyId = companyId,
            FromDate = issueDate.AddDays(-1),
            ToDate = issueDate.AddDays(1),
        });

        report.Items.Count.ShouldBe(1);
        report.Items[0].ItemCode.ShouldBe(string.Empty);
        report.Items[0].ItemName.ShouldBe("Freight Misc");
    }

    [Fact]
    public async Task BankClearance_SetClearanceDate_RecordsActivityAuditLog_PR66579()
    {
        var companyId = Guid.NewGuid();
        var peId = Guid.NewGuid();
        var pe = new PaymentEntry(
            peId, companyId, PaymentType.Pay, new DateTime(2026, 12, 1),
            250m, Guid.NewGuid(), Guid.NewGuid())
        {
            PaymentNumber = "PE-2026-001",
        };
        pe.Submit();
        pe.Post();

        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.GetAsync(peId).Returns(pe);
        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        var jeLineRepo = Substitute.For<IRepository<JournalEntryLine, Guid>>();
        var btRepo = Substitute.For<IRepository<BankTransaction, Guid>>();
        btRepo.GetQueryableAsync().Returns(Array.Empty<BankTransaction>().AsQueryable());

        var activityLogs = new List<DocumentActivityLog>();
        var activityRepo = Substitute.For<IRepository<DocumentActivityLog, Guid>>();
        activityRepo.InsertAsync(Arg.Do<DocumentActivityLog>(l => activityLogs.Add(l)))
            .Returns(ci => ci.Arg<DocumentActivityLog>());

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var currentUser = Substitute.For<ICurrentUser>();
        currentUser.Id.Returns((Guid?)null);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<DocumentActivityLog, Guid>>().Returns(activityRepo);
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentUser>().Returns(currentUser);

        var service = new BankClearanceAppService(
            peRepo, jeRepo, jeLineRepo, bankTransactionRepository: btRepo)
        {
            LazyServiceProvider = lazy,
        };

        var clearanceDate = new DateTime(2026, 12, 5);
        var result = await service.SetClearanceDateAsync(new SetClearanceDateDto
        {
            ClearanceDate = clearanceDate,
            Entries = new List<BankClearanceDocRefDto>
            {
                new() { DocumentType = "PaymentEntry", DocumentId = peId },
            },
        });

        result.UpdatedCount.ShouldBe(1);
        pe.ClearanceDate.ShouldBe(clearanceDate);
        activityLogs.Count.ShouldBe(1);
        activityLogs[0].DocumentType.ShouldBe("PaymentEntry");
        activityLogs[0].DocumentId.ShouldBe(peId);
        activityLogs[0].ActivityType.ShouldBe("ClearanceDateUpdated");
        activityLogs[0].PreviousStatus.ShouldBe("(none)");
        activityLogs[0].NewStatus.ShouldBe("2026-12-05");
    }

    [Fact]
    public async Task BankReconciliation_ReconcileAndUnreconcile_RecordsClearanceAuditLog_PR66579()
    {
        var companyId = Guid.NewGuid();
        var bankAccountId = Guid.NewGuid();
        var txId = Guid.NewGuid();
        var peId = Guid.NewGuid();
        var txDate = new DateTime(2026, 12, 4);

        var tx = new BankTransaction(txId, companyId, bankAccountId, txDate, "Wire payment", -500m)
        {
            ReferenceNumber = "BT-001",
        };
        var pe = new PaymentEntry(
            peId, companyId, PaymentType.Pay, new DateTime(2026, 12, 2),
            500m, bankAccountId, Guid.NewGuid())
        {
            PaymentNumber = "PE-2026-009",
        };
        pe.Submit();
        pe.Post();

        var txRepo = Substitute.For<IRepository<BankTransaction, Guid>>();
        txRepo.GetAsync(txId).Returns(tx);
        txRepo.GetQueryableAsync().Returns(new[] { tx }.AsQueryable());

        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.GetAsync(peId).Returns(pe);
        peRepo.FindAsync(peId).Returns(pe);

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        var baRepo = Substitute.For<IRepository<BankAccount, Guid>>();

        var activityLogs = new List<DocumentActivityLog>();
        var activityRepo = Substitute.For<IRepository<DocumentActivityLog, Guid>>();
        activityRepo.InsertAsync(Arg.Do<DocumentActivityLog>(l => activityLogs.Add(l)))
            .Returns(ci => ci.Arg<DocumentActivityLog>());

        var authService = Substitute.For<IAbpAuthorizationService>();
        authService.CurrentPrincipal.Returns(new ClaimsPrincipal());
        authService.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(AuthorizationResult.Success());

        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<BankTransaction, BankTransactionDto>(Arg.Any<BankTransaction>())
            .Returns(ci => new BankTransactionDto { Id = ci.Arg<BankTransaction>().Id });

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var currentUser = Substitute.For<ICurrentUser>();
        currentUser.Id.Returns((Guid?)null);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<DocumentActivityLog, Guid>>().Returns(activityRepo);
        lazy.LazyGetRequiredService<IAuthorizationService>().Returns(authService);
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentUser>().Returns(currentUser);
        lazy.LazyGetService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);

        var service = new BankReconciliationAppService(
            txRepo, peRepo, jeRepo, baRepo,
            new BankAutoMatchService(txRepo, peRepo, jeRepo, Substitute.For<IRepository<JournalEntryLine, Guid>>(), baRepo),
            new BankInternalTransferService(txRepo))
        {
            LazyServiceProvider = lazy,
        };

        await service.ReconcileAsync(new ReconcileBankTransactionDto { TransactionId = txId, PaymentEntryId = peId });
        pe.ClearanceDate.ShouldBe(txDate);
        activityLogs.Count.ShouldBe(1);
        activityLogs[0].PreviousStatus.ShouldBe("(none)");
        activityLogs[0].NewStatus.ShouldBe("2026-12-04");

        await service.UnreconcileAsync(txId);
        pe.ClearanceDate.ShouldBeNull();
        activityLogs.Count.ShouldBe(2);
        activityLogs[1].PreviousStatus.ShouldBe("2026-12-04");
        activityLogs[1].NewStatus.ShouldBe("(none)");
    }

    [Fact]
    public async Task ProductionPlanningReport_WorkOrders_NullPlannedStartDateSortsFirst_PR71052()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var bomId = Guid.NewGuid();
        var whId = Guid.NewGuid();

        var item = new Item(itemId, companyId, "FG-01", "Finished Good", ItemType.Goods);
        var wh = new Warehouse(whId, companyId, "FG Store");

        var datedWo = new WorkOrder(Guid.NewGuid(), companyId, "WO-DATED", itemId, bomId, 10m)
        {
            FgWarehouseId = whId,
        };
        datedWo.SetPlannedDates(new DateTime(2026, 12, 10), new DateTime(2026, 12, 12));
        datedWo.Submit();

        var undatedWo = new WorkOrder(Guid.NewGuid(), companyId, "WO-UNDATED", itemId, bomId, 5m)
        {
            FgWarehouseId = whId,
        };
        undatedWo.Submit();

        var woRepo = Substitute.For<IRepository<WorkOrder, Guid>>();
        woRepo.WithDetailsAsync(Arg.Any<Expression<Func<WorkOrder, object>>[]>())
            .Returns(new[] { datedWo, undatedWo }.AsQueryable());

        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        var mrRepo = Substitute.For<IRepository<MaterialRequest, Guid>>();
        var bomRepo = Substitute.For<IRepository<BillOfMaterials, Guid>>();
        var poRepo = Substitute.For<IRepository<PurchaseOrder, Guid>>();
        poRepo.WithDetailsAsync(Arg.Any<Expression<Func<PurchaseOrder, object>>[]>())
            .Returns(Array.Empty<PurchaseOrder>().AsQueryable());
        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetListAsync().Returns(new List<Bin>());
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetListAsync().Returns(new List<Item> { item });
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetListAsync().Returns(new List<Warehouse> { wh });

        var service = new ProductionPlanningReportAppService(
            woRepo, soRepo, mrRepo, bomRepo, poRepo, binRepo, itemRepo, whRepo);

        var report = await service.GetReportAsync(new ProductionPlanningReportFilterDto
        {
            CompanyId = companyId,
            BasedOn = "WorkOrder",
        });

        report.Rows.Count.ShouldBe(2);
        report.Rows[0].OrderNo.ShouldBe("WO-UNDATED");
        report.Rows[1].OrderNo.ShouldBe("WO-DATED");
    }
}
