using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Maintenance;

/// <summary>
/// Regression coverage: completing a visit used to mark the MaintenanceVisit as Completed without
/// ever touching the linked MaintenanceSchedule's MaintenanceScheduleDetail rows. IsCompleted/ActualDate
/// were set nowhere in the codebase, so a schedule's progress %, "next due" lookup, and the nightly
/// reminder job (which only nags on !IsCompleted) could never reflect completed work — every visit
/// ever done still counted as perpetually due. Fixed by marking the schedule's oldest outstanding
/// detail as completed when its visit is completed.
/// </summary>
public abstract class MaintenanceVisitCompletionUpdatesScheduleTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task CompleteVisitAsync_MarksOldestOutstandingScheduleDetailCompleted()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepository = GetRequiredService<IRepository<Company, Guid>>();
            var scheduleService = GetRequiredService<IMaintenanceScheduleAppService>();
            var visitService = GetRequiredService<IMaintenanceVisitAppService>();

            var company = await companyRepository.InsertAsync(new Company(Guid.NewGuid(), "Visit Completion Test Co"), autoSave: true);
            var customer = await GetRequiredService<IRepository<Customer, Guid>>().InsertAsync(new Customer(Guid.NewGuid(), company.Id, "Visit Completion Customer"), autoSave: true);
            var item = await GetRequiredService<IRepository<Item, Guid>>().InsertAsync(new Item(Guid.NewGuid(), company.Id, "MV-COMPLETE", "Pump", ItemType.Goods), autoSave: true);

            var schedule = await scheduleService.CreateAsync(new CreateMaintenanceScheduleDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                Items = [new() { ItemId = item.Id, StartDate = new DateTime(2026, 3, 2), EndDate = new DateTime(2026, 3, 30), Periodicity = MaintenancePeriodicity.Weekly }],
            });

            schedule.ScheduleDetails.Count.ShouldBeGreaterThan(0);
            var oldestDetail = schedule.ScheduleDetails.OrderBy(d => d.ScheduledDate).First();
            oldestDetail.CompletionStatus.ShouldBe("Pending");

            var visit = await visitService.CreateAsync(new CreateMaintenanceVisitDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                VisitDate = oldestDetail.ScheduledDate,
                Purposes = [new() { ItemId = item.Id, WorkDone = "Serviced" }],
                MaintenanceScheduleId = schedule.Id,
            });

            await visitService.SubmitAsync(visit.Id);

            var updatedSchedule = await scheduleService.GetAsync(schedule.Id);
            var updatedOldestDetail = updatedSchedule.ScheduleDetails.OrderBy(d => d.ScheduledDate).First();
            updatedOldestDetail.Id.ShouldBe(oldestDetail.Id);
            updatedOldestDetail.CompletionStatus.ShouldBe("Fully Completed");
            updatedOldestDetail.ActualDate.ShouldBe(oldestDetail.ScheduledDate);

            // The next-oldest detail (if any) must remain untouched.
            if (updatedSchedule.ScheduleDetails.Count > 1)
            {
                updatedSchedule.ScheduleDetails.OrderBy(d => d.ScheduledDate).Skip(1).First().CompletionStatus.ShouldBe("Pending");
            }
        });
    }
}
