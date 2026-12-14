using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory.DomainServices;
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
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 177):
/// - PR #70547 / #65938: Reject group warehouses (and foreign-company warehouses) in
///   SalesOrderAppService, PurchaseOrderAppService (Create + Update),
///   SubcontractingInwardOrderAppService, and ManufacturingAppService (BOM / Work Order).
/// </summary>
public class UpstreamBatch177ParityTests
{
    private static ItemTransactionValidationService CreateEmptyItemValidation()
    {
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Array.Empty<Item>().AsQueryable());
        itemRepo.GetListAsync(
                Arg.Any<Expression<Func<Item, bool>>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(new List<Item>());
        return new ItemTransactionValidationService(itemRepo);
    }

    private static CompanyRestrictionValidationService CreatePermissiveRestrictionService()
    {
        return Substitute.For<CompanyRestrictionValidationService>(
            Substitute.For<IRepository<CompanyRestrictionEntry, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<Account, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>(),
            null);
    }

    [Fact]
    public async Task SalesOrderCreate_RejectsGroupWarehouse_PR70547()
    {
        var companyId = Guid.NewGuid();
        var groupWhId = Guid.NewGuid();
        var groupWh = new Warehouse(groupWhId, companyId, "All Warehouses") { IsGroup = true };

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetListAsync(
                Arg.Any<Expression<Func<Warehouse, bool>>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(new List<Warehouse> { groupWh });

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<Warehouse, Guid>>().Returns(whRepo);

        var service = new SalesOrderAppService(
            Substitute.For<IRepository<SalesOrder, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            null!,
            null!,
            null!,
            CreateEmptyItemValidation(),
            null!)
        {
            LazyServiceProvider = lazy,
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateSalesOrderDto
        {
            CompanyId = companyId,
            CustomerId = Guid.NewGuid(),
            OrderDate = new DateTime(2026, 6, 1),
            Items = new List<CreateSalesOrderItemDto>
            {
                new() { ItemId = Guid.NewGuid(), Description = "Desk", Quantity = 1m, UnitPrice = 250m, WarehouseId = groupWhId },
            },
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Group warehouse");
    }

    [Fact]
    public async Task PurchaseOrderCreateAndUpdate_RejectGroupWarehouse_PR70547()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var groupWhId = Guid.NewGuid();
        var groupWh = new Warehouse(groupWhId, companyId, "All Warehouses") { IsGroup = true };

        var draftPo = new PurchaseOrder(orderId, companyId, supplierId, "PO-DRAFT-1", new DateTime(2026, 6, 1));
        var poRepo = Substitute.For<IRepository<PurchaseOrder, Guid>>();
        poRepo.GetAsync(orderId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(draftPo);

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetListAsync(
                Arg.Any<Expression<Func<Warehouse, bool>>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(new List<Warehouse> { groupWh });

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<Warehouse, Guid>>().Returns(whRepo);

        var service = new PurchaseOrderAppService(
            poRepo,
            Substitute.For<IRepository<MaterialRequest, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            Substitute.For<IRepository<DocumentActivityLog, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            null!,
            null!,
            null!,
            new TransactionValidationService(
                Substitute.For<IRepository<Company, Guid>>(),
                Substitute.For<IRepository<MyERP.Projects.Entities.Project, Guid>>()),
            CreateEmptyItemValidation(),
            null!,
            null!,
            null!,
            null!)
        {
            LazyServiceProvider = lazy,
        };

        var dto = new CreatePurchaseOrderDto
        {
            CompanyId = companyId,
            SupplierId = supplierId,
            OrderDate = new DateTime(2026, 6, 1),
            Items = new List<CreatePurchaseOrderItemDto>
            {
                new() { ItemId = Guid.NewGuid(), Description = "Steel", Quantity = 10m, UnitPrice = 20m, WarehouseId = groupWhId },
            },
        };

        var createEx = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(dto));
        createEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (createEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Group warehouse");

        var updateEx = await Should.ThrowAsync<BusinessException>(() => service.UpdateAsync(orderId, dto));
        updateEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (updateEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Group warehouse");
    }

    [Fact]
    public async Task SubcontractingInwardOrderCreate_RejectsGroupWarehouse_PR70547()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var groupWhId = Guid.NewGuid();
        var groupWh = new Warehouse(groupWhId, companyId, "All Warehouses") { IsGroup = true };

        var supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supplierRepo.GetAsync(supplierId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new Supplier(supplierId, companyId, "Subcontractor Co"));

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(new[] { groupWh }.AsQueryable());

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<Supplier, Guid>>().Returns(supplierRepo);
        lazy.LazyGetRequiredService<IRepository<Warehouse, Guid>>().Returns(whRepo);

        var service = new SubcontractingInwardOrderAppService(
            Substitute.For<IRepository<SubcontractingInwardOrder, Guid>>(),
            Substitute.For<IRepository<DocumentSeries, Guid>>(),
            null!,
            null!)
        {
            LazyServiceProvider = lazy,
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateSubcontractingInwardOrderDto
        {
            CompanyId = companyId,
            SupplierId = supplierId,
            OrderDate = new DateTime(2026, 6, 1),
            Items = new List<CreateScioItemDto>
            {
                new() { ItemId = Guid.NewGuid(), Quantity = 4m, Rate = 15m, WarehouseId = groupWhId },
            },
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Group warehouse");
    }

    [Fact]
    public async Task ManufacturingCreateBom_RejectsGroupAndForeignWarehouses_PR70547_PR65938()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var groupWhId = Guid.NewGuid();
        var foreignWhId = Guid.NewGuid();

        var groupWh = new Warehouse(groupWhId, companyA, "All Warehouses") { IsGroup = true };
        var foreignWh = new Warehouse(foreignWhId, companyB, "Foreign Store");

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Array.Empty<Item>().AsQueryable());

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.FindAsync(groupWhId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupWh);
        whRepo.FindAsync(foreignWhId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignWh);

        var restrictionSvc = CreatePermissiveRestrictionService();
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<Item, Guid>>().Returns(itemRepo);
        lazy.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(restrictionSvc);
        lazy.LazyGetService<IRepository<Warehouse, Guid>>().Returns(whRepo);

        var service = new ManufacturingAppService(
            Substitute.For<IRepository<BillOfMaterials, Guid>>(),
            Substitute.For<IRepository<WorkOrder, Guid>>(),
            Substitute.For<IRepository<MaterialRequest, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            null!,
            null!)
        {
            LazyServiceProvider = lazy,
        };

        var groupEx = await Should.ThrowAsync<BusinessException>(() => service.CreateBomAsync(new CreateBomDto
        {
            CompanyId = companyA,
            ItemId = Guid.NewGuid(),
            Quantity = 1m,
            TargetWarehouseId = groupWhId,
            Items = new List<CreateBomItemDto>
            {
                new() { ItemId = Guid.NewGuid(), Quantity = 2m, Rate = 10m },
            },
        }));
        groupEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (groupEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Group warehouse");

        var foreignEx = await Should.ThrowAsync<BusinessException>(() => service.CreateBomAsync(new CreateBomDto
        {
            CompanyId = companyA,
            ItemId = Guid.NewGuid(),
            Quantity = 1m,
            SourceWarehouseId = foreignWhId,
            Items = new List<CreateBomItemDto>
            {
                new() { ItemId = Guid.NewGuid(), Quantity = 2m, Rate = 10m },
            },
        }));
        foreignEx.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }
}
