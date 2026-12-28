using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core.Entities;
using MyERP.HumanResources.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Maintenance.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Maintenance;

public abstract class MaintenanceScheduleAndVisitParityAppServiceTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task Schedule_SubmitAndCancel_UpdatesAndRestoresSerialNoAmcExpiry()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var serialRepo = GetRequiredService<IRepository<SerialNo, Guid>>();
            var scheduleSvc = GetRequiredService<IMaintenanceScheduleAppService>();
            var visitSvc = GetRequiredService<IMaintenanceVisitAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "AMC Parity Co"), autoSave: true);
            var customer = await customerRepo.InsertAsync(new Customer(Guid.NewGuid(), company.Id, "AMC Customer"), autoSave: true);
            var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "AMC-ITEM-1", "AMC Pump", ItemType.Goods), autoSave: true);

            // Delivered serial (WarehouseId == null) with expired warranty
            var serial = new SerialNo(Guid.NewGuid(), item.Id, "SN-AMC-001", company.Id, warehouseId: null)
            {
                CustomerId = customer.Id,
                WarrantyExpiryDate = new DateTime(2025, 12, 31),
                Status = SerialNoStatus.Delivered,
            };
            await serialRepo.InsertAsync(serial, autoSave: true);

            // Schedule 1: 2026-01-01 .. 2026-06-30
            var sched1 = await scheduleSvc.CreateAsync(new CreateMaintenanceScheduleDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                Items = [new() { ItemId = item.Id, SerialNoId = serial.Id, StartDate = new DateTime(2026, 1, 1), EndDate = new DateTime(2026, 6, 30), Periodicity = MaintenancePeriodicity.Quarterly }],
            });
            await scheduleSvc.SubmitAsync(sched1.Id);

            var afterSubmit1 = await serialRepo.GetAsync(serial.Id);
            afterSubmit1.AmcExpiryDate.ShouldBe(new DateTime(2026, 6, 30));

            // Schedule 2 starting after Schedule 1 ends: 2026-07-01 .. 2026-12-31
            var sched2 = await scheduleSvc.CreateAsync(new CreateMaintenanceScheduleDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                Items = [new() { ItemId = item.Id, SerialNoId = serial.Id, StartDate = new DateTime(2026, 7, 1), EndDate = new DateTime(2026, 12, 31), Periodicity = MaintenancePeriodicity.Quarterly }],
            });
            await scheduleSvc.SubmitAsync(sched2.Id);

            var afterSubmit2 = await serialRepo.GetAsync(serial.Id);
            afterSubmit2.AmcExpiryDate.ShouldBe(new DateTime(2026, 12, 31));

            // Cancelling Schedule 2 must restore AMC expiry to Schedule 1's EndDate (2026-06-30)
            await scheduleSvc.CancelAsync(sched2.Id);
            var afterCancel2 = await serialRepo.GetAsync(serial.Id);
            afterCancel2.AmcExpiryDate.ShouldBe(new DateTime(2026, 6, 30));

            // Cancelling Schedule 1 clears AMC expiry to null
            await scheduleSvc.CancelAsync(sched1.Id);
            var afterCancel1 = await serialRepo.GetAsync(serial.Id);
            afterCancel1.AmcExpiryDate.ShouldBeNull();
        });
    }

    [Fact]
    public async Task Schedule_UpdateAndDelete_RegeneratesOnDraftAndBlocksSubmitted()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var scheduleSvc = GetRequiredService<IMaintenanceScheduleAppService>();
            var visitSvc = GetRequiredService<IMaintenanceVisitAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Sched Edit Co"), autoSave: true);
            var item = await GetRequiredService<IRepository<Item, Guid>>().InsertAsync(new Item(Guid.NewGuid(), company.Id, "MNT-PARITY", "Pump", ItemType.Goods), autoSave: true);

            var sched = await scheduleSvc.CreateAsync(new CreateMaintenanceScheduleDto
            {
                CompanyId = company.Id,
                Items = [new() { ItemId = item.Id, StartDate = new DateTime(2026, 1, 1), EndDate = new DateTime(2026, 1, 29), Periodicity = MaintenancePeriodicity.Weekly }],
            });
            sched.ScheduleDetails.Count.ShouldBe(4);

            // Update to 2-week window -> regenerates 2 weekly visits
            var updated = await scheduleSvc.UpdateAsync(sched.Id, new CreateMaintenanceScheduleDto
            {
                CompanyId = company.Id,
                Items = [new() { ItemId = item.Id, StartDate = new DateTime(2026, 1, 1), EndDate = new DateTime(2026, 1, 15), Periodicity = MaintenancePeriodicity.Weekly }],
            });
            updated.ScheduleDetails.Count.ShouldBe(2);

            // Submit blocks further edit and delete
            await scheduleSvc.SubmitAsync(sched.Id);
            await Should.ThrowAsync<BusinessException>(() =>
                scheduleSvc.UpdateAsync(sched.Id, new CreateMaintenanceScheduleDto
                {
                    CompanyId = company.Id,
                    Items = [new() { ItemId = item.Id, StartDate = new DateTime(2026, 1, 1), EndDate = new DateTime(2026, 2, 1), Periodicity = MaintenancePeriodicity.Monthly }],
                }));
            await Should.ThrowAsync<BusinessException>(() => scheduleSvc.DeleteAsync(sched.Id));
        });
    }

    [Fact]
    public async Task Schedule_DuplicateSubmittedForSameSalesOrder_IsBlocked()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var soRepo = GetRequiredService<IRepository<SalesOrder, Guid>>();
            var scheduleSvc = GetRequiredService<IMaintenanceScheduleAppService>();
            var visitSvc = GetRequiredService<IMaintenanceVisitAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "SO Dup Co"), autoSave: true);
            var customer = await customerRepo.InsertAsync(new Customer(Guid.NewGuid(), company.Id, "SO Dup Cust"), autoSave: true);
            var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "SO-DUP-ITEM", "Item", ItemType.Goods), autoSave: true);
            var so = new SalesOrder(Guid.NewGuid(), company.Id, customer.Id, "SO-MS-DUP-1", DateTime.UtcNow.Date);
            so.AddItem(item.Id, "Item", 1, 100, 0);
            await soRepo.InsertAsync(so, autoSave: true);

            var sched1 = await scheduleSvc.CreateAsync(new CreateMaintenanceScheduleDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                SalesOrderId = so.Id,
                Items = [new() { ItemId = item.Id, StartDate = new DateTime(2026, 1, 1), EndDate = new DateTime(2026, 12, 31), Periodicity = MaintenancePeriodicity.Quarterly }],
            });
            await scheduleSvc.SubmitAsync(sched1.Id);

            var ex = await Should.ThrowAsync<BusinessException>(() =>
                scheduleSvc.CreateAsync(new CreateMaintenanceScheduleDto
                {
                    CompanyId = company.Id,
                    CustomerId = customer.Id,
                    SalesOrderId = so.Id,
                    Items = [new() { ItemId = item.Id, StartDate = new DateTime(2026, 1, 1), EndDate = new DateTime(2026, 12, 31), Periodicity = MaintenancePeriodicity.Quarterly }],
                }));
            ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        });
    }

    [Fact]
    public async Task Schedule_Generator_ThrowsWhenEveryDayInRangeIsHoliday()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var holidayRepo = GetRequiredService<IRepository<HolidayList, Guid>>();
            var scheduleSvc = GetRequiredService<IMaintenanceScheduleAppService>();
            var visitSvc = GetRequiredService<IMaintenanceVisitAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "All Holiday Co"), autoSave: true);
            var item = await GetRequiredService<IRepository<Item, Guid>>().InsertAsync(new Item(Guid.NewGuid(), company.Id, "MNT-PARITY", "Pump", ItemType.Goods), autoSave: true);
            var hl = new HolidayList(Guid.NewGuid(), company.Id, "Full Holiday May 2026", 2026);
            for (var d = 1; d <= 10; d++)
            {
                hl.AddHoliday(new Holiday(Guid.NewGuid(), hl.Id, new DateTime(2026, 5, d), $"Hol {d}"));
            }
            await holidayRepo.InsertAsync(hl, autoSave: true);

            var ex = await Should.ThrowAsync<BusinessException>(() =>
                scheduleSvc.CreateAsync(new CreateMaintenanceScheduleDto
                {
                    CompanyId = company.Id,
                    Items = [new() { ItemId = item.Id, StartDate = new DateTime(2026, 5, 1), EndDate = new DateTime(2026, 5, 8), Periodicity = MaintenancePeriodicity.Weekly }],
                }));
            ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
            (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("holiday");
        });
    }

    [Fact]
    public async Task Visit_ScheduleDetailLifecycle_PartialCompleteCompleteAndCancelSync()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
            var scheduleSvc = GetRequiredService<IMaintenanceScheduleAppService>();
            var visitSvc = GetRequiredService<IMaintenanceVisitAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Visit Sync Co"), autoSave: true);
            var item = await GetRequiredService<IRepository<Item, Guid>>().InsertAsync(new Item(Guid.NewGuid(), company.Id, "MNT-PARITY", "Pump", ItemType.Goods), autoSave: true);
            var customer = await customerRepo.InsertAsync(new Customer(Guid.NewGuid(), company.Id, "Visit Sync Cust"), autoSave: true);

            var sched = await scheduleSvc.CreateAsync(new CreateMaintenanceScheduleDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                Items = [new() { ItemId = item.Id, StartDate = new DateTime(2026, 4, 1), EndDate = new DateTime(2026, 4, 29), Periodicity = MaintenancePeriodicity.Weekly }],
            });
            await scheduleSvc.SubmitAsync(sched.Id);

            var detailId = sched.ScheduleDetails.OrderBy(d => d.ScheduledDate).First().Id;

            // Out-of-range visit date rejected for linked schedule row
            await Should.ThrowAsync<BusinessException>(() =>
                visitSvc.CreateAsync(new CreateMaintenanceVisitDto
                {
                    CompanyId = company.Id,
                    CustomerId = customer.Id,
                    VisitDate = new DateTime(2026, 6, 1),
                    MaintenanceType = 0,
                    MaintenanceScheduleId = sched.Id,
                    MaintenanceScheduleDetailId = detailId,
                    Purposes = [new CreateMaintenanceVisitPurposeDto { ItemId = item.Id, WorkDone = "Inspect" }],
                }));

            // Visit 1 (morning): Partially Complete -> detail becomes Partially Completed
            var v1 = await visitSvc.CreateAsync(new CreateMaintenanceVisitDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                VisitDate = new DateTime(2026, 4, 8),
                VisitTime = "09:00",
                MaintenanceType = 0,
                MaintenanceScheduleId = sched.Id,
                MaintenanceScheduleDetailId = detailId,
                CustomerFeedback = "Pending spare seal",
                Purposes = [new CreateMaintenanceVisitPurposeDto { ItemId = item.Id, WorkDone = "Initial inspection" }],
            });
            await visitSvc.PartiallyCompleteAsync(v1.Id);

            var afterPartial = await scheduleSvc.GetAsync(sched.Id);
            var rowAfterPartial = afterPartial.ScheduleDetails.First(d => d.Id == detailId);
            rowAfterPartial.CompletionStatus.ShouldBe("Partially Completed");
            rowAfterPartial.Status.ShouldNotBe(1);
            rowAfterPartial.ActualDate.ShouldBe(new DateTime(2026, 4, 8));

            // Visit 2 (afternoon same day): Complete -> detail becomes Fully Completed
            var v2 = await visitSvc.CreateAsync(new CreateMaintenanceVisitDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                VisitDate = new DateTime(2026, 4, 8),
                VisitTime = "15:00",
                MaintenanceType = 0,
                MaintenanceScheduleId = sched.Id,
                MaintenanceScheduleDetailId = detailId,
                Purposes = [new CreateMaintenanceVisitPurposeDto { ItemId = item.Id, WorkDone = "Replaced seal" }],
            });
            await visitSvc.SubmitAsync(v2.Id);

            var afterComplete = await scheduleSvc.GetAsync(sched.Id);
            var rowAfterComplete = afterComplete.ScheduleDetails.First(d => d.Id == detailId);
            rowAfterComplete.CompletionStatus.ShouldBe("Fully Completed");
            rowAfterComplete.Status.ShouldBe(1);

            // Cancelling earlier visit (09:00) while later visit (15:00) is active must throw MyERP:14002
            var orderEx = await Should.ThrowAsync<BusinessException>(() => visitSvc.CancelAsync(v1.Id));
            orderEx.Code.ShouldBe("MyERP:14002");

            // Cancel Visit 2 first -> detail reverts to Partially Completed (from Visit 1)
            await visitSvc.CancelAsync(v2.Id);
            var afterCancel2 = await scheduleSvc.GetAsync(sched.Id);
            var rowAfterCancel2 = afterCancel2.ScheduleDetails.First(d => d.Id == detailId);
            rowAfterCancel2.CompletionStatus.ShouldBe("Partially Completed");
            rowAfterCancel2.Status.ShouldNotBe(1);

            // Cancel Visit 1 -> detail reverts to Pending with null ActualDate
            await visitSvc.CancelAsync(v1.Id);
            var afterCancel1 = await scheduleSvc.GetAsync(sched.Id);
            var rowAfterCancel1 = afterCancel1.ScheduleDetails.First(d => d.Id == detailId);
            rowAfterCancel1.CompletionStatus.ShouldBe("Pending");
            rowAfterCancel1.Status.ShouldNotBe(1);
            rowAfterCancel1.ActualDate.ShouldBeNull();
        });
    }

    [Fact]
    public async Task Visit_UpdateVisitAsync_ReplacesPurposesAndPreservesFeedback()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var scheduleSvc = GetRequiredService<IMaintenanceScheduleAppService>();
            var visitSvc = GetRequiredService<IMaintenanceVisitAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Visit Update Co"), autoSave: true);
            var customer = await GetRequiredService<IRepository<Customer, Guid>>().InsertAsync(new Customer(Guid.NewGuid(), company.Id, "Parity Customer"), autoSave: true);
            var item = await GetRequiredService<IRepository<Item, Guid>>().InsertAsync(new Item(Guid.NewGuid(), company.Id, "MNT-PARITY", "Pump", ItemType.Goods), autoSave: true);

            var created = await visitSvc.CreateAsync(new CreateMaintenanceVisitDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                VisitDate = new DateTime(2026, 4, 10),
                MaintenanceType = 1,
                Purposes = [new CreateMaintenanceVisitPurposeDto { ItemId = item.Id, WorkDone = "Old work" }],
            });

            var updated = await visitSvc.UpdateAsync(created.Id, new CreateMaintenanceVisitDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                VisitDate = new DateTime(2026, 4, 11),
                VisitTime = "11:30",
                MaintenanceType = 2,
                CustomerFeedback = "Fast response",
                Purposes =
                [
                    new CreateMaintenanceVisitPurposeDto { ItemId = item.Id, WorkDone = "Replaced motor", WorkDetails = "Model X2" },
                    new CreateMaintenanceVisitPurposeDto { ItemId = item.Id, WorkDone = "Tested load" },
                ],
            });

            updated.MaintenanceType.ShouldBe(2);
            updated.VisitTime.ShouldBe("11:30");
            updated.CustomerFeedback.ShouldBe("Fast response");
            updated.Purposes.Count.ShouldBe(2);
            updated.Purposes.Select(p => p.WorkDone).ShouldContain("Replaced motor");
            updated.Purposes.Select(p => p.WorkDone).ShouldContain("Tested load");
        });
    }

    [Fact]
    public async Task Visit_WarrantyClaim_SupersededByCompletedVisit_DoesNotReopenOnPartialCancel()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
            var claimRepo = GetRequiredService<IRepository<WarrantyClaim, Guid>>();
            var scheduleSvc = GetRequiredService<IMaintenanceScheduleAppService>();
            var visitSvc = GetRequiredService<IMaintenanceVisitAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "WC Supersede Co"), autoSave: true);
            var customer = await customerRepo.InsertAsync(new Customer(Guid.NewGuid(), company.Id, "WC Cust"), autoSave: true);
            var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "WC-ITM-1", "Compressor", ItemType.Goods), autoSave: true);
            var claim = await claimRepo.InsertAsync(
                new WarrantyClaim(Guid.NewGuid(), company.Id, customer.Id, item.Id, new DateTime(2026, 5, 1))
                {
                    ClaimNumber = "WC-SUPER-1",
                    Complaint = "Noise from compressor",
                },
                autoSave: true);

            // Visit 1 (completed on May 2) closes the claim
            var v1 = await visitSvc.CreateAsync(new CreateMaintenanceVisitDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                WarrantyClaimId = claim.Id,
                VisitDate = new DateTime(2026, 5, 2),
                MaintenanceType = 2,
                Purposes = [new CreateMaintenanceVisitPurposeDto { ItemId = item.Id, WorkDone = "Replaced bearing" }],
            });
            await visitSvc.SubmitAsync(v1.Id);

            var closedClaim = await claimRepo.GetAsync(claim.Id);
            closedClaim.Status.ShouldBe(WarrantyClaimStatus.Closed);

            // Visit 2 (later partial visit on May 3) cancelled -> claim must stay Closed!
            var v2 = await visitSvc.CreateAsync(new CreateMaintenanceVisitDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                WarrantyClaimId = claim.Id,
                VisitDate = new DateTime(2026, 5, 3),
                MaintenanceType = 2,
                Purposes = [new CreateMaintenanceVisitPurposeDto { ItemId = item.Id, WorkDone = "Follow-up noise check" }],
            });
            await visitSvc.PartiallyCompleteAsync(v2.Id);
            await visitSvc.CancelAsync(v2.Id);

            var claimAfterCancel = await claimRepo.GetAsync(claim.Id);
            claimAfterCancel.Status.ShouldBe(WarrantyClaimStatus.Closed);
        });
    }
}
