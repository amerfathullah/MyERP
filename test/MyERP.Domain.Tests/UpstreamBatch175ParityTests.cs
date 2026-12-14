using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Dtos;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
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
/// Upstream ERPNext parity tests (Batch 175):
/// - PR #63602: Reject FromDate > ToDate in SerialNoWarrantyExpiry, SalesPartnerTargetVariance,
///   SalesPersonTargetVariance, and TerritoryTargetVariance report endpoints.
/// - PR #65938 / #70547: Enforce warehouse company ownership and reject group warehouses in
///   StockReconciliationAppService.CreateAsync and PickListAppService.CreateAsync.
/// </summary>
public class UpstreamBatch175ParityTests
{
    private static readonly DateTime LaterDate = new(2026, 6, 30);
    private static readonly DateTime EarlierDate = new(2026, 6, 1);

    [Fact]
    public async Task ReportEndpoints_RejectFromDateAfterToDate_PR63602()
    {
        var companyId = Guid.NewGuid();

        var warrantySvc = new SerialNoWarrantyExpiryAppService(
            Substitute.For<IRepository<SerialNo, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>());

        var exWarranty = await Should.ThrowAsync<BusinessException>(() =>
            warrantySvc.GetReportAsync(new SerialNoWarrantyExpiryFilterDto
            {
                CompanyId = companyId,
                FromDate = LaterDate,
                ToDate = EarlierDate,
            }));
        exWarranty.Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        var partnerSvc = new SalesPartnerTargetVarianceAppService(
            Substitute.For<IRepository<SalesPartner, Guid>>(),
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<SalesOrder, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<ItemGroup, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>());

        var exPartner = await Should.ThrowAsync<BusinessException>(() =>
            partnerSvc.GetReportAsync(new GetSalesPartnerTargetVarianceInput
            {
                CompanyId = companyId,
                FromDate = LaterDate,
                ToDate = EarlierDate,
            }));
        exPartner.Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        var personSvc = new SalesPersonTargetVarianceAppService(
            Substitute.For<IRepository<SalesPerson, Guid>>(),
            Substitute.For<IRepository<SalesTeamEntry, Guid>>(),
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<SalesOrder, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<ItemGroup, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>());

        var exPerson = await Should.ThrowAsync<BusinessException>(() =>
            personSvc.GetReportAsync(new GetSalesPersonTargetVarianceInput
            {
                CompanyId = companyId,
                FromDate = LaterDate,
                ToDate = EarlierDate,
            }));
        exPerson.Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        var territorySvc = new TerritoryTargetVarianceAppService(
            Substitute.For<IRepository<Territory, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<SalesOrder, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<ItemGroup, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>());

        var exTerritory = await Should.ThrowAsync<BusinessException>(() =>
            territorySvc.GetReportAsync(new GetTerritoryTargetVarianceInput
            {
                CompanyId = companyId,
                FromDate = LaterDate,
                ToDate = EarlierDate,
            }));
        exTerritory.Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);
    }

    [Fact]
    public async Task StockReconciliationCreate_RejectsGroupWarehouseAndCrossCompanyWarehouse()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var groupWhId = Guid.NewGuid();
        var foreignWhId = Guid.NewGuid();

        var groupWh = new Warehouse(groupWhId, companyA, "All Warehouses") { IsGroup = true };
        var foreignWh = new Warehouse(foreignWhId, companyB, "Foreign Store");

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Array.Empty<Item>().AsQueryable());

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.FindAsync(groupWhId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupWh);
        whRepo.FindAsync(foreignWhId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignWh);

        var restrictionSvc = Substitute.For<CompanyRestrictionValidationService>(
            Substitute.For<IRepository<CompanyRestrictionEntry, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<Account, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>(),
            null);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<Item, Guid>>().Returns(itemRepo);
        lazy.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(restrictionSvc);
        lazy.LazyGetService<IRepository<Warehouse, Guid>>().Returns(whRepo);

        var service = new StockReconciliationAppService(
            Substitute.For<IRepository<StockReconciliation, Guid>>(),
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            null!,
            null!,
            null!,
            Substitute.For<IDocumentNumberGenerator>())
        {
            LazyServiceProvider = lazy,
        };

        var groupEx = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateStockReconciliationDto
        {
            CompanyId = companyA,
            PostingDate = new DateTime(2026, 6, 1),
            Items = new[]
            {
                new CreateStockReconciliationItemDto { ItemId = itemId, WarehouseId = groupWhId, NewQuantity = 10m, NewValuationRate = 5m },
            },
        }));
        groupEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (groupEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Group warehouse");

        var foreignEx = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateStockReconciliationDto
        {
            CompanyId = companyA,
            PostingDate = new DateTime(2026, 6, 1),
            Items = new[]
            {
                new CreateStockReconciliationItemDto { ItemId = itemId, WarehouseId = foreignWhId, NewQuantity = 10m, NewValuationRate = 5m },
            },
        }));
        foreignEx.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task PickListCreate_RejectsGroupWarehouseAndCrossCompanyWarehouse()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var groupWhId = Guid.NewGuid();
        var foreignWhId = Guid.NewGuid();

        var groupWh = new Warehouse(groupWhId, companyA, "All Warehouses") { IsGroup = true };
        var foreignWh = new Warehouse(foreignWhId, companyB, "Foreign Store");

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.FindAsync(groupWhId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupWh);
        whRepo.FindAsync(foreignWhId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignWh);

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Array.Empty<Item>().AsQueryable());
        itemRepo.GetListAsync(
                Arg.Any<System.Linq.Expressions.Expression<Func<Item, bool>>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(new List<Item>());
        var itemValidation = new ItemTransactionValidationService(itemRepo);

        var restrictionSvc = Substitute.For<CompanyRestrictionValidationService>(
            Substitute.For<IRepository<CompanyRestrictionEntry, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<Account, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>(),
            null);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<ItemTransactionValidationService>().Returns(itemValidation);
        lazy.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(restrictionSvc);

        var service = new PickListAppService(
            Substitute.For<IRepository<PickList, Guid>>(),
            warehouseRepository: whRepo)
        {
            LazyServiceProvider = lazy,
        };

        var groupEx = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreatePickListDto
        {
            CompanyId = companyA,
            Items = new[]
            {
                new CreatePickListItemDto { ItemId = itemId, WarehouseId = groupWhId, Qty = 5m },
            },
        }));
        groupEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (groupEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Group warehouse");

        var foreignEx = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreatePickListDto
        {
            CompanyId = companyA,
            Items = new[]
            {
                new CreatePickListItemDto { ItemId = itemId, WarehouseId = foreignWhId, Qty = 5m },
            },
        }));
        foreignEx.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }
}
