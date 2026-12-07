using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Assets.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Volo.Abp.ObjectMapping;
using Xunit;

namespace MyERP;

public class UpstreamBatch116ParityTests
{
    private static IAbpLazyServiceProvider BuildLazy()
    {
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var currentTenant = Substitute.For<ICurrentTenant>();
        currentTenant.Id.Returns((Guid?)null);

        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(currentTenant);
        lazy.LazyGetService<ICurrentTenant>().Returns(currentTenant);
        return lazy;
    }

    private static void RegisterMapper<TSrc, TDst>(IAbpLazyServiceProvider lazy, TDst result)
    {
        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<TSrc, TDst>(Arg.Any<TSrc>()).Returns(result);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);
    }

    private static ManufacturingAppService BuildManufacturingService(
        Guid companyId,
        Item fg,
        Item rm,
        IRepository<BillOfMaterials, Guid> bomRepo,
        IRepository<Routing, Guid> routingRepo,
        IRepository<Workstation, Guid>? wsRepo = null)
    {
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetListAsync(Arg.Any<System.Linq.Expressions.Expression<Func<Item, bool>>>())
            .Returns(new List<Item> { fg, rm });
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { fg, rm }.AsQueryable()));

        var restrictionRepo = Substitute.For<IRepository<CompanyRestrictionEntry, Guid>>();
        restrictionRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<CompanyRestrictionEntry>().AsQueryable()));
        var companyRestriction = new CompanyRestrictionValidationService(
            restrictionRepo, itemRepo,
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<Account, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>());

        var numGen = Substitute.For<IDocumentNumberGenerator>();
        numGen.GenerateAsync("BOM", companyId).Returns("BOM-116-1");

        var lazy = BuildLazy();
        RegisterMapper<BillOfMaterials, BomDto>(lazy, new BomDto());
        lazy.LazyGetRequiredService<ItemTransactionValidationService>().Returns(new ItemTransactionValidationService(itemRepo));
        lazy.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(companyRestriction);
        lazy.LazyGetService<IRepository<Item, Guid>>().Returns(itemRepo);
        lazy.LazyGetService<IRepository<Routing, Guid>>().Returns(routingRepo);
        if (wsRepo != null)
        {
            lazy.LazyGetRequiredService<IRepository<Workstation, Guid>>().Returns(wsRepo);
        }

        return new ManufacturingAppService(
            bomRepo,
            Substitute.For<IRepository<WorkOrder, Guid>>(),
            Substitute.For<IRepository<MaterialRequest, Guid>>(),
            numGen,
            null!,
            null!)
        { LazyServiceProvider = lazy };
    }

    [Fact]
    public async Task Bom_Create_PopulatesOperationsFromRoutingWhenEmpty_Commit6b88c48720()
    {
        var companyId = Guid.NewGuid();
        var fgId = Guid.NewGuid();
        var rmId = Guid.NewGuid();
        var routingId = Guid.NewGuid();
        var opCutId = Guid.NewGuid();
        var opWeldId = Guid.NewGuid();
        var wsId = Guid.NewGuid();

        var fg = new Item(fgId, companyId, "FG-116", "Frame", ItemType.Goods) { Uom = "Nos", IsActive = true };
        var rm = new Item(rmId, companyId, "RM-116", "Bar", ItemType.Goods) { Uom = "Kg", IsActive = true };

        var routing = new Routing(routingId, "Frame Routing");
        routing.AddOperation(opCutId, 1, 30m, wsId, "Cutting");
        routing.AddOperation(opWeldId, 2, 45m, wsId, "Welding");

        var ws = new Workstation(wsId, companyId, "CNC-1");
        ws.ReplaceCosts(new[] { ("Electricity", 120m) });
        var wsRepo = Substitute.For<IRepository<Workstation, Guid>>();
        wsRepo.FindAsync(wsId).Returns(ws);

        var routingRepo = Substitute.For<IRepository<Routing, Guid>>();
        routingRepo.FindAsync(routingId, includeDetails: true).Returns(routing);

        BillOfMaterials? inserted = null;
        var bomRepo = Substitute.For<IRepository<BillOfMaterials, Guid>>();
        bomRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<BillOfMaterials>().AsQueryable()));
        bomRepo.InsertAsync(Arg.Do<BillOfMaterials>(b => inserted = b), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<BillOfMaterials>()));

        var svc = BuildManufacturingService(companyId, fg, rm, bomRepo, routingRepo, wsRepo);

        await svc.CreateBomAsync(new CreateBomDto
        {
            CompanyId = companyId,
            ItemId = fgId,
            Quantity = 1m,
            WithOperations = true,
            RoutingId = routingId,
            Items = new List<CreateBomItemDto>
            {
                new() { ItemId = rmId, ItemName = "Bar", Quantity = 2m, Rate = 10m },
            },
            Operations = new List<CreateBomOperationDto>(),
        });

        inserted.ShouldNotBeNull();
        inserted!.Operations.Count.ShouldBe(2);
        inserted.Operations.OrderBy(o => o.SequenceId).Select(o => o.OperationId)
            .ShouldBe(new[] { opCutId, opWeldId });
        inserted.Operations.First(o => o.OperationId == opCutId).OperatingCost.ShouldBe(60m); // 120 * 30/60
    }

    [Fact]
    public async Task Bom_Update_ReplacesOperationsWhenOnlyRoutingChanges_Commit6b88c48720()
    {
        var companyId = Guid.NewGuid();
        var fgId = Guid.NewGuid();
        var rmId = Guid.NewGuid();
        var bomId = Guid.NewGuid();
        var routingAId = Guid.NewGuid();
        var routingBId = Guid.NewGuid();
        var opAId = Guid.NewGuid();
        var opB1Id = Guid.NewGuid();
        var opB2Id = Guid.NewGuid();
        var opManualId = Guid.NewGuid();

        var fg = new Item(fgId, companyId, "FG-116-U", "Chassis", ItemType.Goods) { Uom = "Nos", IsActive = true };
        var rm = new Item(rmId, companyId, "RM-116-U", "Plate", ItemType.Goods) { Uom = "Kg", IsActive = true };

        var bom = new BillOfMaterials(bomId, companyId, "BOM-116-U", fgId)
        {
            Quantity = 1m,
            WithOperations = true,
            RoutingId = routingAId,
        };
        bom.AddItem(new BomItem(Guid.NewGuid(), bomId, rmId, "Plate", 1m, 20m));
        bom.AddOperation(new BomOperation(Guid.NewGuid(), bomId, opAId, 1, 15m));

        var routingB = new Routing(routingBId, "Routing B");
        routingB.AddOperation(opB1Id, 1, 20m, null, "Bend");
        routingB.AddOperation(opB2Id, 2, 40m, null, "Paint");

        var routingRepo = Substitute.For<IRepository<Routing, Guid>>();
        routingRepo.FindAsync(routingBId, includeDetails: true).Returns(routingB);

        var bomRepo = Substitute.For<IRepository<BillOfMaterials, Guid>>();
        bomRepo.GetAsync(bomId, includeDetails: true).Returns(bom);
        bomRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<BillOfMaterials>().AsQueryable()));
        bomRepo.UpdateAsync(Arg.Any<BillOfMaterials>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<BillOfMaterials>()));

        var svc = BuildManufacturingService(companyId, fg, rm, bomRepo, routingRepo);

        // Case 1: Only RoutingId changed (input still carries old Routing A operation) -> replaced with Routing B operations
        await svc.UpdateBomAsync(bomId, new CreateBomDto
        {
            CompanyId = companyId,
            ItemId = fgId,
            Quantity = 1m,
            WithOperations = true,
            RoutingId = routingBId,
            Items = new List<CreateBomItemDto>
            {
                new() { ItemId = rmId, ItemName = "Plate", Quantity = 1m, Rate = 20m },
            },
            Operations = new List<CreateBomOperationDto>
            {
                new() { OperationId = opAId, SequenceId = 1, TimeInMins = 15m },
            },
        });

        bom.Operations.OrderBy(o => o.SequenceId).Select(o => o.OperationId)
            .ShouldBe(new[] { opB1Id, opB2Id });

        // Case 2: RoutingId changed back to Routing A AND operations were manually edited -> keep manual operations
        var routingA = new Routing(routingAId, "Routing A");
        routingA.AddOperation(opAId, 1, 15m, null, "Cut");
        routingRepo.FindAsync(routingAId, includeDetails: true).Returns(routingA);

        await svc.UpdateBomAsync(bomId, new CreateBomDto
        {
            CompanyId = companyId,
            ItemId = fgId,
            Quantity = 1m,
            WithOperations = true,
            RoutingId = routingAId,
            Items = new List<CreateBomItemDto>
            {
                new() { ItemId = rmId, ItemName = "Plate", Quantity = 1m, Rate = 20m },
            },
            Operations = new List<CreateBomOperationDto>
            {
                new() { OperationId = opManualId, SequenceId = 1, TimeInMins = 99m },
            },
        });

        bom.Operations.Select(o => o.OperationId).ShouldBe(new[] { opManualId });
    }

    [Fact]
    public async Task Bom_Create_RejectsDisabledRouting_Commit6b88c48720()
    {
        var companyId = Guid.NewGuid();
        var fgId = Guid.NewGuid();
        var rmId = Guid.NewGuid();
        var routingId = Guid.NewGuid();

        var fg = new Item(fgId, companyId, "FG-116-D", "Widget", ItemType.Goods) { Uom = "Nos", IsActive = true };
        var rm = new Item(rmId, companyId, "RM-116-D", "Bolt", ItemType.Goods) { Uom = "Nos", IsActive = true };

        var disabledRouting = new Routing(routingId, "Retired Routing") { IsDisabled = true };
        var routingRepo = Substitute.For<IRepository<Routing, Guid>>();
        routingRepo.FindAsync(routingId, includeDetails: true).Returns(disabledRouting);

        var bomRepo = Substitute.For<IRepository<BillOfMaterials, Guid>>();
        bomRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<BillOfMaterials>().AsQueryable()));

        var svc = BuildManufacturingService(companyId, fg, rm, bomRepo, routingRepo);

        var ex = await Should.ThrowAsync<BusinessException>(() => svc.CreateBomAsync(new CreateBomDto
        {
            CompanyId = companyId,
            ItemId = fgId,
            Quantity = 1m,
            WithOperations = true,
            RoutingId = routingId,
            Items = new List<CreateBomItemDto>
            {
                new() { ItemId = rmId, ItemName = "Bolt", Quantity = 1m, Rate = 2m },
            },
            Operations = new List<CreateBomOperationDto>(),
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        ex.Data["detail"]!.ToString()!.ShouldContain("disabled");
    }

    [Fact]
    public void ValidateFixedAssetSale_EnforcesItemCompanyStatusAndNoUpdateStock_CommitAf2b95e50e()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var itemA = Guid.NewGuid();
        var itemB = Guid.NewGuid();

        var submittedAsset = new Asset(Guid.NewGuid(), companyA, "AST-116-1", "Forklift", new DateTime(2026, 1, 1), 10000m)
        {
            ItemId = itemA,
        };
        submittedAsset.Submit();

        // Valid submitted asset matching item & company
        Should.NotThrow(() => SalesInvoiceManager.ValidateFixedAssetSale(
            updateStock: false, isReturn: false, companyA, itemA, 1, submittedAsset));

        // UpdateStock checked -> blocked
        var updateStockEx = Should.Throw<BusinessException>(() => SalesInvoiceManager.ValidateFixedAssetSale(
            updateStock: true, isReturn: false, companyA, itemA, 1, submittedAsset));
        updateStockEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        updateStockEx.Data["detail"]!.ToString()!.ShouldContain("Update Stock");

        // Wrong company -> CompanyMismatch
        var companyEx = Should.Throw<BusinessException>(() => SalesInvoiceManager.ValidateFixedAssetSale(
            updateStock: false, isReturn: false, companyB, itemA, 1, submittedAsset));
        companyEx.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);

        // Wrong item -> ValidationFailed
        var itemEx = Should.Throw<BusinessException>(() => SalesInvoiceManager.ValidateFixedAssetSale(
            updateStock: false, isReturn: false, companyA, itemB, 1, submittedAsset));
        itemEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        itemEx.Data["detail"]!.ToString()!.ShouldContain("not an asset of the invoiced item");

        // Draft asset -> blocked
        var draftAsset = new Asset(Guid.NewGuid(), companyA, "AST-116-2", "Draft Crane", new DateTime(2026, 1, 1), 5000m)
        {
            ItemId = itemA,
        };
        var draftEx = Should.Throw<BusinessException>(() => SalesInvoiceManager.ValidateFixedAssetSale(
            updateStock: false, isReturn: false, companyA, itemA, 1, draftAsset));
        draftEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        draftEx.Data["detail"]!.ToString()!.ShouldContain("must be submitted");

        // Already Sold asset -> blocked on sale, allowed on credit note (return)
        submittedAsset.Sell(new DateTime(2026, 6, 1), 8000m);
        Should.Throw<BusinessException>(() => SalesInvoiceManager.ValidateFixedAssetSale(
            updateStock: false, isReturn: false, companyA, itemA, 1, submittedAsset));
        Should.NotThrow(() => SalesInvoiceManager.ValidateFixedAssetSale(
            updateStock: false, isReturn: true, companyA, itemA, 1, submittedAsset));
    }
}
