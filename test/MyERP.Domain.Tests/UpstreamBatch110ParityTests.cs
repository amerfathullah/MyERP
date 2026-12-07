using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.HumanResources.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing;
using MyERP.Manufacturing.Entities;
using MyERP.Projects;
using MyERP.Projects.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Volo.Abp.ObjectMapping;
using Volo.Abp.Users;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch110ParityTests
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
    }

    [Fact]
    public async Task Timesheet_Create_DerivesMissingFromTimeFromToTimeAndHours_PR70031()
    {
        var companyId = Guid.NewGuid();
        var employeeId = Guid.NewGuid();
        var toTime = new DateTime(2026, 12, 1, 17, 0, 0);

        Timesheet? inserted = null;
        var tsRepo = Substitute.For<IRepository<Timesheet, Guid>>();
        tsRepo.WithDetailsAsync().Returns(Array.Empty<Timesheet>().AsQueryable());
        tsRepo.InsertAsync(Arg.Do<Timesheet>(t => inserted = t), Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<Timesheet>()));

        var empRepo = Substitute.For<IRepository<Employee, Guid>>();
        empRepo.FindAsync(employeeId).Returns(new Employee(employeeId, companyId, "EMP-110", "Ali"));

        var lazy = BuildLazy();
        RegisterMapper<Timesheet, TimesheetDto>(lazy, new TimesheetDto());
        lazy.LazyGetRequiredService<IRepository<Employee, Guid>>().Returns(empRepo);

        var service = new TimesheetAppService(
            tsRepo,
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>())
        { LazyServiceProvider = lazy };

        await service.CreateAsync(new CreateTimesheetDto
        {
            CompanyId = companyId,
            EmployeeId = employeeId,
            EmployeeName = "Ali",
            StartDate = toTime.Date,
            EndDate = toTime.Date,
            Details = new List<CreateTimesheetDetailDto>
            {
                new()
                {
                    ActivityType = "Development",
                    FromTime = default,
                    ToTime = toTime,
                    Hours = 3.5m,
                    BillingRate = 100m,
                    CostingRate = 60m,
                },
            },
        });

        inserted.ShouldNotBeNull();
        var row = inserted!.Details.Single();
        row.FromTime.ShouldBe(new DateTime(2026, 12, 1, 13, 30, 0));
        row.ToTime.ShouldBe(toTime);
    }

    [Fact]
    public async Task Timesheet_Submit_RejectsRowWithMissingFromOrToTime_PR70031()
    {
        var companyId = Guid.NewGuid();
        var employeeId = Guid.NewGuid();
        var tsId = Guid.NewGuid();

        var ts = new Timesheet(tsId, companyId, employeeId, new DateTime(2026, 12, 1), new DateTime(2026, 12, 1));
        ts.AddDetail(new TimesheetDetail(Guid.NewGuid(), tsId, "Support", default, new DateTime(2026, 12, 1, 12, 0, 0), 2m));

        var tsRepo = Substitute.For<IRepository<Timesheet, Guid>>();
        tsRepo.GetAsync(tsId, includeDetails: true).Returns(ts);

        var service = new TimesheetAppService(
            tsRepo,
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>());

        var ex = await Should.ThrowAsync<BusinessException>(() => service.SubmitAsync(tsId));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("From Time and To Time are mandatory");
    }

    [Fact]
    public async Task ProcurementTracker_ClosedPoItemHasZeroActualCost_PR70624()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var openItemId = Guid.NewGuid();
        var closedItemId = Guid.NewGuid();

        var supplier = new Supplier(supplierId, companyId, "Acme Supply");
        var openItem = new Item(openItemId, companyId, "ITEM-OPEN", "Open Valve", ItemType.Goods);
        var closedItem = new Item(closedItemId, companyId, "ITEM-CLOSED", "Closed Valve", ItemType.Goods);

        var po = new PurchaseOrder(Guid.NewGuid(), companyId, supplierId, "PO-110-1", new DateTime(2026, 12, 2));
        po.AddItem(openItemId, "Open Valve", 5m, 100m, 0m);
        po.AddItem(closedItemId, "Closed Valve", 4m, 250m, 0m);
        po.Items.Single(i => i.ItemId == closedItemId).IsClosed = true;
        po.Submit();

        var poRepo = Substitute.For<IRepository<PurchaseOrder, Guid>>();
        poRepo.WithDetailsAsync(Arg.Any<Expression<Func<PurchaseOrder, object>>[]>())
            .Returns(Task.FromResult(new[] { po }.AsQueryable()));
        var mrRepo = Substitute.For<IRepository<MaterialRequest, Guid>>();
        mrRepo.WithDetailsAsync(Arg.Any<Expression<Func<MaterialRequest, object>>[]>())
            .Returns(Task.FromResult(Array.Empty<MaterialRequest>().AsQueryable()));
        var prRepo = Substitute.For<IRepository<PurchaseReceipt, Guid>>();
        prRepo.WithDetailsAsync(Arg.Any<Expression<Func<PurchaseReceipt, object>>[]>())
            .Returns(Task.FromResult(Array.Empty<PurchaseReceipt>().AsQueryable()));
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.WithDetailsAsync(Arg.Any<Expression<Func<PurchaseInvoice, object>>[]>())
            .Returns(Task.FromResult(Array.Empty<PurchaseInvoice>().AsQueryable()));
        var supRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { supplier }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { openItem, closedItem }.AsQueryable()));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Warehouse>().AsQueryable()));
        var projRepo = Substitute.For<IRepository<Project, Guid>>();
        projRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Project>().AsQueryable()));
        var ccRepo = Substitute.For<IRepository<CostCenter, Guid>>();
        ccRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<CostCenter>().AsQueryable()));

        var svc = new ProcurementTrackerAppService(
            poRepo, mrRepo, prRepo, piRepo, supRepo, itemRepo, whRepo, projRepo, ccRepo);

        var report = await svc.GetReportAsync(new ProcurementTrackerFilterDto { CompanyId = companyId });

        report.Rows.Count.ShouldBe(2);
        report.Rows.Single(r => r.ItemCode == "ITEM-OPEN").ActualCost.ShouldBe(500m);
        report.Rows.Single(r => r.ItemCode == "ITEM-CLOSED").ActualCost.ShouldBe(0m);
    }

    [Fact]
    public async Task ProductionPlanningReport_SkipsClosedSoItemAndClosedPoArrival_PR70624()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var whId = Guid.NewGuid();
        var openFgId = Guid.NewGuid();
        var closedFgId = Guid.NewGuid();
        var rmId = Guid.NewGuid();

        var wh = new Warehouse(whId, companyId, "Main Store");
        var openFg = new Item(openFgId, companyId, "FG-OPEN", "Open Assembly", ItemType.Goods);
        var closedFg = new Item(closedFgId, companyId, "FG-CLOSED", "Closed Assembly", ItemType.Goods);
        var rm = new Item(rmId, companyId, "RM-STEEL", "Steel Rod", ItemType.Goods);

        var openBomId = Guid.NewGuid();
        var openBom = new BillOfMaterials(openBomId, companyId, "BOM-OPEN", openFgId) { IsActive = true };
        openBom.AddItem(new BomItem(Guid.NewGuid(), openBomId, rmId, "Steel Rod", 2m, 10m));

        var closedBomId = Guid.NewGuid();
        var closedBom = new BillOfMaterials(closedBomId, companyId, "BOM-CLOSED", closedFgId) { IsActive = true };
        closedBom.AddItem(new BomItem(Guid.NewGuid(), closedBomId, rmId, "Steel Rod", 5m, 10m));

        var so = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-110-1", new DateTime(2026, 12, 1));
        so.AddItem(openFgId, "Open Assembly", 3m, 100m, 0m);
        so.AddItem(closedFgId, "Closed Assembly", 10m, 100m, 0m);
        so.Items.Single(i => i.ItemId == closedFgId).IsClosed = true;
        so.Submit();

        var po = new PurchaseOrder(Guid.NewGuid(), companyId, supplierId, "PO-110-RM", new DateTime(2026, 12, 2))
        {
            ExpectedDeliveryDate = new DateTime(2026, 12, 10),
        };
        po.AddItem(rmId, "Steel Rod", 50m, 10m, 0m);
        po.Items.Single().IsClosed = true;
        po.Submit();

        var woRepo = Substitute.For<IRepository<WorkOrder, Guid>>();
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesOrder, object>>[]>())
            .Returns(new[] { so }.AsQueryable());
        var mrRepo = Substitute.For<IRepository<MaterialRequest, Guid>>();
        var bomRepo = Substitute.For<IRepository<BillOfMaterials, Guid>>();
        bomRepo.WithDetailsAsync(Arg.Any<Expression<Func<BillOfMaterials, object>>[]>())
            .Returns(new[] { openBom, closedBom }.AsQueryable());
        var poRepo = Substitute.For<IRepository<PurchaseOrder, Guid>>();
        poRepo.WithDetailsAsync(Arg.Any<Expression<Func<PurchaseOrder, object>>[]>())
            .Returns(new[] { po }.AsQueryable());
        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetListAsync().Returns(new List<Bin>());
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetListAsync().Returns(new List<Item> { openFg, closedFg, rm });
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetListAsync().Returns(new List<Warehouse> { wh });

        var service = new ProductionPlanningReportAppService(
            woRepo, soRepo, mrRepo, bomRepo, poRepo, binRepo, itemRepo, whRepo);

        var report = await service.GetReportAsync(new ProductionPlanningReportFilterDto
        {
            CompanyId = companyId,
            BasedOn = "SalesOrder",
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].ProductionItemCode.ShouldBe("FG-OPEN");
        report.Rows[0].RequiredQty.ShouldBe(6m);
        report.Rows[0].ExpectedArrivalQty.ShouldBe(0m);
    }

    [Fact]
    public async Task Project_DelayedTasksSummary_IncludesTasksWithNonZeroTimeOnToDate_PR68194()
    {
        var companyId = Guid.NewGuid();
        var projectId = Guid.NewGuid();

        var project = new Project(projectId, companyId, "PROJ-110", "ERP Rollout");
        var onToDateAfternoon = new ProjectTask(Guid.NewGuid(), projectId, "TASK-1", "Afternoon Start")
        {
            ExpectedStartDate = new DateTime(2026, 12, 10, 14, 30, 0),
            ExpectedEndDate = new DateTime(2026, 12, 12, 18, 0, 0),
        };
        var nextDayTask = new ProjectTask(Guid.NewGuid(), projectId, "TASK-2", "Next Day Start")
        {
            ExpectedStartDate = new DateTime(2026, 12, 11, 0, 0, 0),
            ExpectedEndDate = new DateTime(2026, 12, 15, 18, 0, 0),
        };

        var projRepo = Substitute.For<IRepository<Project, Guid>>();
        projRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { project }.AsQueryable()));
        var taskRepo = Substitute.For<IRepository<ProjectTask, Guid>>();
        taskRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { onToDateAfternoon, nextDayTask }.AsQueryable()));

        var service = new ProjectAppService(
            projRepo,
            taskRepo,
            Substitute.For<IRepository<ProjectUser, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>());

        var report = await service.GetDelayedTasksSummaryAsync(new DelayedTasksSummaryRequestDto
        {
            CompanyId = companyId,
            FromDate = new DateTime(2026, 12, 1),
            ToDate = new DateTime(2026, 12, 10),
            AsOfDate = new DateTime(2026, 12, 15),
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].TaskNumber.ShouldBe("TASK-1");
        report.Rows[0].DelayInDays.ShouldBe(3);
    }
}
