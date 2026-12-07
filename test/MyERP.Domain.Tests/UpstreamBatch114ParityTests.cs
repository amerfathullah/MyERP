using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing;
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
using Volo.Abp.Settings;
using Volo.Abp.Users;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch114ParityTests
{
    private static IAbpLazyServiceProvider BuildLazy()
    {
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var tenant = Substitute.For<ICurrentTenant>();
        tenant.Id.Returns((Guid?)null);
        var user = Substitute.For<ICurrentUser>();
        user.Id.Returns((Guid?)null);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<IGuidGenerator>()).Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(tenant);
        lazy.LazyGetService<ICurrentTenant>(Arg.Any<Func<IServiceProvider, object>>()).Returns(tenant);
        lazy.LazyGetRequiredService<ICurrentUser>().Returns(user);
        return lazy;
    }

    private static void RegisterMapper<TEntity, TDto>(IAbpLazyServiceProvider lazy, TDto dto)
    {
        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<TEntity, TDto>(Arg.Any<TEntity>()).Returns(dto);
        lazy.LazyGetService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
    }

    [Fact]
    public async Task SubcontractingReceipt_Create_RejectsNonStockAutoPopulatedSecondaryItem_Commit497b53970b()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var scoId = Guid.NewGuid();
        var bomId = Guid.NewGuid();
        var fgItemId = Guid.NewGuid();
        var nonStockSecItemId = Guid.NewGuid();
        var whId = Guid.NewGuid();
        var ccId = Guid.NewGuid();
        var expAccId = Guid.NewGuid();

        var supplier = new Supplier(supplierId, companyId, "Subcon Vendor");
        var fgItem = new Item(fgItemId, companyId, "FG-114", "Finished Panel", ItemType.Goods) { MaintainStock = true, IsActive = true };
        var nonStockSec = new Item(nonStockSecItemId, companyId, "SVC-SCRAP", "Disposal Fee", ItemType.Service) { MaintainStock = false, IsActive = true };
        var wh = new Warehouse(whId, companyId, "Main WH");
        var cc = new CostCenter(ccId, companyId, "Main CC");
        var expAcc = new Account(expAccId, companyId, "5000", "COGS", AccountType.Expense);

        var bom = new BillOfMaterials(bomId, companyId, "BOM-114", fgItemId) { Quantity = 1m, Uom = "Unit", IsActive = true };
        bom.AddSecondaryItem(new BomSecondaryItem(Guid.NewGuid(), bomId, nonStockSecItemId, SecondaryItemType.Scrap, 1m)
        {
            ItemName = "Disposal Fee",
            Rate = 10m,
            ValuationType = SecondaryItemValuationType.ValuationRate,
        });

        var sco = new SubcontractingOrder(scoId, companyId, "SCO-114", new DateTime(2026, 12, 1), supplierId, whId);
        sco.AddItem(new SubcontractingOrderItem(Guid.NewGuid(), scoId, fgItemId, "Finished Panel", 5m, 50m) { BomId = bomId });

        var scoRepo = Substitute.For<IRepository<SubcontractingOrder, Guid>>();
        scoRepo.FindAsync(scoId, includeDetails: true).Returns(sco);
        var scrRepo = Substitute.For<IRepository<SubcontractingReceipt, Guid>>();
        var supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supplierRepo.GetAsync(supplierId).Returns(supplier);
        supplierRepo.GetListAsync(Arg.Any<System.Linq.Expressions.Expression<Func<Supplier, bool>>>()).Returns(new List<Supplier> { supplier });

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetListAsync(Arg.Any<System.Linq.Expressions.Expression<Func<Item, bool>>>())
            .Returns(new List<Item> { fgItem, nonStockSec });
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { fgItem, nonStockSec }.AsQueryable()));

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { wh }.AsQueryable()));
        whRepo.GetListAsync(Arg.Any<System.Linq.Expressions.Expression<Func<Warehouse, bool>>>()).Returns(new List<Warehouse> { wh });
        var ccRepo = Substitute.For<IRepository<CostCenter, Guid>>();
        ccRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { cc }.AsQueryable()));
        var accRepo = Substitute.For<IRepository<Account, Guid>>();
        accRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { expAcc }.AsQueryable()));
        var bomRepo = Substitute.For<IRepository<BillOfMaterials, Guid>>();
        bomRepo.FindAsync(bomId, includeDetails: true).Returns(bom);

        var restrictionRepo = Substitute.For<IRepository<CompanyRestrictionEntry, Guid>>();
        restrictionRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<CompanyRestrictionEntry>().AsQueryable()));
        var companyRestriction = new CompanyRestrictionValidationService(
            restrictionRepo, itemRepo,
            Substitute.For<IRepository<Customer, Guid>>(),
            supplierRepo, accRepo, whRepo);

        var numGen = Substitute.For<IDocumentNumberGenerator>();
        numGen.GenerateAsync("SCR", companyId).Returns("SCR-114");

        var lazy = BuildLazy();
        RegisterMapper<SubcontractingReceipt, SubcontractingReceiptDto>(lazy, new SubcontractingReceiptDto());
        lazy.LazyGetRequiredService<IRepository<Supplier, Guid>>().Returns(supplierRepo);
        lazy.LazyGetRequiredService<IRepository<Warehouse, Guid>>().Returns(whRepo);
        lazy.LazyGetService<IRepository<Warehouse, Guid>>().Returns(whRepo);
        lazy.LazyGetService<IRepository<Item, Guid>>().Returns(itemRepo);
        lazy.LazyGetRequiredService<IRepository<CostCenter, Guid>>().Returns(ccRepo);
        lazy.LazyGetRequiredService<IRepository<Account, Guid>>().Returns(accRepo);
        lazy.LazyGetRequiredService<ItemTransactionValidationService>().Returns(new ItemTransactionValidationService(itemRepo));
        lazy.LazyGetService<ItemTransactionValidationService>().Returns(new ItemTransactionValidationService(itemRepo));
        lazy.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(companyRestriction);
        lazy.LazyGetService<IRepository<BillOfMaterials, Guid>>().Returns(bomRepo);

        var service = new SubcontractingAppService(
            scoRepo, scrRepo, numGen,
            new StockValuationService(
                Substitute.For<IRepository<StockLedgerEntry, Guid>>(),
                itemRepo,
                Substitute.For<ISettingProvider>()),
            new BinService(Substitute.For<IRepository<Bin, Guid>>()))
        { LazyServiceProvider = lazy };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreateReceiptAsync(new CreateSubcontractingReceiptDto
        {
            CompanyId = companyId,
            SupplierId = supplierId,
            SubcontractingOrderId = scoId,
            PostingDate = new DateTime(2026, 12, 2),
            WarehouseId = whId,
            Items = new List<CreateScrItemDto>
            {
                new()
                {
                    ItemId = fgItemId,
                    ItemName = "Finished Panel",
                    Qty = 2m,
                    Rate = 50m,
                    WarehouseId = whId,
                    CostCenterId = ccId,
                    ExpenseAccountId = expAccId,
                },
            },
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("SVC-SCRAP");
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("stock item");
    }

    [Fact]
    public void SalesInvoiceManager_ValidateDropShipStockUpdate_BlocksNonReturnStockUpdateAndAllowsNonStockOrReturn_Commitf3d29a314e()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var dropShipSoItemId = Guid.NewGuid();
        var dropShipSet = new HashSet<Guid> { dropShipSoItemId };

        // 1. Non-return invoice with UpdateStock=true referencing drop-ship SO item -> blocked
        var stockSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-114-1", new DateTime(2026, 12, 1))
        {
            UpdateStock = true,
            IsReturn = false,
        };
        stockSi.AddItem(itemId, "DropShip Pump", 1m, 500m, 0m);
        stockSi.Items.Single().SalesOrderItemId = dropShipSoItemId;

        var ex = Should.Throw<BusinessException>(() => SalesInvoiceManager.ValidateDropShipStockUpdate(stockSi, dropShipSet));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("drop ship");

        // 2. Non-stock invoice (UpdateStock=false) -> allowed
        var financialSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-114-2", new DateTime(2026, 12, 1))
        {
            UpdateStock = false,
            IsReturn = false,
        };
        financialSi.AddItem(itemId, "DropShip Pump", 1m, 500m, 0m);
        financialSi.Items.Single().SalesOrderItemId = dropShipSoItemId;
        Should.NotThrow(() => SalesInvoiceManager.ValidateDropShipStockUpdate(financialSi, dropShipSet));

        // 3. Return invoice -> allowed
        var returnSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-114-RET", new DateTime(2026, 12, 1))
        {
            UpdateStock = true,
            IsReturn = true,
        };
        returnSi.AddItem(itemId, "DropShip Pump", -1m, 500m, 0m);
        returnSi.Items.Single().SalesOrderItemId = dropShipSoItemId;
        Should.NotThrow(() => SalesInvoiceManager.ValidateDropShipStockUpdate(returnSi, dropShipSet));
    }
}
