using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing.DomainServices;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Volo.Abp.ObjectMapping;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch104ParityTests
{
    [Fact]
    public async Task StockReservationManager_WorkOrderDirectReservation_CountsUnreservedWipTransfer_PR70656()
    {
        // Pure formula check: subcontracted=2, transferred=6, reservedInWip=1 => used = 2 + (6 - 1) = 7
        StockReservationManager.CalculateWorkOrderRowUsedQty(2m, 6m, 1m).ShouldBe(7m);
        // When transferred == 0, only subcontracted qty counts
        StockReservationManager.CalculateWorkOrderRowUsedQty(3m, 0m, 5m).ShouldBe(3m);
        // When WIP reservations >= transferred, unreserved WIP transfer is 0
        StockReservationManager.CalculateWorkOrderRowUsedQty(1m, 4m, 4m).ShouldBe(1m);

        // Integration check on ReserveStockAsync:
        // WO requires 10, 6 already transferred to WIP WITHOUT reservation => only 4 left allowed to reserve
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var sourceWhId = Guid.NewGuid();
        var wipWhId = Guid.NewGuid();
        var woId = Guid.NewGuid();
        var woItemId = Guid.NewGuid();

        var wo = new WorkOrder(woId, companyId, "WO-PR70656", Guid.NewGuid(), Guid.NewGuid(), 10m)
        {
            WipWarehouseId = wipWhId,
        };
        wo.RequiredItems.Add(new WorkOrderItem(woItemId, woId, itemId, "Steel Sheet", 10m)
        {
            TransferredQuantity = 6m,
        });

        var bin = new Bin(Guid.NewGuid(), itemId, sourceWhId) { ActualQty = 50m };
        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(new[] { bin }.AsQueryable());

        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(Array.Empty<StockLedgerEntry>().AsQueryable());

        var sreRepo = Substitute.For<IRepository<StockReservationEntry, Guid>>();
        sreRepo.GetQueryableAsync().Returns(Array.Empty<StockReservationEntry>().AsQueryable());

        var woRepo = Substitute.For<IRepository<WorkOrder, Guid>>();
        woRepo.FindAsync(woId).Returns(wo);

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<WorkOrder, Guid>>().Returns(woRepo);
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);

        var manager = new StockReservationManager(sreRepo, binRepo, sleRepo)
        {
            LazyServiceProvider = lazy,
        };

        // Attempting to reserve 5 when only 4 remains (10 required - 6 unreserved WIP transfer) must fail
        var ex = await Should.ThrowAsync<BusinessException>(() =>
            manager.ReserveStockAsync(
                itemId, sourceWhId, companyId,
                qty: 5m, voucherType: "WorkOrder", voucherId: woId,
                voucherDemandQty: 10m, voucherDetailId: woItemId));

        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("allowed quantity of 4");

        // Reserving 4 succeeds
        await manager.ReserveStockAsync(
            itemId, sourceWhId, companyId,
            qty: 4m, voucherType: "WorkOrder", voucherId: woId,
            voucherDemandQty: 10m, voucherDetailId: woItemId);

        await sreRepo.Received(1).InsertAsync(Arg.Is<StockReservationEntry>(s => s.ReservedQty == 4m));
    }

    [Fact]
    public void SubcontractingManager_PairLegacySecondaryRowsToBom_BestFitSubsetAndDropsMissing_PR70708()
    {
        var scrapItemId = Guid.NewGuid();
        var bomRowSmall = Guid.NewGuid();
        var bomRowLarge = Guid.NewGuid();
        var receiptRowOnlyLarge = Guid.NewGuid();

        // BOM has 2 secondary rows for the same scrap item: qty 2 and qty 10 (per 1 FG).
        // Receipt received 1 FG and ONLY the qty-10 secondary row (qty-2 row was omitted).
        var bomRows = new List<(Guid BomRowId, Guid ItemId, decimal StockQty)>
        {
            (bomRowSmall, scrapItemId, 2m),
            (bomRowLarge, scrapItemId, 10m),
        };
        var receiptRows = new List<(Guid ReceiptRowId, Guid ItemId, decimal Qty)>
        {
            (receiptRowOnlyLarge, scrapItemId, 10m),
        };

        var pairs = SubcontractingManager.PairLegacySecondaryRowsToBom(
            fgQty: 1m, bomQuantity: 1m, receiptRows, bomRows);

        pairs.Count.ShouldBe(1);
        pairs.ContainsKey(bomRowLarge).ShouldBeTrue();
        pairs[bomRowLarge].ShouldBe(receiptRowOnlyLarge);
        pairs.ContainsKey(bomRowSmall).ShouldBeFalse();

        // FilterReturnedSecondaryRowsByOriginalReceipt drops the unreceived bomRowSmall row
        var rebuilt = new (string Label, Guid? BomSecId)[]
        {
            ("FG", null),
            ("SmallScrap", bomRowSmall),
            ("LargeScrap", bomRowLarge),
        };
        var kept = SubcontractingManager.FilterReturnedSecondaryRowsByOriginalReceipt(
            rebuilt, r => r.BomSecId, pairs);

        kept.Select(r => r.Label).ShouldBe(new[] { "FG", "LargeScrap" });
    }

    [Fact]
    public async Task BlanketOrderAppService_Create_ResolvesMissingRateFromPriceList_PR70563()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemA = Guid.NewGuid();
        var itemB = Guid.NewGuid();
        var priceListId = Guid.NewGuid();

        var boRepo = Substitute.For<IRepository<BlanketOrder, Guid>>();
        boRepo.GetQueryableAsync().Returns(Array.Empty<BlanketOrder>().AsQueryable());
        BlanketOrder? inserted = null;
        boRepo.InsertAsync(Arg.Do<BlanketOrder>(b => inserted = b))
            .Returns(ci => ci.Arg<BlanketOrder>());

        var itemList = new List<Item>
        {
            new(itemA, companyId, "ITEM-A", "Item A", ItemType.Goods),
            new(itemB, companyId, "ITEM-B", "Item B", ItemType.Goods),
        };
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(itemList.AsQueryable());
        itemRepo.GetListAsync(Arg.Any<Expression<Func<Item, bool>>>()).Returns(itemList);

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId).Returns(new Company(companyId, "Acme") { CurrencyCode = "MYR" });

        var restrictionRepo = Substitute.For<IRepository<CompanyRestrictionEntry, Guid>>();
        restrictionRepo.GetQueryableAsync().Returns(Array.Empty<CompanyRestrictionEntry>().AsQueryable());
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Array.Empty<Customer>().AsQueryable());
        var suppRepo = Substitute.For<IRepository<Supplier, Guid>>();
        suppRepo.GetQueryableAsync().Returns(Array.Empty<Supplier>().AsQueryable());
        var acctRepo = Substitute.For<IRepository<Account, Guid>>();
        acctRepo.GetQueryableAsync().Returns(Array.Empty<Account>().AsQueryable());
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Array.Empty<Warehouse>().AsQueryable());

        var priceList = new PriceList(priceListId, "Standard Selling", "MYR", isSelling: true, isBuying: false)
        {
            CompanyId = companyId,
            IsActive = true,
        };
        var priceListRepo = Substitute.For<IRepository<PriceList, Guid>>();
        priceListRepo.GetQueryableAsync().Returns(new[] { priceList }.AsQueryable());

        var genericPriceA = new ItemPrice(Guid.NewGuid(), itemA, priceListId, 120m, "Nos", "MYR");
        var customerPriceA = new ItemPrice(Guid.NewGuid(), itemA, priceListId, 95m, "Nos", "MYR")
        {
            CustomerId = customerId,
        };
        var genericPriceB = new ItemPrice(Guid.NewGuid(), itemB, priceListId, 45m, "Nos", "MYR");
        var itemPriceRepo = Substitute.For<IRepository<ItemPrice, Guid>>();
        itemPriceRepo.GetQueryableAsync().Returns(new[] { genericPriceA, customerPriceA, genericPriceB }.AsQueryable());

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var currentTenant = Substitute.For<ICurrentTenant>();
        currentTenant.Id.Returns((Guid?)null);

        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<BlanketOrder, BlanketOrderDto>(Arg.Any<BlanketOrder>())
            .Returns(ci => new BlanketOrderDto { Id = ci.Arg<BlanketOrder>().Id });

        var itemValidation = new ItemTransactionValidationService(itemRepo);
        var companyRestriction = new CompanyRestrictionValidationService(
            restrictionRepo, itemRepo, custRepo, suppRepo, acctRepo, whRepo);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<ItemTransactionValidationService>().Returns(itemValidation);
        lazy.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(companyRestriction);
        lazy.LazyGetService<IRepository<Company, Guid>>().Returns(companyRepo);
        lazy.LazyGetService<IRepository<PriceList, Guid>>().Returns(priceListRepo);
        lazy.LazyGetService<IRepository<ItemPrice, Guid>>().Returns(itemPriceRepo);
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(currentTenant);
        lazy.LazyGetService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);

        var service = new BlanketOrderAppService(boRepo) { LazyServiceProvider = lazy };

        await service.CreateAsync(new CreateBlanketOrderDto
        {
            CompanyId = companyId,
            OrderType = "Selling",
            PartyId = customerId,
            FromDate = new DateTime(2026, 12, 1),
            ToDate = new DateTime(2026, 12, 31),
            Items = new[]
            {
                new CreateBlanketOrderItemDto { ItemId = itemA, Qty = 5m, Rate = 0m, ItemName = "Item A" },
                new CreateBlanketOrderItemDto { ItemId = itemB, Qty = 2m, Rate = 0m, ItemName = "Item B" },
            },
        });

        inserted.ShouldNotBeNull();
        inserted!.Items.First(i => i.ItemId == itemA).Rate.ShouldBe(95m); // customer-specific rate wins
        inserted.Items.First(i => i.ItemId == itemB).Rate.ShouldBe(45m);  // generic price list rate
    }

    [Fact]
    public async Task ManufacturingAppService_CreateBom_ResolvesConversionFactorViaUomService_PR70557()
    {
        var companyId = Guid.NewGuid();
        var fgItemId = Guid.NewGuid();
        var templateItemId = Guid.NewGuid();
        var variantItemId = Guid.NewGuid();

        var fgItem = new Item(fgItemId, companyId, "FG-1", "Finished Good", ItemType.Goods) { Uom = "Nos" };
        var variantItem = new Item(variantItemId, companyId, "RM-VAR", "Bolt M6", ItemType.Goods)
        {
            Uom = "Nos",
            VariantOfId = templateItemId,
        };

        var bomRepo = Substitute.For<IRepository<BillOfMaterials, Guid>>();
        BillOfMaterials? insertedBom = null;
        bomRepo.InsertAsync(Arg.Do<BillOfMaterials>(b => insertedBom = b))
            .Returns(ci => ci.Arg<BillOfMaterials>());

        var woRepo = Substitute.For<IRepository<WorkOrder, Guid>>();
        var mrRepo = Substitute.For<IRepository<MaterialRequest, Guid>>();
        var numGen = Substitute.For<IDocumentNumberGenerator>();
        numGen.GenerateAsync("BOM", companyId).Returns("BOM-001");

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(new[] { fgItem, variantItem }.AsQueryable());

        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        var settingProvider = Substitute.For<ISettingProvider>();
        var binRepo = Substitute.For<IRepository<Bin, Guid>>();

        // UOM conversion defined on the variant's TEMPLATE item: 1 Box = 12 Nos
        var uomConvRepo = Substitute.For<IRepository<UomConversion, Guid>>();
        uomConvRepo.GetQueryableAsync().Returns(new[]
        {
            new UomConversion(Guid.NewGuid(), "Box", "Nos", 12m, itemId: templateItemId),
        }.AsQueryable());
        var uomConversionService = new UomConversionService(uomConvRepo);

        var restrictionRepo = Substitute.For<IRepository<CompanyRestrictionEntry, Guid>>();
        restrictionRepo.GetQueryableAsync().Returns(Array.Empty<CompanyRestrictionEntry>().AsQueryable());
        var companyRestriction = new CompanyRestrictionValidationService(
            restrictionRepo, itemRepo,
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<Account, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>());

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var currentTenant = Substitute.For<ICurrentTenant>();
        currentTenant.Id.Returns((Guid?)null);

        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<BillOfMaterials, BomDto>(Arg.Any<BillOfMaterials>())
            .Returns(ci => new BomDto { Id = ci.Arg<BillOfMaterials>().Id });

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<Item, Guid>>().Returns(itemRepo);
        lazy.LazyGetRequiredService<IRepository<Item, Guid>>().Returns(itemRepo);
        lazy.LazyGetService<UomConversionService>().Returns(uomConversionService);
        lazy.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(companyRestriction);
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(currentTenant);
        lazy.LazyGetService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);

        var service = new ManufacturingAppService(
            bomRepo, woRepo, mrRepo, numGen,
            new StockValuationService(sleRepo, itemRepo, settingProvider),
            new BinService(binRepo))
        {
            LazyServiceProvider = lazy,
        };

        await service.CreateBomAsync(new CreateBomDto
        {
            CompanyId = companyId,
            ItemId = fgItemId,
            Quantity = 1m,
            Items = new List<CreateBomItemDto>
            {
                new() { ItemId = variantItemId, ItemName = "Bolt M6", Quantity = 2m, Uom = "Box", Rate = 24m },
            },
        });

        insertedBom.ShouldNotBeNull();
        insertedBom!.Items.Count.ShouldBe(1);
        var bomRow = insertedBom.Items.First();
        bomRow.Uom.ShouldBe("Box");
        bomRow.StockUom.ShouldBe("Nos");
        bomRow.ConversionFactor.ShouldBe(12m);
        bomRow.StockQty.ShouldBe(24m); // 2 Box * 12 = 24 Nos
    }
}
