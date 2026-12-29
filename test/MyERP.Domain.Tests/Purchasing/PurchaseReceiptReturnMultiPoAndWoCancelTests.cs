using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing;
using MyERP.Manufacturing.DomainServices;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.DomainServices;
using MyERP.Purchasing.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Caching;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.ObjectMapping;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP.Domain.Tests.Purchasing;

/// <summary>
/// Regression tests for:
/// - PurchaseReceiptManager.ValidateAgainstPurchaseOrderAsync applying Company.OverDeliveryReceiptAllowance.
/// - StockEntryAppService.CancelAsync allowing cancellation of Manufacture entries on Completed Work Orders
///   while still blocking MaterialConsumptionForManufacture on Completed Work Orders.
/// </summary>
public class PurchaseReceiptReturnMultiPoAndWoCancelTests
{
    [Fact]
    public async Task ValidateAgainstPurchaseOrderAsync_HonorsOverDeliveryReceiptAllowance()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var orderDate = new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc);

        var po = new PurchaseOrder(Guid.NewGuid(), companyId, supplierId, "PO-001", orderDate);
        po.AddItem(itemId, "Steel Rod", 100m, 10m, 0m);
        po.Submit();
        var poItem = po.Items.Single();

        var poRepo = Substitute.For<IRepository<PurchaseOrder, Guid>>();
        poRepo.GetAsync(po.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(po);
        poRepo.GetQueryableAsync().Returns(Task.FromResult(new List<PurchaseOrder> { po }.AsQueryable()));

        var manager = new PurchaseReceiptManager(
            poRepo,
            Substitute.For<IRepository<PurchaseReceipt, Guid>>());

        // 105 against ordered 100 fails at 0% allowance, passes at 10% allowance, fails at 111
        var pr105 = new PurchaseReceipt(Guid.NewGuid(), companyId, supplierId, Guid.NewGuid(), "PR-105", orderDate)
        {
            PurchaseOrderId = po.Id,
        };
        pr105.AddItem(itemId, "Steel Rod", 105m, 10m, 0m, purchaseOrderItemId: poItem.Id);

        await Should.ThrowAsync<BusinessException>(() => manager.ValidateAgainstPurchaseOrderAsync(pr105, overDeliveryReceiptAllowance: 0m));
        await manager.ValidateAgainstPurchaseOrderAsync(pr105, overDeliveryReceiptAllowance: 10m);

        var pr111 = new PurchaseReceipt(Guid.NewGuid(), companyId, supplierId, Guid.NewGuid(), "PR-111", orderDate)
        {
            PurchaseOrderId = po.Id,
        };
        pr111.AddItem(itemId, "Steel Rod", 111m, 10m, 0m, purchaseOrderItemId: poItem.Id);
        await Should.ThrowAsync<BusinessException>(() => manager.ValidateAgainstPurchaseOrderAsync(pr111, overDeliveryReceiptAllowance: 10m));
    }

    [Fact]
    public async Task StockEntryCancel_AllowsManufactureOnCompletedWo_BlocksMaterialConsumptionOnCompletedWo()
    {
        var companyId = Guid.NewGuid();
        var woId = Guid.NewGuid();
        var fgItemId = Guid.NewGuid();
        var fgWhId = Guid.NewGuid();
        var rmWhId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 7, 5, 0, 0, 0, DateTimeKind.Utc);

        var company = new Company(companyId, "Mfg Co") { EnablePerpetualInventory = false };
        var fy = new FiscalYear(Guid.NewGuid(), companyId, "FY2026",
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc));

        var wo = new WorkOrder(woId, companyId, "WO-001", fgItemId, Guid.NewGuid(), 10m);
        wo.Submit();
        wo.Start();
        wo.RecordProduction(10m);
        wo.Status.ShouldBe(WorkOrderStatus.Completed);

        var consumptionSe = new StockEntry(Guid.NewGuid(), companyId, StockEntryType.MaterialConsumptionForManufacture, postingDate)
        {
            WorkOrderId = woId,
        };
        consumptionSe.AddItem(Guid.NewGuid(), 10m, sourceWarehouseId: rmWhId, targetWarehouseId: null, valuationRate: 5m);
        consumptionSe.Submit();
        consumptionSe.Post();

        var woRepo = Substitute.For<IRepository<WorkOrder, Guid>>();
        woRepo.FindAsync(woId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(wo);
        woRepo.GetQueryableAsync().Returns(Task.FromResult(new List<WorkOrder> { wo }.AsQueryable()));

        var seRepo = Substitute.For<IRepository<StockEntry, Guid>>();
        seRepo.GetAsync(consumptionSe.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(consumptionSe);

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new List<FiscalYear> { fy }.AsQueryable()));

        var periodRepo = Substitute.For<IRepository<AccountingPeriod, Guid>>();
        periodRepo.GetQueryableAsync().Returns(Task.FromResult(new List<AccountingPeriod>().AsQueryable()));

        var settingsCache = Substitute.For<IDistributedCache<CompanySettingsCacheItem>>();
        settingsCache.GetOrAddAsync(
                Arg.Any<string>(),
                Arg.Any<Func<Task<CompanySettingsCacheItem>>>(),
                Arg.Any<Func<Microsoft.Extensions.Caching.Distributed.DistributedCacheEntryOptions>?>(),
                Arg.Any<bool?>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(async ci => (CompanySettingsCacheItem?)await ci.ArgAt<Func<Task<CompanySettingsCacheItem>>>(1)());

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.GetQueryableAsync().Returns(Task.FromResult(new List<JournalEntry>().AsQueryable()));
        jeRepo.WithDetailsAsync(Arg.Any<Expression<Func<JournalEntry, object>>[]>())
            .Returns(Task.FromResult(new List<JournalEntry>().AsQueryable()));

        var orchestrator = new DocumentPostingOrchestrator(
            null!, null!, null!, null!,
            new CompanySettingsCache(companyRepo, settingsCache),
            jeRepo,
            Substitute.For<IRepository<PaymentLedgerEntry, Guid>>(),
            periodRepo, fyRepo, companyRepo,
            Substitute.For<IRepository<StockLedgerEntry, Guid>>(),
            seRepo, null!, Substitute.For<IGuidGenerator>());

        var repostRepo = Substitute.For<IRepository<RepostItemValuation, Guid>>();
        repostRepo.GetQueryableAsync().Returns(Task.FromResult(new List<RepostItemValuation>().AsQueryable()));
        var repostGuard = new StockRepostGuardService(repostRepo);

        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(Task.FromResult(new List<StockLedgerEntry>().AsQueryable()));
        sleRepo.GetListAsync(Arg.Any<Expression<Func<StockLedgerEntry, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<StockLedgerEntry>()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(Task.FromResult(new List<Bin>().AsQueryable()));
        var binService = new BinService(binRepo);
        var settingProvider = Substitute.For<ISettingProvider>();
        var valService = new StockValuationService(sleRepo, itemRepo, settingProvider);
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var warehouseRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        var stockPosting = new StockPostingService(sleRepo, companyRepo, itemRepo, warehouseRepo, binService, valService);

        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<StockEntry, StockEntryDto>(Arg.Any<StockEntry>()).Returns(new StockEntryDto());

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        var woManager = new WorkOrderManager(
            itemRepo,
            Substitute.For<IRepository<BillOfMaterials, Guid>>(),
            Substitute.For<IRepository<ManufacturingSettings, Guid>>());
        lazy.LazyGetRequiredService<WorkOrderManager>().Returns(woManager);
        lazy.LazyGetRequiredService<BinService>().Returns(binService);
        lazy.LazyGetRequiredService<DocumentPostingOrchestrator>().Returns(orchestrator);
        lazy.LazyGetRequiredService<StockRepostGuardService>().Returns(repostGuard);
        lazy.LazyGetRequiredService<IRepository<WorkOrder, Guid>>().Returns(woRepo);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetRequiredService<Volo.Abp.Users.ICurrentUser>().Returns(Substitute.For<Volo.Abp.Users.ICurrentUser>());
        lazy.LazyGetRequiredService<Volo.Abp.MultiTenancy.ICurrentTenant>().Returns(Substitute.For<Volo.Abp.MultiTenancy.ICurrentTenant>());

        stockPosting.LazyServiceProvider = lazy;
        valService.LazyServiceProvider = lazy;
        binService.LazyServiceProvider = lazy;

        var appService = new StockEntryAppService(
            seRepo,
            Substitute.For<IRepository<DocumentActivityLog, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            stockPosting,
            Substitute.For<ISettingProvider>())
        {
            LazyServiceProvider = lazy,
        };

        // MaterialConsumptionForManufacture against a Completed Work Order MUST still be blocked
        var ex = await Should.ThrowAsync<BusinessException>(() => appService.CancelAsync(consumptionSe.Id));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);
        ex.Data["detail"]!.ToString()!.ShouldContain("Work Order is Completed");

        // Manufacture entry against a Completed Work Order MUST NOT be blocked and rolls WO back to InProcess
        var mfgSe = new StockEntry(Guid.NewGuid(), companyId, StockEntryType.Manufacture, postingDate)
        {
            WorkOrderId = woId,
        };
        mfgSe.AddItem(fgItemId, 10m, sourceWarehouseId: null, targetWarehouseId: fgWhId, valuationRate: 20m);
        mfgSe.Submit();
        mfgSe.Post();
        seRepo.GetAsync(mfgSe.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(mfgSe);

        await appService.CancelAsync(mfgSe.Id);

        mfgSe.Status.ShouldBe(DocumentStatus.Cancelled);
        wo.Status.ShouldBe(WorkOrderStatus.InProcess);
        wo.ProducedQuantity.ShouldBe(0m);
    }

    [Fact]
    public async Task PurchaseReceiptCancelReturn_HandlesDuplicateItems_RejectedReturnWarehouse_AndMultiPoFulfillment()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var acceptedWhId = Guid.NewGuid();
        var rejectedWhId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 7, 10, 0, 0, 0, DateTimeKind.Utc);

        var company = new Company(companyId, "Buy Co") { EnablePerpetualInventory = false };
        var fy = new FiscalYear(Guid.NewGuid(), companyId, "FY2026",
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc));

        // Two POs with the SAME itemId (tests multi-PO fulfillment AND duplicate ItemId lookup on original PR)
        var po1 = new PurchaseOrder(Guid.NewGuid(), companyId, supplierId, "PO-1", postingDate);
        po1.AddItem(itemId, "Bolt", 10m, 5m, 0m);
        po1.Submit();
        var poItem1 = po1.Items.Single();
        poItem1.ReceivedQty = 6m; // 10 originally received - 4 returned on submitted PR return

        var po2 = new PurchaseOrder(Guid.NewGuid(), companyId, supplierId, "PO-2", postingDate);
        po2.AddItem(itemId, "Bolt", 8m, 5m, 0m);
        po2.Submit();
        var poItem2 = po2.Items.Single();
        poItem2.ReceivedQty = 8m;

        var originalPr = new PurchaseReceipt(Guid.NewGuid(), companyId, supplierId, acceptedWhId, "PR-ORIG", postingDate)
        {
            PurchaseOrderId = po1.Id,
        };
        originalPr.AddItem(itemId, "Bolt", 10m, 5m, 0m, purchaseOrderItemId: poItem1.Id);
        originalPr.Items.Last().WarehouseId = acceptedWhId;
        originalPr.AddItem(itemId, "Bolt", 8m, 5m, 0m, purchaseOrderItemId: poItem2.Id);
        originalPr.Items.Last().WarehouseId = acceptedWhId;
        originalPr.Items.Last().RejectedQty = 3m;
        originalPr.Items.Last().ReceivedQty = 11m;
        originalPr.Items.Last().RejectedWarehouseId = rejectedWhId;
        originalPr.Submit();

        // Return PR containing:
        // - Line 1: accepted return of -4 against poItem1
        // - Line 2: rejected-warehouse return of -2 against poItem2 (ReturnQtyFromRejectedWarehouse = true)
        var returnPr = new PurchaseReceipt(Guid.NewGuid(), companyId, supplierId, acceptedWhId, "PR-RET", postingDate)
        {
            IsReturn = true,
            ReturnAgainstId = originalPr.Id,
            PurchaseOrderId = po1.Id,
        };
        returnPr.AddItem(itemId, "Bolt", -4m, 5m, 0m, purchaseOrderItemId: poItem1.Id);
        returnPr.AddItem(itemId, "Bolt", -2m, 5m, 0m, purchaseOrderItemId: poItem2.Id);
        returnPr.Items.Last().ReturnQtyFromRejectedWarehouse = true;
        returnPr.Submit();

        var prRepo = Substitute.For<IRepository<PurchaseReceipt, Guid>>();
        prRepo.GetAsync(returnPr.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(returnPr);
        prRepo.FindAsync(originalPr.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(originalPr);

        var poRepo = Substitute.For<IRepository<PurchaseOrder, Guid>>();
        poRepo.GetAsync(po1.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(po1);
        poRepo.GetAsync(po2.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(po2);
        poRepo.GetQueryableAsync().Returns(Task.FromResult(new List<PurchaseOrder> { po1, po2 }.AsQueryable()));

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new List<FiscalYear> { fy }.AsQueryable()));
        var periodRepo = Substitute.For<IRepository<AccountingPeriod, Guid>>();
        periodRepo.GetQueryableAsync().Returns(Task.FromResult(new List<AccountingPeriod>().AsQueryable()));

        var settingsCache = Substitute.For<IDistributedCache<CompanySettingsCacheItem>>();
        settingsCache.GetOrAddAsync(
                Arg.Any<string>(),
                Arg.Any<Func<Task<CompanySettingsCacheItem>>>(),
                Arg.Any<Func<Microsoft.Extensions.Caching.Distributed.DistributedCacheEntryOptions>?>(),
                Arg.Any<bool?>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(async ci => (CompanySettingsCacheItem?)await ci.ArgAt<Func<Task<CompanySettingsCacheItem>>>(1)());

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.GetQueryableAsync().Returns(Task.FromResult(new List<JournalEntry>().AsQueryable()));
        jeRepo.WithDetailsAsync(Arg.Any<Expression<Func<JournalEntry, object>>[]>())
            .Returns(Task.FromResult(new List<JournalEntry>().AsQueryable()));

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());

        var orchestrator = new DocumentPostingOrchestrator(
            null!, null!, null!, null!,
            new CompanySettingsCache(companyRepo, settingsCache),
            jeRepo,
            Substitute.For<IRepository<PaymentLedgerEntry, Guid>>(),
            periodRepo, fyRepo, companyRepo,
            Substitute.For<IRepository<StockLedgerEntry, Guid>>(),
            Substitute.For<IRepository<StockEntry, Guid>>(),
            null!, guidGen);

        var insertedSles = new List<StockLedgerEntry>();
        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(Task.FromResult(insertedSles.AsQueryable()));
        sleRepo.InsertAsync(Arg.Do<StockLedgerEntry>(e => insertedSles.Add(e)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<StockLedgerEntry>()));

        var item = new Item(itemId, companyId, "BOLT-1", "Bolt", ItemType.Goods) { MaintainStock = true };
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.FindAsync(itemId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(item);
        itemRepo.GetAsync(itemId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(item);

        var bins = new List<Bin>();
        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(_ => Task.FromResult(bins.AsQueryable()));
        binRepo.InsertAsync(Arg.Do<Bin>(b => bins.Add(b)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<Bin>()));

        var settingProvider = Substitute.For<ISettingProvider>();
        var binService = new BinService(binRepo);
        var valService = new StockValuationService(sleRepo, itemRepo, settingProvider);

        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetQueryableAsync().Returns(Task.FromResult(new List<PurchaseInvoice>().AsQueryable()));
        var repostRepo = Substitute.For<IRepository<RepostItemValuation, Guid>>();
        repostRepo.GetQueryableAsync().Returns(Task.FromResult(new List<RepostItemValuation>().AsQueryable()));
        var repostGuard = new StockRepostGuardService(repostRepo);

        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<PurchaseReceipt, PurchaseReceiptDto>(Arg.Any<PurchaseReceipt>()).Returns(new PurchaseReceiptDto());

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<StockRepostGuardService>().Returns(repostGuard);
        lazy.LazyGetRequiredService<IRepository<PurchaseInvoice, Guid>>().Returns(piRepo);
        lazy.LazyGetRequiredService<IRepository<Item, Guid>>().Returns(itemRepo);
        lazy.LazyGetRequiredService<ISettingProvider>().Returns(settingProvider);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetRequiredService<Volo.Abp.Users.ICurrentUser>().Returns(Substitute.For<Volo.Abp.Users.ICurrentUser>());
        lazy.LazyGetRequiredService<Volo.Abp.MultiTenancy.ICurrentTenant>().Returns(Substitute.For<Volo.Abp.MultiTenancy.ICurrentTenant>());

        binService.LazyServiceProvider = lazy;
        valService.LazyServiceProvider = lazy;

        var appService = new PurchaseReceiptAppService(
            prRepo,
            poRepo,
            Substitute.For<IRepository<DocumentActivityLog, Guid>>(),
            companyRepo,
            Substitute.For<IDocumentNumberGenerator>(),
            valService,
            binService,
            orchestrator,
            new QualityInspectionEnforcementService(
                Substitute.For<IRepository<QualityInspection, Guid>>(),
                itemRepo,
                settingProvider),
            new ItemTransactionValidationService(itemRepo))
        {
            LazyServiceProvider = lazy,
        };

        await appService.CancelAsync(returnPr.Id);

        returnPr.Status.ShouldBe(DocumentStatus.Cancelled);

        // Accepted return line reversed +4 into acceptedWhId at rate 5, and reversed OrderedQty by -4
        var acceptedSle = insertedSles.Single(e => e.WarehouseId == acceptedWhId);
        acceptedSle.QuantityChange.ShouldBe(4m);
        acceptedSle.ValuationRate.ShouldBe(5m);
        var acceptedBin = bins.Single(b => b.WarehouseId == acceptedWhId);
        acceptedBin.ActualQty.ShouldBe(4m);
        acceptedBin.OrderedQty.ShouldBe(-4m);

        // Rejected-warehouse return line reversed +2 into rejectedWhId at rate 0 (setting off), without touching OrderedQty
        var rejectedSle = insertedSles.Single(e => e.WarehouseId == rejectedWhId);
        rejectedSle.QuantityChange.ShouldBe(2m);
        rejectedSle.ValuationRate.ShouldBe(0m);
        var rejectedBin = bins.Single(b => b.WarehouseId == rejectedWhId);
        rejectedBin.ActualQty.ShouldBe(2m);
        rejectedBin.OrderedQty.ShouldBe(0m);

        // PO1 restored +4 (6 -> 10); PO2 unchanged at 8 (rejected return excluded from PO fulfillment)
        poItem1.ReceivedQty.ShouldBe(10m);
        poItem2.ReceivedQty.ShouldBe(8m);
    }
}
