using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core.Entities;
using MyERP.HumanResources.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Maintenance;

/// <summary>
/// Creating a Maintenance Schedule generates holiday-aware visit dates per item row, and keeps every
/// row: the service used to store only the first item and silently drop the rest.
/// </summary>
public abstract class MaintenanceScheduleCreateTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task CreateScheduleAsync_GeneratesHolidayAwareDetailsOnCreate()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepository = GetRequiredService<IRepository<Company, Guid>>();
            var holidayListRepository = GetRequiredService<IRepository<HolidayList, Guid>>();
            var maintenanceAppService = GetRequiredService<IMaintenanceScheduleAppService>();

            var company = await companyRepository.InsertAsync(new Company(Guid.NewGuid(), "Schedule Consolidation Test Co"), autoSave: true);
            var item = await GetRequiredService<IRepository<Item, Guid>>().InsertAsync(
                new Item(Guid.NewGuid(), company.Id, "MS-CREATE", "Pump", ItemType.Goods), autoSave: true);

            var holidayList = new HolidayList(Guid.NewGuid(), company.Id, "MY 2026", 2026);
            holidayList.AddHoliday(new Holiday(Guid.NewGuid(), holidayList.Id, new DateTime(2026, 3, 16), "Test Holiday"));
            await holidayListRepository.InsertAsync(holidayList, autoSave: true);

            var created = await maintenanceAppService.CreateAsync(new CreateMaintenanceScheduleDto
            {
                CompanyId = company.Id,
                Items = [new() { ItemId = item.Id, StartDate = new DateTime(2026, 3, 2), EndDate = new DateTime(2026, 3, 30), Periodicity = MaintenancePeriodicity.Weekly }],
            });

            var dates = created.ScheduleDetails.OrderBy(d => d.ScheduledDate).Select(d => d.ScheduledDate).ToList();

            // Same expectations as the Maintenance module's own GenerateScheduleAsync test:
            // 4 visits at start+7/14/21/28 days (never the bare start date), with the 3/16 holiday
            // shifting that visit back to 3/15.
            dates.Count.ShouldBe(4);
            dates[0].ShouldBe(new DateTime(2026, 3, 9));
            dates[1].ShouldBe(new DateTime(2026, 3, 15));
            dates[2].ShouldBe(new DateTime(2026, 3, 23));
            dates[3].ShouldBe(new DateTime(2026, 3, 30));
        });
    }

    [Fact]
    public async Task CreateScheduleAsync_WhenBackwardShiftPrecedesStartDate_ShiftsForward()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepository = GetRequiredService<IRepository<Company, Guid>>();
            var holidayListRepository = GetRequiredService<IRepository<HolidayList, Guid>>();
            var maintenanceAppService = GetRequiredService<IMaintenanceScheduleAppService>();

            var company = await companyRepository.InsertAsync(new Company(Guid.NewGuid(), "Schedule Shift Forward Co"), autoSave: true);
            var item = await GetRequiredService<IRepository<Item, Guid>>().InsertAsync(
                new Item(Guid.NewGuid(), company.Id, "MS-CREATE", "Pump", ItemType.Goods), autoSave: true);

            var holidayList = new HolidayList(Guid.NewGuid(), company.Id, "MY 2026 Shift Forward", 2026);
            for (int d = 2; d <= 9; d++)
            {
                holidayList.AddHoliday(new Holiday(Guid.NewGuid(), holidayList.Id, new DateTime(2026, 3, d), $"Holiday {d}"));
            }
            await holidayListRepository.InsertAsync(holidayList, autoSave: true);

            var created = await maintenanceAppService.CreateAsync(new CreateMaintenanceScheduleDto
            {
                CompanyId = company.Id,
                Items = [new() { ItemId = item.Id, StartDate = new DateTime(2026, 3, 2), EndDate = new DateTime(2026, 3, 30), Periodicity = MaintenancePeriodicity.Weekly }],
            });

            var dates = created.ScheduleDetails.OrderBy(d => d.ScheduledDate).Select(d => d.ScheduledDate).ToList();

            // First scheduled visit (2026-03-09): backward shift would go to 2026-03-01 (< StartDate 2026-03-02),
            // so per ERPNext PR #60486 it resets and shifts forward to 2026-03-10!
            dates.Count.ShouldBeGreaterThan(0);
            dates[0].ShouldBe(new DateTime(2026, 3, 10));
        });
    }

    [Fact]
    public async Task CreateAsync_BackToBack_GivesEachScheduleItsOwnNumber()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var (company, _, pump, _) = await SeedAsync("Schedule Number Co");
            var service = GetRequiredService<IMaintenanceScheduleAppService>();
            var input = new CreateMaintenanceScheduleDto
            {
                CompanyId = company.Id,
                Items = [new() { ItemId = pump.Id, StartDate = new DateTime(2026, 3, 2), EndDate = new DateTime(2026, 3, 30), Periodicity = MaintenancePeriodicity.Weekly }],
            };

            var first = await service.CreateAsync(input);
            var second = await service.CreateAsync(input);

            second.ScheduleNumber.ShouldNotBe(first.ScheduleNumber);
        });
    }

    private async Task<(Company Company, Customer Customer, Item Pump, Item Chiller)> SeedAsync(string name)
    {
        var company = await GetRequiredService<IRepository<Company, Guid>>().InsertAsync(new Company(Guid.NewGuid(), name), autoSave: true);
        var customer = await GetRequiredService<IRepository<Customer, Guid>>().InsertAsync(new Customer(Guid.NewGuid(), company.Id, name + " Customer"), autoSave: true);
        var items = GetRequiredService<IRepository<Item, Guid>>();
        var pump = await items.InsertAsync(new Item(Guid.NewGuid(), company.Id, "PUMP-" + name, "Water Pump", ItemType.Goods), autoSave: true);
        var chiller = await items.InsertAsync(new Item(Guid.NewGuid(), company.Id, "CHILL-" + name, "Chiller", ItemType.Goods), autoSave: true);
        return (company, customer, pump, chiller);
    }

    private static CreateMaintenanceScheduleDto TwoItemInput(Guid companyId, Guid customerId, Guid pumpId, Guid chillerId) => new()
    {
        CompanyId = companyId,
        CustomerId = customerId,
        Items =
        [
            new() { ItemId = pumpId, StartDate = new DateTime(2026, 1, 1), EndDate = new DateTime(2026, 12, 31), Periodicity = MaintenancePeriodicity.Quarterly },
            new() { ItemId = chillerId, StartDate = new DateTime(2026, 3, 1), EndDate = new DateTime(2027, 2, 28), Periodicity = MaintenancePeriodicity.HalfYearly, NoOfVisits = 2 },
        ],
    };

    [Fact]
    public async Task CreateAsync_KeepsEveryItemRowWithItsOwnVisits()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var (company, customer, pump, chiller) = await SeedAsync("MS Multi Co");
            var service = GetRequiredService<IMaintenanceScheduleAppService>();

            var created = await service.CreateAsync(TwoItemInput(company.Id, customer.Id, pump.Id, chiller.Id));
            var schedule = await service.GetAsync(created.Id);

            schedule.CustomerName.ShouldBe("MS Multi Co Customer");
            schedule.Items.Select(i => i.ItemName).ShouldBe(["Water Pump", "Chiller"]);
            schedule.Items.Select(i => i.NoOfVisits).ShouldBe([4, 2]);
            schedule.StartDate.ShouldBe(new DateTime(2026, 1, 1));
            schedule.EndDate.ShouldBe(new DateTime(2027, 2, 28));
            schedule.TotalVisits.ShouldBe(6);

            var chillerRow = schedule.Items[1];
            var chillerVisits = schedule.ScheduleDetails.Where(d => d.MaintenanceScheduleItemId == chillerRow.Id).ToList();
            chillerVisits.Count.ShouldBe(2);
            chillerVisits.ShouldAllBe(d => d.ItemId == chiller.Id && d.ScheduledDate > new DateTime(2026, 3, 1));
        });
    }

    [Fact]
    public async Task UpdateAsync_RegeneratesOnlyWhenRowsChange()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var (company, customer, pump, chiller) = await SeedAsync("MS Edit Co");
            var service = GetRequiredService<IMaintenanceScheduleAppService>();
            var input = TwoItemInput(company.Id, customer.Id, pump.Id, chiller.Id);
            var created = await service.CreateAsync(input);

            var unchanged = await service.UpdateAsync(created.Id, input);
            unchanged.ScheduleDetails.Select(d => d.Id).ShouldBe(created.ScheduleDetails.Select(d => d.Id));

            input.Items.RemoveAt(0);
            var updated = await service.UpdateAsync(created.Id, input);
            updated.Items.Single().ItemId.ShouldBe(chiller.Id);
            updated.ScheduleDetails.Count.ShouldBe(2);
            updated.ScheduleDetails.ShouldAllBe(d => d.ItemId == chiller.Id);
        });
    }

    [Fact]
    public async Task GetListAsync_FiltersByCompanySecondItemAndSearchText()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var (company, customer, pump, chiller) = await SeedAsync("MS List Co");
            var (otherCompany, otherCustomer, otherPump, otherChiller) = await SeedAsync("MS Elsewhere Co");
            var service = GetRequiredService<IMaintenanceScheduleAppService>();
            var created = await service.CreateAsync(TwoItemInput(company.Id, customer.Id, pump.Id, chiller.Id));
            await service.CreateAsync(TwoItemInput(otherCompany.Id, otherCustomer.Id, otherPump.Id, otherChiller.Id));

            (await service.GetListAsync(new() { CompanyId = company.Id })).Items.Single().Id.ShouldBe(created.Id);
            (await service.GetListAsync(new() { ItemId = chiller.Id })).Items.Single().Id.ShouldBe(created.Id);
            (await service.GetListAsync(new() { Filter = "ms list co customer" })).Items.Single().Id.ShouldBe(created.Id);
            (await service.GetListAsync(new() { CompanyId = company.Id, Filter = "chill" })).TotalCount.ShouldBe(1);
            (await service.GetListAsync(new() { CompanyId = company.Id, Filter = "no such text" })).TotalCount.ShouldBe(0);
        });
    }

    [Fact]
    public async Task CreateFromSalesOrder_KeepsAllOrderItems()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var (company, customer, pump, chiller) = await SeedAsync("MS Order Co");
            var order = new SalesOrder(Guid.NewGuid(), company.Id, customer.Id, "SO-MS-MULTI", DateTime.UtcNow.Date);
            order.AddItem(pump.Id, "Water Pump", 1m, 100m, 0m);
            order.AddItem(chiller.Id, "Chiller", 1m, 200m, 0m);
            order.Submit();
            await GetRequiredService<IRepository<SalesOrder, Guid>>().InsertAsync(order, autoSave: true);

            var service = GetRequiredService<IMaintenanceScheduleAppService>();
            var created = await service.CreateAsync(await service.CreateFromSalesOrderAsync(order.Id));

            created.SalesOrderNumber.ShouldBe("SO-MS-MULTI");
            created.Items.Select(i => i.ItemId).ShouldBe([pump.Id, chiller.Id], ignoreOrder: true);
            created.TotalVisits.ShouldBe(8);
        });
    }

    [Fact]
    public async Task Visit_UsesRowItemAndDates_AndBlocksScheduleCancelOnceCompleted()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var (company, customer, pump, chiller) = await SeedAsync("MS Visit Co");
            var schedules = GetRequiredService<IMaintenanceScheduleAppService>();
            var visits = GetRequiredService<IMaintenanceVisitAppService>();
            var schedule = await schedules.CreateAsync(TwoItemInput(company.Id, customer.Id, pump.Id, chiller.Id));
            await schedules.SubmitAsync(schedule.Id);
            var row = schedule.ScheduleDetails.First(d => d.ItemId == chiller.Id);

            var input = await schedules.MakeMaintenanceVisitAsync(schedule.Id, new MakeMaintenanceVisitInput { ScheduleDetailId = row.Id });
            input.Purposes.Single().ItemId.ShouldBe(chiller.Id);

            // Inside the schedule as a whole, but before the chiller's own start date.
            input.VisitDate = new DateTime(2026, 2, 1);
            await Should.ThrowAsync<BusinessException>(() => visits.CreateAsync(input));

            input.VisitDate = row.ScheduledDate;
            input.Purposes[0].ItemId = pump.Id;
            await Should.ThrowAsync<BusinessException>(() => visits.CreateAsync(input));

            input.Purposes[0].ItemId = chiller.Id;
            var visit = await visits.CreateAsync(input);
            visit.Purposes.Single().ItemName.ShouldBe("Chiller");
            await visits.SubmitAsync(visit.Id);

            var ex = await Should.ThrowAsync<BusinessException>(() => schedules.CancelAsync(schedule.Id));
            ex.Data["detail"]!.ToString()!.ShouldContain("Cancel those visits first");

            await visits.CancelAsync(visit.Id);
            (await schedules.CancelAsync(schedule.Id)).Status.ShouldBe(2);
        });
    }

    [Fact]
    public async Task Visit_RequiresPurposesWithWorkDone_AndLocksOncePartiallyCompleted()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var (company, customer, pump, _) = await SeedAsync("MS Purpose Co");
            var visits = GetRequiredService<IMaintenanceVisitAppService>();
            var input = new CreateMaintenanceVisitDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                VisitDate = new DateTime(2026, 5, 1),
                MaintenanceType = 1,
            };

            await Should.ThrowAsync<BusinessException>(() => visits.CreateAsync(input));
            input.Purposes = [new() { ItemId = pump.Id, WorkDone = " " }];
            await Should.ThrowAsync<BusinessException>(() => visits.CreateAsync(input));

            input.Purposes[0].WorkDone = "Checked seals";
            var visit = await visits.CreateAsync(input);
            (await visits.PartiallyCompleteAsync(visit.Id)).CompletionStatus.ShouldBe(1);
            await Should.ThrowAsync<BusinessException>(() => visits.UpdateAsync(visit.Id, input));
            await Should.ThrowAsync<BusinessException>(() => visits.DeleteAsync(visit.Id));

            (await visits.GetListAsync(new() { CompanyId = company.Id, CompletionStatus = 1 })).Items.Single().CustomerName.ShouldBe("MS Purpose Co Customer");
            (await visits.GetListAsync(new() { CompanyId = company.Id, Filter = "SEALS" })).TotalCount.ShouldBe(1);
        });
    }
}
