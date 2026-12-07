using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.HumanResources.Entities;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing;
using MyERP.Manufacturing.Entities;
using MyERP.Projects;
using MyERP.Projects.DomainServices;
using MyERP.Projects.Entities;
using MyERP.Purchasing;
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
using Volo.Abp.Users;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch107ParityTests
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
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);
    }

    [Fact]
    public void Item_ValidateBatchSettings_ClearsBatchFlagsWhenNonStock_PR70519()
    {
        var item = new Item(Guid.NewGuid(), Guid.NewGuid(), "SVC-1", "Consulting", ItemType.Service)
        {
            MaintainStock = false,
            HasBatchNo = true,
            CreateNewBatch = true,
            HasSerialNo = false,
            SerialNoSeries = "SER-.####",
        };

        item.ValidateBatchSettings();

        item.HasBatchNo.ShouldBeFalse();
        item.CreateNewBatch.ShouldBeFalse();
        item.SerialNoSeries.ShouldBeNull();
    }

    [Fact]
    public void JobCard_StartTimeLog_BlocksPausedCardAndDefaultsTime_PR70559()
    {
        var jc = new JobCard(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 10m, 1);

        // Starting with default timestamp fills current UTC time
        var log = jc.StartTimeLog(default);
        log.FromTime.ShouldNotBe(default);

        // Complete partial qty, pause card, then reject StartTimeLog while paused
        jc.CompleteTimeLogs(log.FromTime.AddMinutes(10), 2m);
        jc.Hold();
        jc.Status.ShouldBe(JobCardStatus.OnHold);

        var ex = Should.Throw<BusinessException>(() => jc.StartTimeLog(DateTime.UtcNow));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("paused");
    }

    [Fact]
    public void JobCard_Resume_BlocksWhenRunningTimeLogExists_PR70559()
    {
        var jc = new JobCard(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 10m, 1);
        jc.StartTimeLog(new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc));
        jc.Hold();

        var ex = Should.Throw<BusinessException>(() => jc.Resume());
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("running time log");
    }

    [Fact]
    public async Task DeliveryNote_And_PurchaseReceipt_RejectGroupWarehouse_PR70547()
    {
        var companyId = Guid.NewGuid();
        var partyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var groupWhId = Guid.NewGuid();
        var groupWh = new Warehouse(groupWhId, companyId, "All Warehouses") { IsGroup = true };

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.FindAsync(groupWhId).Returns(groupWh);
        whRepo.GetAsync(groupWhId).Returns(groupWh);

        var dnId = Guid.NewGuid();
        var dn = new DeliveryNote(dnId, companyId, partyId, groupWhId, "DN-1", new DateTime(2026, 12, 1));
        var dnRepo = Substitute.For<IRepository<DeliveryNote, Guid>>();
        dnRepo.GetAsync(dnId).Returns(dn);

        var lazyDn = BuildLazy();
        lazyDn.LazyGetRequiredService<IRepository<Warehouse, Guid>>().Returns(whRepo);

        var dnService = new DeliveryNoteAppService(
            dnRepo,
            Substitute.For<IRepository<SalesOrder, Guid>>(),
            Substitute.For<IRepository<DocumentActivityLog, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            new StockValuationService(
                Substitute.For<IRepository<StockLedgerEntry, Guid>>(),
                Substitute.For<IRepository<Item, Guid>>(),
                Substitute.For<ISettingProvider>()),
            new BinService(Substitute.For<IRepository<Bin, Guid>>()),
            null!, null!, null!, null!,
            new ItemTransactionValidationService(Substitute.For<IRepository<Item, Guid>>()),
            null!)
        { LazyServiceProvider = lazyDn };

        var dnEx = await Should.ThrowAsync<BusinessException>(() => dnService.UpdateAsync(dnId, new CreateDeliveryNoteDto
        {
            CompanyId = companyId,
            CustomerId = partyId,
            WarehouseId = groupWhId,
            PostingDate = new DateTime(2026, 12, 1),
            Items = new List<CreateDeliveryNoteItemDto>
            {
                new() { ItemId = itemId, Description = "Item", Quantity = 1m, UnitPrice = 10m },
            },
        }));
        dnEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (dnEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Group warehouse");

        var prId = Guid.NewGuid();
        var pr = new PurchaseReceipt(prId, companyId, partyId, groupWhId, "PR-1", new DateTime(2026, 12, 1));
        var prRepo = Substitute.For<IRepository<PurchaseReceipt, Guid>>();
        prRepo.GetAsync(prId).Returns(pr);

        var lazyPr = BuildLazy();
        lazyPr.LazyGetRequiredService<IRepository<Warehouse, Guid>>().Returns(whRepo);

        var prService = new PurchaseReceiptAppService(
            prRepo,
            Substitute.For<IRepository<PurchaseOrder, Guid>>(),
            Substitute.For<IRepository<DocumentActivityLog, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            new StockValuationService(
                Substitute.For<IRepository<StockLedgerEntry, Guid>>(),
                Substitute.For<IRepository<Item, Guid>>(),
                Substitute.For<ISettingProvider>()),
            new BinService(Substitute.For<IRepository<Bin, Guid>>()),
            null!, null!,
            new ItemTransactionValidationService(Substitute.For<IRepository<Item, Guid>>()))
        { LazyServiceProvider = lazyPr };

        var prEx = await Should.ThrowAsync<BusinessException>(() => prService.UpdateAsync(prId, new CreatePurchaseReceiptDto
        {
            CompanyId = companyId,
            SupplierId = partyId,
            WarehouseId = groupWhId,
            PostingDate = new DateTime(2026, 12, 1),
            Items = new List<CreatePurchaseReceiptItemDto>
            {
                new() { ItemId = itemId, Description = "Item", Quantity = 1m, UnitPrice = 10m },
            },
        }));
        prEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (prEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Group warehouse");
    }

    [Fact]
    public async Task SubcontractingReceipt_Create_RejectsGroupWarehouse_PR70547()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var groupWhId = Guid.NewGuid();
        var supplier = new Supplier(supplierId, companyId, "Subcontractor");
        var groupWh = new Warehouse(groupWhId, companyId, "Group WH") { IsGroup = true };

        var supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supplierRepo.GetAsync(supplierId).Returns(supplier);
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(new[] { groupWh }.AsQueryable());

        var lazy = BuildLazy();
        lazy.LazyGetRequiredService<IRepository<Supplier, Guid>>().Returns(supplierRepo);
        lazy.LazyGetRequiredService<IRepository<Warehouse, Guid>>().Returns(whRepo);

        var service = new SubcontractingAppService(
            Substitute.For<IRepository<SubcontractingOrder, Guid>>(),
            Substitute.For<IRepository<SubcontractingReceipt, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            new StockValuationService(
                Substitute.For<IRepository<StockLedgerEntry, Guid>>(),
                Substitute.For<IRepository<Item, Guid>>(),
                Substitute.For<ISettingProvider>()),
            new BinService(Substitute.For<IRepository<Bin, Guid>>()))
        { LazyServiceProvider = lazy };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreateReceiptAsync(new CreateSubcontractingReceiptDto
        {
            CompanyId = companyId,
            SupplierId = supplierId,
            SubcontractingOrderId = Guid.Empty,
            PostingDate = new DateTime(2026, 12, 1),
            WarehouseId = groupWhId,
            Items = new List<CreateScrItemDto>
            {
                new() { ItemId = Guid.NewGuid(), ItemName = "FG", Qty = 1m, Rate = 10m, WarehouseId = groupWhId },
            },
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Group warehouse");
    }

    [Fact]
    public async Task Timesheet_Update_RefetchesUnchangedRatesWhenEmployeeChanges_PR70526()
    {
        var companyId = Guid.NewGuid();
        var emp1Id = Guid.NewGuid();
        var emp2Id = Guid.NewGuid();
        var tsId = Guid.NewGuid();
        var actTypeId = Guid.NewGuid();
        var from = new DateTime(2026, 12, 1, 9, 0, 0);
        var to = new DateTime(2026, 12, 1, 11, 0, 0);

        var ts = new Timesheet(tsId, companyId, emp1Id, from.Date, to.Date);
        ts.AddDetail(new TimesheetDetail(Guid.NewGuid(), tsId, "Engineering", from, to, 2m)
        {
            IsBillable = true,
            BillingRate = 100m,
            CostingRate = 50m,
        });

        var emp2 = new Employee(emp2Id, companyId, "EMP-02", "Siti");
        var actType = new ActivityType(actTypeId, "Engineering", 80m, 40m) { IsEnabled = true };
        var emp2Cost = new ActivityCost(Guid.NewGuid(), emp2Id, actTypeId, 180m, 95m);

        var tsRepo = Substitute.For<IRepository<Timesheet, Guid>>();
        tsRepo.GetAsync(tsId, includeDetails: true).Returns(ts);
        tsRepo.WithDetailsAsync().Returns(Array.Empty<Timesheet>().AsQueryable());

        var empRepo = Substitute.For<IRepository<Employee, Guid>>();
        empRepo.FindAsync(emp2Id).Returns(emp2);

        var actTypeRepo = Substitute.For<IRepository<ActivityType, Guid>>();
        actTypeRepo.GetQueryableAsync().Returns(new[] { actType }.AsQueryable());
        actTypeRepo.FindAsync(actTypeId).Returns(actType);

        var actCostRepo = Substitute.For<IRepository<ActivityCost, Guid>>();
        actCostRepo.GetQueryableAsync().Returns(new[] { emp2Cost }.AsQueryable());

        var activityCostSvc = new ActivityCostResolutionService(actCostRepo, actTypeRepo);

        var lazy = BuildLazy();
        RegisterMapper<Timesheet, TimesheetDto>(lazy, new TimesheetDto());
        lazy.LazyGetRequiredService<IRepository<Employee, Guid>>().Returns(empRepo);
        lazy.LazyGetRequiredService<IRepository<ActivityType, Guid>>().Returns(actTypeRepo);
        lazy.LazyGetRequiredService<ActivityCostResolutionService>().Returns(activityCostSvc);

        var service = new TimesheetAppService(
            tsRepo,
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>())
        { LazyServiceProvider = lazy };

        await service.UpdateAsync(tsId, new CreateTimesheetDto
        {
            CompanyId = companyId,
            EmployeeId = emp2Id,
            EmployeeName = "Siti",
            StartDate = from.Date,
            EndDate = to.Date,
            Details = new List<CreateTimesheetDetailDto>
            {
                // Client sends old employee's unchanged billing/costing rates -> must refetch emp2 rates
                new()
                {
                    ActivityType = "Engineering",
                    FromTime = from,
                    ToTime = to,
                    Hours = 2m,
                    IsBillable = true,
                    BillingRate = 100m,
                    CostingRate = 50m,
                },
            },
        });

        ts.EmployeeId.ShouldBe(emp2Id);
        ts.Details.Single().BillingRate.ShouldBe(180m);
        ts.Details.Single().CostingRate.ShouldBe(95m);
    }
}
