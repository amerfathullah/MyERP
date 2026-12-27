using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MyERP.Core;
using MyERP.HumanResources.BackgroundJobs;
using MyERP.HumanResources.Entities;
using MyERP.Inventory.BackgroundJobs;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Sales;
using MyERP.Sales.BackgroundJobs;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Emailing;
using Volo.Abp.Guids;
using Volo.Abp.Identity;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext &amp; Malaysia compliance parity tests (Batch 216):
/// - PayrollStatutoryRemittanceReminderJob queries GetQueryableAsync (avoiding ignored Deductions nav) and skips zero-statutory payrolls
/// - StockReservationAutoCancelJob releases remaining Bin.ReservedQty when auto-cancelling stale reservations
/// - LeaveAutoAllocationJob skips future joiners / pre-year resignations and starts mid-year joiners on DateOfJoining
/// - AutoDunningJob loads OverduePayments once and counts overdue days from last paid dunning date (ERPNext PR #71704)
/// </summary>
public class UpstreamBatch216ParityTests
{
    [Fact]
    public async Task PayrollStatutoryRemittanceReminderJob_UsesQueryableAndSkipsZeroStatutoryDeductions()
    {
        var companyId = Guid.NewGuid();
        var asOf = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);
        var prevStart = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        var prevEnd = new DateTime(2026, 11, 30, 0, 0, 0, DateTimeKind.Utc);

        // Slip with only a non-statutory deduction (e.g. uniform) -> must NOT send statutory remittance email
        var nonStatSlip = new SalarySlip(Guid.NewGuid(), companyId, Guid.NewGuid(), prevStart, prevEnd, prevEnd);
        nonStatSlip.AddEarning(Guid.NewGuid(), "Basic", 3000m);
        nonStatSlip.AddDeduction(Guid.NewGuid(), "Uniform", 50m, isStatutory: false);
        nonStatSlip.Submit();

        var slipRepo = Substitute.For<IRepository<SalarySlip, Guid>>();
        slipRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { nonStatSlip }.AsQueryable()));
        slipRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalarySlip, object>>[]>())
            .Returns<IQueryable<SalarySlip>>(_ => throw new InvalidOperationException("Must not include ignored Deductions property"));

        var user = new IdentityUser(Guid.NewGuid(), "hr", "hr@company.my");
        user.SetIsActive(true);
        var userRepo = Substitute.For<IRepository<IdentityUser, Guid>>();
        userRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { user }.AsQueryable()));

        var emailSender = Substitute.For<IEmailSender>();

        var job = new PayrollStatutoryRemittanceReminderJob(
            slipRepo, userRepo, emailSender, NullLogger<PayrollStatutoryRemittanceReminderJob>.Instance);

        await job.ExecuteAsync(new PayrollStatutoryRemittanceReminderJobArgs { CompanyId = companyId, AsOfDate = asOf });

        await emailSender.DidNotReceive().SendAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<AdditionalEmailSendingArgs?>());

        // Now add a statutory EPF deduction slip -> reminder must be sent once
        var statSlip = new SalarySlip(Guid.NewGuid(), companyId, Guid.NewGuid(), prevStart, prevEnd, prevEnd);
        statSlip.AddEarning(Guid.NewGuid(), "Basic", 4000m);
        statSlip.AddDeduction(Guid.NewGuid(), "EPF", 440m, isStatutory: true);
        statSlip.Submit();
        slipRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { nonStatSlip, statSlip }.AsQueryable()));

        await job.ExecuteAsync(new PayrollStatutoryRemittanceReminderJobArgs { CompanyId = companyId, AsOfDate = asOf });

        await emailSender.Received(1).SendAsync(
            "hr@company.my",
            Arg.Is<string>(s => s.Contains("440.00")),
            Arg.Is<string>(b => b.Contains("EPF")),
            true,
            Arg.Any<AdditionalEmailSendingArgs?>());
    }

    [Fact]
    public async Task StockReservationAutoCancelJob_ReleasesBinReservedQtyOnCancel()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var soId = Guid.NewGuid();

        // Cancelled Sales Order with an active reservation of 10 (3 delivered, 7 still reserved)
        var so = new SalesOrder(soId, companyId, Guid.NewGuid(), "SO-216", DateTime.UtcNow.Date);
        so.AddItem(itemId, "Widget", 10m, 25m, 0m);
        so.Submit();
        so.Cancel();

        var reservation = new StockReservationEntry(
            Guid.NewGuid(), companyId, itemId, warehouseId, "SalesOrder", soId, 10m, voucherQty: 10m);
        reservation.Submit();
        reservation.RecordDelivery(3m); // AvailableQty == 7

        var resRepo = Substitute.For<IRepository<StockReservationEntry, Guid>>();
        resRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { reservation }.AsQueryable()));
        resRepo.UpdateAsync(Arg.Any<StockReservationEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<StockReservationEntry>()));

        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesOrder, object>>[]>())
            .Returns(Task.FromResult(new[] { so }.AsQueryable()));

        var binService = Substitute.ForPartsOf<BinService>(Substitute.For<IRepository<Bin, Guid>>());
        binService.UpdateReservedQtyAsync(itemId, warehouseId, -7m, Arg.Any<Guid?>())
            .Returns(Task.CompletedTask);

        var job = new StockReservationAutoCancelJob(
            resRepo, soRepo, binService, NullLogger<StockReservationAutoCancelJob>.Instance);

        await job.ExecuteAsync(new StockReservationAutoCancelJobArgs { CompanyId = companyId });

        reservation.Status.ShouldBe(DocumentStatus.Cancelled);
        await binService.Received(1).UpdateReservedQtyAsync(itemId, warehouseId, -7m, Arg.Any<Guid?>());
    }

    [Fact]
    public async Task LeaveAutoAllocationJob_RespectsJoiningAndResignationDates()
    {
        var companyId = Guid.NewGuid();
        var asOf = new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc);

        var midYearJoiner = new Employee(Guid.NewGuid(), companyId, "EMP-MID", "Mid")
        {
            DateOfJoining = new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc),
        };
        var futureJoiner = new Employee(Guid.NewGuid(), companyId, "EMP-FUT", "Future")
        {
            DateOfJoining = new DateTime(2027, 2, 1, 0, 0, 0, DateTimeKind.Utc),
        };
        var alreadyResigned = new Employee(Guid.NewGuid(), companyId, "EMP-OLD", "Former")
        {
            DateOfJoining = new DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            DateOfResignation = new DateTime(2025, 11, 30, 0, 0, 0, DateTimeKind.Utc),
        };

        var annualLeave = new LeaveType(Guid.NewGuid(), "Annual Leave", 14m) { IsActive = true };

        var empRepo = Substitute.For<IRepository<Employee, Guid>>();
        empRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { midYearJoiner, futureJoiner, alreadyResigned }.AsQueryable()));

        var ltRepo = Substitute.For<IRepository<LeaveType, Guid>>();
        ltRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { annualLeave }.AsQueryable()));

        var inserted = new List<LeaveAllocation>();
        var allocRepo = Substitute.For<IRepository<LeaveAllocation, Guid>>();
        allocRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<LeaveAllocation>().AsQueryable()));
        allocRepo.InsertAsync(Arg.Do<LeaveAllocation>(a => inserted.Add(a)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<LeaveAllocation>()));

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());

        var job = new LeaveAutoAllocationJob(
            empRepo, ltRepo, allocRepo, guidGen, NullLogger<LeaveAutoAllocationJob>.Instance);

        await job.ExecuteAsync(new LeaveAutoAllocationJobArgs { CompanyId = companyId, AsOfDate = asOf });

        inserted.Count.ShouldBe(1);
        inserted[0].EmployeeId.ShouldBe(midYearJoiner.Id);
        inserted[0].FromDate.ShouldBe(new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public async Task AutoDunningJob_ChargesInterestFromLastPaidDunning_Pr71704()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);
        var dueDate = today.AddDays(-40);
        var lastPaidDunningDate = today.AddDays(-12);

        var si = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-216-DUN", dueDate.AddDays(-30))
        {
            DueDate = dueDate,
        };
        si.AddItem(itemId, "Service", 1m, 500m, 0m);
        si.Submit();
        si.Post();

        // Resolved (Completed) prior paid dunning from 12 days ago -> new dunning must be Level 2 and charge interest from that notice on
        var paidDunning = new Dunning(Guid.NewGuid(), companyId, customerId, lastPaidDunningDate, 1)
        {
            DunningFee = 50m,
            InterestAmount = 10m,
        };
        paidDunning.AddOverduePayment(si.Id, 500m, dueDate, 28);
        paidDunning.Submit();
        paidDunning.RecordDunningPayment(60m);
        paidDunning.Resolve();

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { si }.AsQueryable()));

        var inserted = new List<Dunning>();
        var dunningRepo = Substitute.For<IRepository<Dunning, Guid>>();
        dunningRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { paidDunning }.AsQueryable()));
        dunningRepo.InsertAsync(Arg.Do<Dunning>(d => inserted.Add(d)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<Dunning>()));

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());

        var job = new AutoDunningJob(
            DunningTestFactory.CreateDraftService(dunningRepo, siRepo),
            dunningRepo,
            NullLogger<AutoDunningJob>.Instance);
        await job.ExecuteAsync(new AutoDunningJobArgs { CompanyId = companyId, AsOfDate = today });

        inserted.Count.ShouldBe(1);
        inserted[0].DunningLevel.ShouldBe(2);
        inserted[0].OverduePayments.Single().OverdueDays.ShouldBe(40);
        inserted[0].OverduePayments.Single().InterestFrom.ShouldBe(lastPaidDunningDate);
    }
}
