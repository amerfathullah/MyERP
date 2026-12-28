using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Assets;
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
            var maintenanceSvc = GetRequiredService<IMaintenanceAppService>();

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
            var sched1 = await maintenanceSvc.CreateScheduleAsync(new Assets.CreateMaintenanceScheduleDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                ItemId = item.Id,
                SerialNoId = serial.Id,
                StartDate = new DateTime(2026, 1, 1),
                EndDate = new DateTime(2026, 6, 30),
                Periodicity = "Quarterly",
            });
            await maintenanceSvc.SubmitScheduleAsync(sched1.Id);

            var afterSubmit1 = await serialRepo.GetAsync(serial.Id);
            afterSubmit1.AmcExpiryDate.ShouldBe(new DateTime(2026, 6, 30));

            // Schedule 2 starting after Schedule 1 ends: 2026-07-01 .. 2026-12-31
            var sched2 = await maintenanceSvc.CreateScheduleAsync(new Assets.CreateMaintenanceScheduleDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                ItemId = item.Id,
                SerialNoId = serial.Id,
                StartDate = new DateTime(2026, 7, 1),
                EndDate = new DateTime(2026, 12, 31),
                Periodicity = "Quarterly",
            });
            await maintenanceSvc.SubmitScheduleAsync(sched2.Id);

            var afterSubmit2 = await serialRepo.GetAsync(serial.Id);
            afterSubmit2.AmcExpiryDate.ShouldBe(new DateTime(2026, 12, 31));

            // Cancelling Schedule 2 must restore AMC expiry to Schedule 1's EndDate (2026-06-30)
            await maintenanceSvc.CancelScheduleAsync(sched2.Id);
            var afterCancel2 = await serialRepo.GetAsync(serial.Id);
            afterCancel2.AmcExpiryDate.ShouldBe(new DateTime(2026, 6, 30));

            // Cancelling Schedule 1 clears AMC expiry to null
            await maintenanceSvc.CancelScheduleAsync(sched1.Id);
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
            var maintenanceSvc = GetRequiredService<IMaintenanceAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Sched Edit Co"), autoSave: true);

            var sched = await maintenanceSvc.CreateScheduleAsync(new Assets.CreateMaintenanceScheduleDto
            {
                CompanyId = company.Id,
                StartDate = new DateTime(2026, 1, 1),
                EndDate = new DateTime(2026, 1, 29),
                Periodicity = "Weekly",
            });
            sched.Details.Length.ShouldBe(4);

            // Update to 2-week window -> regenerates 2 weekly visits
            var updated = await maintenanceSvc.UpdateScheduleAsync(sched.Id, new Assets.CreateMaintenanceScheduleDto
            {
                CompanyId = company.Id,
                StartDate = new DateTime(2026, 1, 1),
                EndDate = new DateTime(2026, 1, 15),
                Periodicity = "Weekly",
            });
            updated.Details.Length.ShouldBe(2);

            // Submit blocks further edit and delete
            await maintenanceSvc.SubmitScheduleAsync(sched.Id);
            await Should.ThrowAsync<BusinessException>(() =>
                maintenanceSvc.UpdateScheduleAsync(sched.Id, new Assets.CreateMaintenanceScheduleDto
                {
                    CompanyId = company.Id,
                    StartDate = new DateTime(2026, 1, 1),
                    EndDate = new DateTime(2026, 2, 1),
                    Periodicity = "Monthly",
                }));
            await Should.ThrowAsync<BusinessException>(() => maintenanceSvc.DeleteScheduleAsync(sched.Id));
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
            var maintenanceSvc = GetRequiredService<IMaintenanceAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "SO Dup Co"), autoSave: true);
            var customer = await customerRepo.InsertAsync(new Customer(Guid.NewGuid(), company.Id, "SO Dup Cust"), autoSave: true);
            var item = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, "SO-DUP-ITEM", "Item", ItemType.Goods), autoSave: true);
            var so = new SalesOrder(Guid.NewGuid(), company.Id, customer.Id, "SO-MS-DUP-1", DateTime.UtcNow.Date);
            so.AddItem(item.Id, "Item", 1, 100, 0);
            await soRepo.InsertAsync(so, autoSave: true);

            var sched1 = await maintenanceSvc.CreateScheduleAsync(new Assets.CreateMaintenanceScheduleDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                ItemId = item.Id,
                SalesOrderId = so.Id,
                StartDate = new DateTime(2026, 1, 1),
                EndDate = new DateTime(2026, 12, 31),
                Periodicity = "Quarterly",
            });
            await maintenanceSvc.SubmitScheduleAsync(sched1.Id);

            var ex = await Should.ThrowAsync<BusinessException>(() =>
                maintenanceSvc.CreateScheduleAsync(new Assets.CreateMaintenanceScheduleDto
                {
                    CompanyId = company.Id,
                    CustomerId = customer.Id,
                    ItemId = item.Id,
                    SalesOrderId = so.Id,
                    StartDate = new DateTime(2026, 1, 1),
                    EndDate = new DateTime(2026, 12, 31),
                    Periodicity = "Quarterly",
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
            var maintenanceSvc = GetRequiredService<IMaintenanceAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "All Holiday Co"), autoSave: true);
            var hl = new HolidayList(Guid.NewGuid(), company.Id, "Full Holiday May 2026", 2026);
            for (var d = 1; d <= 10; d++)
            {
                hl.AddHoliday(new Holiday(Guid.NewGuid(), hl.Id, new DateTime(2026, 5, d), $"Hol {d}"));
            }
            await holidayRepo.InsertAsync(hl, autoSave: true);

            var ex = await Should.ThrowAsync<BusinessException>(() =>
                maintenanceSvc.CreateScheduleAsync(new Assets.CreateMaintenanceScheduleDto
                {
                    CompanyId = company.Id,
                    StartDate = new DateTime(2026, 5, 1),
                    EndDate = new DateTime(2026, 5, 8),
                    Periodicity = "Weekly",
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
            var maintenanceSvc = GetRequiredService<IMaintenanceAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Visit Sync Co"), autoSave: true);
            var customer = await customerRepo.InsertAsync(new Customer(Guid.NewGuid(), company.Id, "Visit Sync Cust"), autoSave: true);

            var sched = await maintenanceSvc.CreateScheduleAsync(new Assets.CreateMaintenanceScheduleDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                StartDate = new DateTime(2026, 4, 1),
                EndDate = new DateTime(2026, 4, 29),
                Periodicity = "Weekly",
            });
            await maintenanceSvc.SubmitScheduleAsync(sched.Id);

            var detailId = sched.Details.OrderBy(d => d.ScheduledDate).First().Id;

            // Out-of-range visit date rejected for linked schedule row
            await Should.ThrowAsync<BusinessException>(() =>
                maintenanceSvc.CreateVisitAsync(new Assets.CreateMaintenanceVisitDto
                {
                    CompanyId = company.Id,
                    CustomerId = customer.Id,
                    VisitDate = new DateTime(2026, 6, 1),
                    MaintenanceType = "Scheduled",
                    MaintenanceScheduleId = sched.Id,
                    MaintenanceScheduleDetailId = detailId,
                    Purposes = [new Assets.CreateMaintenanceVisitPurposeDto { WorkDone = "Inspect" }],
                }));

            // Visit 1 (morning): Partially Complete -> detail becomes Partially Completed
            var v1 = await maintenanceSvc.CreateVisitAsync(new Assets.CreateMaintenanceVisitDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                VisitDate = new DateTime(2026, 4, 8),
                VisitTime = "09:00",
                MaintenanceType = "Scheduled",
                MaintenanceScheduleId = sched.Id,
                MaintenanceScheduleDetailId = detailId,
                CustomerFeedback = "Pending spare seal",
                Purposes = [new Assets.CreateMaintenanceVisitPurposeDto { WorkDone = "Initial inspection" }],
            });
            await maintenanceSvc.PartiallyCompleteVisitAsync(v1.Id);

            var afterPartial = await maintenanceSvc.GetScheduleAsync(sched.Id);
            var rowAfterPartial = afterPartial.Details.First(d => d.Id == detailId);
            rowAfterPartial.CompletionStatus.ShouldBe("Partially Completed");
            rowAfterPartial.IsCompleted.ShouldBeFalse();
            rowAfterPartial.ActualDate.ShouldBe(new DateTime(2026, 4, 8));

            // Visit 2 (afternoon same day): Complete -> detail becomes Fully Completed
            var v2 = await maintenanceSvc.CreateVisitAsync(new Assets.CreateMaintenanceVisitDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                VisitDate = new DateTime(2026, 4, 8),
                VisitTime = "15:00",
                MaintenanceType = "Scheduled",
                MaintenanceScheduleId = sched.Id,
                MaintenanceScheduleDetailId = detailId,
                Purposes = [new Assets.CreateMaintenanceVisitPurposeDto { WorkDone = "Replaced seal" }],
            });
            await maintenanceSvc.CompleteVisitAsync(v2.Id);

            var afterComplete = await maintenanceSvc.GetScheduleAsync(sched.Id);
            var rowAfterComplete = afterComplete.Details.First(d => d.Id == detailId);
            rowAfterComplete.CompletionStatus.ShouldBe("Fully Completed");
            rowAfterComplete.IsCompleted.ShouldBeTrue();

            // Cancelling earlier visit (09:00) while later visit (15:00) is active must throw MyERP:14002
            var orderEx = await Should.ThrowAsync<BusinessException>(() => maintenanceSvc.CancelVisitAsync(v1.Id));
            orderEx.Code.ShouldBe("MyERP:14002");

            // Cancel Visit 2 first -> detail reverts to Partially Completed (from Visit 1)
            await maintenanceSvc.CancelVisitAsync(v2.Id);
            var afterCancel2 = await maintenanceSvc.GetScheduleAsync(sched.Id);
            var rowAfterCancel2 = afterCancel2.Details.First(d => d.Id == detailId);
            rowAfterCancel2.CompletionStatus.ShouldBe("Partially Completed");
            rowAfterCancel2.IsCompleted.ShouldBeFalse();

            // Cancel Visit 1 -> detail reverts to Pending with null ActualDate
            await maintenanceSvc.CancelVisitAsync(v1.Id);
            var afterCancel1 = await maintenanceSvc.GetScheduleAsync(sched.Id);
            var rowAfterCancel1 = afterCancel1.Details.First(d => d.Id == detailId);
            rowAfterCancel1.CompletionStatus.ShouldBe("Pending");
            rowAfterCancel1.IsCompleted.ShouldBeFalse();
            rowAfterCancel1.ActualDate.ShouldBeNull();
        });
    }

    [Fact]
    public async Task Visit_UpdateVisitAsync_ReplacesPurposesAndPreservesFeedback()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var maintenanceSvc = GetRequiredService<IMaintenanceAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Visit Update Co"), autoSave: true);

            var created = await maintenanceSvc.CreateVisitAsync(new Assets.CreateMaintenanceVisitDto
            {
                CompanyId = company.Id,
                VisitDate = new DateTime(2026, 4, 10),
                MaintenanceType = "Unscheduled",
                Purposes = [new Assets.CreateMaintenanceVisitPurposeDto { WorkDone = "Old work" }],
            });

            var updated = await maintenanceSvc.UpdateVisitAsync(created.Id, new Assets.CreateMaintenanceVisitDto
            {
                CompanyId = company.Id,
                VisitDate = new DateTime(2026, 4, 11),
                VisitTime = "11:30",
                MaintenanceType = "Breakdown",
                CustomerFeedback = "Fast response",
                Purposes =
                [
                    new Assets.CreateMaintenanceVisitPurposeDto { WorkDone = "Replaced motor", WorkDetails = "Model X2" },
                    new Assets.CreateMaintenanceVisitPurposeDto { WorkDone = "Tested load" },
                ],
            });

            updated.MaintenanceType.ShouldBe("Breakdown");
            updated.VisitTime.ShouldBe("11:30");
            updated.CustomerFeedback.ShouldBe("Fast response");
            updated.Purposes.Length.ShouldBe(2);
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
            var maintenanceSvc = GetRequiredService<IMaintenanceAppService>();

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
            var v1 = await maintenanceSvc.CreateVisitAsync(new Assets.CreateMaintenanceVisitDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                WarrantyClaimId = claim.Id,
                VisitDate = new DateTime(2026, 5, 2),
                MaintenanceType = "Breakdown",
                Purposes = [new Assets.CreateMaintenanceVisitPurposeDto { ItemId = item.Id, WorkDone = "Replaced bearing" }],
            });
            await maintenanceSvc.CompleteVisitAsync(v1.Id);

            var closedClaim = await claimRepo.GetAsync(claim.Id);
            closedClaim.Status.ShouldBe(WarrantyClaimStatus.Closed);

            // Visit 2 (later partial visit on May 3) cancelled -> claim must stay Closed!
            var v2 = await maintenanceSvc.CreateVisitAsync(new Assets.CreateMaintenanceVisitDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                WarrantyClaimId = claim.Id,
                VisitDate = new DateTime(2026, 5, 3),
                MaintenanceType = "Breakdown",
                Purposes = [new Assets.CreateMaintenanceVisitPurposeDto { ItemId = item.Id, WorkDone = "Follow-up noise check" }],
            });
            await maintenanceSvc.PartiallyCompleteVisitAsync(v2.Id);
            await maintenanceSvc.CancelVisitAsync(v2.Id);

            var claimAfterCancel = await claimRepo.GetAsync(claim.Id);
            claimAfterCancel.Status.ShouldBe(WarrantyClaimStatus.Closed);
        });
    }
}
