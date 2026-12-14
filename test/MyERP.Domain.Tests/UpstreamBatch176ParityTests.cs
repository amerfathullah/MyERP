using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Purchasing.DTOs;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using MyERP.Tax.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 176):
/// - PR #70547 / #65938: Reject group warehouses (and foreign-company warehouses) in
///   SalesInvoiceAppService, PurchaseInvoiceAppService (Create + Update + RejectedWarehouseId),
///   MaterialRequestAppService, and PosProfileAppService.
/// </summary>
public class UpstreamBatch176ParityTests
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
    public async Task SalesInvoiceCreate_RejectsGroupWarehouse_PR70547()
    {
        var companyId = Guid.NewGuid();
        var groupWhId = Guid.NewGuid();
        var groupWh = new Warehouse(groupWhId, companyId, "All Warehouses") { IsGroup = true };

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.FindAsync(groupWhId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupWh);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<Warehouse, Guid>>().Returns(whRepo);

        var service = new SalesInvoiceAppService(
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<SalesOrder, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>(),
            Substitute.For<IRepository<TransactionTaxRow, Guid>>(),
            Substitute.For<IRepository<PaymentTermsTemplate, Guid>>(),
            Substitute.For<IRepository<PaymentScheduleEntry, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            null!,
            null!,
            null!,
            null!,
            null!,
            null!,
            null!,
            null!,
            CreateEmptyItemValidation(),
            null!)
        {
            LazyServiceProvider = lazy,
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateSalesInvoiceDto
        {
            CompanyId = companyId,
            CustomerId = Guid.NewGuid(),
            IssueDate = new DateTime(2026, 6, 1),
            DueDate = new DateTime(2026, 6, 30),
            UpdateStock = true,
            WarehouseId = groupWhId,
            Items = new List<CreateSalesInvoiceItemDto>
            {
                new() { ItemId = Guid.NewGuid(), Description = "Widget", Quantity = 2m, UnitPrice = 50m },
            },
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Group warehouse");
    }

    [Fact]
    public async Task PurchaseInvoiceCreateAndUpdate_RejectGroupAndForeignWarehouses_PR70547_PR65938()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var groupWhId = Guid.NewGuid();
        var foreignWhId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();

        var groupWh = new Warehouse(groupWhId, companyA, "All Warehouses") { IsGroup = true };
        var foreignWh = new Warehouse(foreignWhId, companyB, "Foreign Store");

        var draftPi = new PurchaseInvoice(invoiceId, companyA, supplierId, "PI-DRAFT-1", new DateTime(2026, 6, 1));
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetAsync(invoiceId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(draftPi);

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetListAsync(
                Arg.Any<Expression<Func<Warehouse, bool>>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var pred = call.Arg<Expression<Func<Warehouse, bool>>>().Compile();
                return new[] { groupWh, foreignWh }.Where(pred).ToList();
            });

        var restrictionSvc = CreatePermissiveRestrictionService();
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<Warehouse, Guid>>().Returns(whRepo);
        lazy.LazyGetService<IRepository<Warehouse, Guid>>().Returns(whRepo);
        lazy.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(restrictionSvc);

        var service = new PurchaseInvoiceAppService(
            piRepo,
            Substitute.For<IRepository<PurchaseOrder, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<TransactionTaxRow, Guid>>(),
            Substitute.For<IRepository<PaymentScheduleEntry, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            null!,
            null!,
            null!,
            null!,
            null!,
            CreateEmptyItemValidation(),
            null!)
        {
            LazyServiceProvider = lazy,
        };

        // CreateAsync rejects RejectedWarehouseId that is a group warehouse
        var createGroupEx = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreatePurchaseInvoiceDto
        {
            CompanyId = companyA,
            SupplierId = supplierId,
            IssueDate = new DateTime(2026, 6, 1),
            DueDate = new DateTime(2026, 6, 30),
            RejectedWarehouseId = groupWhId,
            Items = new List<CreatePurchaseInvoiceItemDto>
            {
                new() { ItemId = Guid.NewGuid(), Description = "Bolt", Quantity = 5m, UnitPrice = 2m },
            },
        }));
        createGroupEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (createGroupEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Group warehouse");

        // UpdateAsync rejects group warehouse
        var updateGroupEx = await Should.ThrowAsync<BusinessException>(() => service.UpdateAsync(invoiceId, new CreatePurchaseInvoiceDto
        {
            CompanyId = companyA,
            SupplierId = supplierId,
            IssueDate = new DateTime(2026, 6, 1),
            DueDate = new DateTime(2026, 6, 30),
            WarehouseId = groupWhId,
            Items = new List<CreatePurchaseInvoiceItemDto>
            {
                new() { ItemId = Guid.NewGuid(), Description = "Bolt", Quantity = 5m, UnitPrice = 2m },
            },
        }));
        updateGroupEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (updateGroupEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Group warehouse");

        // UpdateAsync rejects cross-company warehouse
        var updateForeignEx = await Should.ThrowAsync<BusinessException>(() => service.UpdateAsync(invoiceId, new CreatePurchaseInvoiceDto
        {
            CompanyId = companyA,
            SupplierId = supplierId,
            IssueDate = new DateTime(2026, 6, 1),
            DueDate = new DateTime(2026, 6, 30),
            WarehouseId = foreignWhId,
            Items = new List<CreatePurchaseInvoiceItemDto>
            {
                new() { ItemId = Guid.NewGuid(), Description = "Bolt", Quantity = 5m, UnitPrice = 2m },
            },
        }));
        updateForeignEx.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task MaterialRequestCreate_RejectsGroupWarehouse_PR70547()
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

        var itemValidation = CreateEmptyItemValidation();
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<ItemTransactionValidationService>().Returns(itemValidation);
        lazy.LazyGetRequiredService<IRepository<Warehouse, Guid>>().Returns(whRepo);

        var service = new MaterialRequestAppService(
            Substitute.For<IRepository<MaterialRequest, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            null!,
            null!)
        {
            LazyServiceProvider = lazy,
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateMaterialRequestDto
        {
            CompanyId = companyId,
            RequestDate = new DateTime(2026, 6, 1),
            TargetWarehouseId = groupWhId,
            Items = new List<CreateMaterialRequestItemDto>
            {
                new() { ItemId = Guid.NewGuid(), ItemName = "Steel Bar", Quantity = 3m },
            },
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Group warehouse");
    }

    [Fact]
    public async Task PosProfileCreate_RejectsGroupAndForeignWarehouse_PR70547_PR65938()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var groupWhId = Guid.NewGuid();
        var foreignWhId = Guid.NewGuid();

        var groupWh = new Warehouse(groupWhId, companyA, "All Warehouses") { IsGroup = true };
        var foreignWh = new Warehouse(foreignWhId, companyB, "Foreign Store");

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.FindAsync(groupWhId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupWh);
        whRepo.FindAsync(foreignWhId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignWh);

        var posRepo = Substitute.For<IRepository<PosProfile, Guid>>();
        posRepo.GetQueryableAsync().Returns(Array.Empty<PosProfile>().AsQueryable());

        var restrictionSvc = CreatePermissiveRestrictionService();
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(restrictionSvc);
        lazy.LazyGetService<IRepository<Warehouse, Guid>>().Returns(whRepo);

        var service = new TestPosProfileAppService(posRepo)
        {
            LazyServiceProvider = lazy,
        };

        var groupEx = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdatePosProfileDto
        {
            CompanyId = companyA,
            ProfileName = "Front Counter",
            WarehouseId = groupWhId,
            PaymentMethods = new List<CreateUpdatePosProfilePaymentMethodDto>(),
        }));
        groupEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (groupEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Group warehouse");

        var foreignEx = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdatePosProfileDto
        {
            CompanyId = companyA,
            ProfileName = "Front Counter",
            WarehouseId = foreignWhId,
            PaymentMethods = new List<CreateUpdatePosProfilePaymentMethodDto>(),
        }));
        foreignEx.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Volo.Abp.DependencyInjection.DisableConventionalRegistration]
    private sealed class TestPosProfileAppService : PosProfileAppService
    {
        public TestPosProfileAppService(IRepository<PosProfile, Guid> repository)
            : base(repository)
        {
        }

        protected override Task CheckPolicyAsync(string? policyName) => Task.CompletedTask;
    }
}
