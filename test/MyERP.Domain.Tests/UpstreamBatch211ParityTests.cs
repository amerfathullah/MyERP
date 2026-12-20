using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MyERP.Assets.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.HumanResources;
using MyERP.HumanResources.BackgroundJobs;
using MyERP.HumanResources.Entities;
using MyERP.Inventory;
using MyERP.Inventory.BackgroundJobs;
using MyERP.Inventory.Entities;
using MyERP.Maintenance;
using MyERP.Maintenance.BackgroundJobs;
using MyERP.Maintenance.Entities;
using MyERP.Purchasing.Entities;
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
/// Upstream ERPNext parity tests (Batch 211):
/// - UnbilledOrdersNotificationJob evaluates computed PerDelivered/PerReceived/PerBilled in-memory and excludes Closed/Completed orders
/// - CustomerCreditLimitSyncJob honors BypassCreditLimitCheck even when base Customer.CreditLimit &gt; 0 and uses SQL-translatable Contains
/// - AssetMaintenanceAutoLogJob flags pre-existing Planned logs past DueDate as Overdue and persists updates
/// - EmployeeLoanDeductionJob transitions fully repaid loans to FullyRepaid even when no unpaid due installments remain
/// - DeliveryTripNotificationJob honors args.AsOfDate for departure transit trigger and skips UpdateAsync on unmodified trips
/// </summary>
public class UpstreamBatch211ParityTests
{
    [Fact]
    public async Task UnbilledOrdersNotificationJob_ExcludesClosedOrders_AndReportsDeliveredUnbilled()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var company = new Company(companyId, "Acme Sdn Bhd");

        // 1) Submitted SO, 100% delivered, 0% billed -> must be reported
        var openUnbilledSo = new SalesOrder(Guid.NewGuid(), companyId, Guid.NewGuid(), "SO-OPEN-1", DateTime.UtcNow.Date);
        openUnbilledSo.AddItem(itemId, "Widget", 10m, 100m, 0m);
        openUnbilledSo.Submit();
        openUnbilledSo.Items[0].DeliveredQty = 10m;

        // 2) Closed SO, 50% delivered, 0% billed -> Closed must be excluded
        var closedSo = new SalesOrder(Guid.NewGuid(), companyId, Guid.NewGuid(), "SO-CLOSED-1", DateTime.UtcNow.Date);
        closedSo.AddItem(itemId, "Widget", 10m, 100m, 0m);
        closedSo.Submit();
        closedSo.Items[0].DeliveredQty = 5m;
        closedSo.Close();

        // 3) Submitted PO, 100% received, 0% billed -> must be reported
        var openUnbilledPo = new PurchaseOrder(Guid.NewGuid(), companyId, Guid.NewGuid(), "PO-OPEN-1", DateTime.UtcNow.Date);
        openUnbilledPo.AddItem(itemId, "Part", 5m, 50m, 0m);
        openUnbilledPo.Submit();
        openUnbilledPo.Items[0].ReceivedQty = 5m;

        // 4) Closed PO, 50% received, 0% billed -> Closed must be excluded
        var closedPo = new PurchaseOrder(Guid.NewGuid(), companyId, Guid.NewGuid(), "PO-CLOSED-1", DateTime.UtcNow.Date);
        closedPo.AddItem(itemId, "Part", 5m, 50m, 0m);
        closedPo.Submit();
        closedPo.Items[0].ReceivedQty = 2m;
        closedPo.Close();

        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesOrder, object>>[]>())
            .Returns(Task.FromResult(new[] { openUnbilledSo, closedSo }.AsQueryable()));
        var poRepo = Substitute.For<IRepository<PurchaseOrder, Guid>>();
        poRepo.WithDetailsAsync(Arg.Any<Expression<Func<PurchaseOrder, object>>[]>())
            .Returns(Task.FromResult(new[] { openUnbilledPo, closedPo }.AsQueryable()));
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Company?>(company));

        var admin = new IdentityUser(Guid.NewGuid(), "admin", "admin@acme.my");
        admin.SetIsActive(true);
        var userRepo = Substitute.For<IRepository<IdentityUser, Guid>>();
        userRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { admin }.AsQueryable()));

        string? capturedBody = null;
        var emailSender = Substitute.For<IEmailSender>();
        emailSender.SendAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Do<string>(b => capturedBody = b), Arg.Any<bool>(), Arg.Any<AdditionalEmailSendingArgs?>())
            .Returns(Task.CompletedTask);

        var job = new UnbilledOrdersNotificationJob(soRepo, poRepo, companyRepo, userRepo, emailSender, NullLogger<UnbilledOrdersNotificationJob>.Instance);
        await job.ExecuteAsync(new UnbilledOrdersNotificationJobArgs { CompanyId = companyId, AsOfDate = DateTime.UtcNow.Date });

        capturedBody.ShouldNotBeNull();
        capturedBody!.ShouldContain("SO-OPEN-1");
        capturedBody.ShouldNotContain("SO-CLOSED-1");
        capturedBody.ShouldContain("PO-OPEN-1");
        capturedBody.ShouldNotContain("PO-CLOSED-1");
    }

    [Fact]
    public async Task CustomerCreditLimitSyncJob_HonorsBypassCreditLimitCheck_EvenWhenCustomerHasBaseCreditLimit()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);

        var bypassedCustomer = new Customer(Guid.NewGuid(), companyId, "VIP Bypass Co") { CreditLimit = 1000m };
        var normalCustomer = new Customer(Guid.NewGuid(), companyId, "Regular Breached Co") { CreditLimit = 1000m };

        var bypassLimit = new CustomerCreditLimit(Guid.NewGuid(), bypassedCustomer.Id, companyId, 1000m)
        {
            BypassCreditLimitCheck = true,
        };

        var siVip = new SalesInvoice(Guid.NewGuid(), companyId, bypassedCustomer.Id, "SI-VIP", today.AddDays(-5));
        siVip.AddItem(itemId, "Goods", 1m, 5000m, 0m);
        siVip.Submit();
        siVip.Post();

        var siNormal = new SalesInvoice(Guid.NewGuid(), companyId, normalCustomer.Id, "SI-REG", today.AddDays(-5));
        siNormal.AddItem(itemId, "Goods", 1m, 950m, 0m);
        siNormal.Submit();
        siNormal.Post();

        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { bypassedCustomer, normalCustomer }.AsQueryable()));
        var limitRepo = Substitute.For<IRepository<CustomerCreditLimit, Guid>>();
        limitRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { bypassLimit }.AsQueryable()));
        var invRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        invRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { siVip, siNormal }.AsQueryable()));

        var officer = new IdentityUser(Guid.NewGuid(), "credit", "credit@acme.my");
        officer.SetIsActive(true);
        var userRepo = Substitute.For<IRepository<IdentityUser, Guid>>();
        userRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { officer }.AsQueryable()));

        string? capturedBody = null;
        var emailSender = Substitute.For<IEmailSender>();
        emailSender.SendAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Do<string>(b => capturedBody = b), Arg.Any<bool>(), Arg.Any<AdditionalEmailSendingArgs?>())
            .Returns(Task.CompletedTask);

        var job = new CustomerCreditLimitSyncJob(custRepo, limitRepo, invRepo, userRepo, emailSender, NullLogger<CustomerCreditLimitSyncJob>.Instance);
        await job.ExecuteAsync(new CustomerCreditLimitSyncJobArgs { CompanyId = companyId });

        capturedBody.ShouldNotBeNull();
        capturedBody!.ShouldContain("Regular Breached Co");
        capturedBody.ShouldNotContain("VIP Bypass Co");
    }

    [Fact]
    public async Task AssetMaintenanceAutoLogJob_FlagsPreExistingPlannedLogsPastDueDateAsOverdue()
    {
        var companyId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var asOf = new DateTime(2026, 12, 20, 14, 0, 0, DateTimeKind.Utc);

        var maint = new AssetMaintenance(Guid.NewGuid(), companyId, assetId);
        var existingPlannedLog = new AssetMaintenanceLog(
            Guid.NewGuid(), companyId, maint.Id, Guid.NewGuid(), assetId,
            "Quarterly Lubrication", asOf.Date.AddDays(-2), MaintenancePeriodicity.Quarterly);
        existingPlannedLog.Status.ShouldBe(AssetMaintenanceStatus.Planned);

        var maintRepo = Substitute.For<IRepository<AssetMaintenance, Guid>>();
        maintRepo.WithDetailsAsync(Arg.Any<Expression<Func<AssetMaintenance, object>>[]>())
            .Returns(Task.FromResult(new[] { maint }.AsQueryable()));
        var logRepo = Substitute.For<IRepository<AssetMaintenanceLog, Guid>>();
        logRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { existingPlannedLog }.AsQueryable()));
        var assetRepo = Substitute.For<IRepository<Asset, Guid>>();
        assetRepo.FindAsync(assetId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Asset?>(null));

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());

        var job = new AssetMaintenanceAutoLogJob(maintRepo, logRepo, assetRepo, guidGen, NullLogger<AssetMaintenanceAutoLogJob>.Instance);
        await job.ExecuteAsync(new AssetMaintenanceAutoLogJobArgs { CompanyId = companyId, AsOfDate = asOf });

        existingPlannedLog.Status.ShouldBe(AssetMaintenanceStatus.Overdue);
        await logRepo.Received(1).UpdateAsync(existingPlannedLog, Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EmployeeLoanDeductionJob_MarksFullyRepaidLoan_EvenWhenNoUnpaidInstallmentsRemain()
    {
        var companyId = Guid.NewGuid();
        var asOf = new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);

        var loan = new Loan(
            Guid.NewGuid(), companyId, Guid.NewGuid(), "LN-001",
            LoanType.TermLoan, InterestCalculationMethod.FlatRate,
            1000m, 0m, 1);
        loan.Sanction();
        loan.Disburse(asOf.AddMonths(-2), asOf.AddMonths(-1));
        // Mark the single installment paid and set TotalPrincipalRepaid == LoanAmount while status lags at PartiallyRepaid
        loan.RepaymentSchedule.First().IsPaid = true;
        loan.TotalPrincipalRepaid = 1000m;
        typeof(Loan).GetProperty("Status")!.SetValue(loan, LoanStatus.PartiallyRepaid);

        var loanRepo = Substitute.For<IRepository<Loan, Guid>>();
        loanRepo.WithDetailsAsync(Arg.Any<Expression<Func<Loan, object>>[]>())
            .Returns(Task.FromResult(new[] { loan }.AsQueryable()));

        var job = new EmployeeLoanDeductionJob(loanRepo, NullLogger<EmployeeLoanDeductionJob>.Instance);
        await job.ExecuteAsync(new EmployeeLoanDeductionJobArgs { CompanyId = companyId, AsOfDate = asOf });

        loan.Status.ShouldBe(LoanStatus.FullyRepaid);
        await loanRepo.Received(1).UpdateAsync(loan, Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeliveryTripNotificationJob_HonorsAsOfDate_AndSkipsUnmodifiedTripUpdates()
    {
        var companyId = Guid.NewGuid();
        var asOf = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);

        // 1) Trip departing BEFORE args.AsOfDate (even if in the future vs real clock) -> starts transit
        var dueTrip = new DeliveryTrip(Guid.NewGuid(), companyId, "DT-DUE", "DRV-1", "WAA1234", asOf.AddHours(-1))
        {
            EmailNotificationSent = true,
        };
        dueTrip.AddStop("123 Jalan Ampang");
        dueTrip.Schedule();

        // 2) Trip departing AFTER args.AsOfDate with email already sent and unvisited stop -> untouched, no UpdateAsync
        var futureTrip = new DeliveryTrip(Guid.NewGuid(), companyId, "DT-FUTURE", "DRV-2", "WBB5678", asOf.AddHours(4))
        {
            EmailNotificationSent = true,
        };
        futureTrip.AddStop("456 Jalan Tun Razak");
        futureTrip.Schedule();

        var tripRepo = Substitute.For<IRepository<DeliveryTrip, Guid>>();
        tripRepo.WithDetailsAsync(Arg.Any<Expression<Func<DeliveryTrip, object>>[]>())
            .Returns(Task.FromResult(new[] { dueTrip, futureTrip }.AsQueryable()));
        var emailSender = Substitute.For<IEmailSender>();

        var job = new DeliveryTripNotificationJob(tripRepo, emailSender, NullLogger<DeliveryTripNotificationJob>.Instance);
        await job.ExecuteAsync(new DeliveryTripNotificationJobArgs { CompanyId = companyId, AsOfDate = asOf });

        dueTrip.Status.ShouldBe(DeliveryTripStatus.InTransit);
        futureTrip.Status.ShouldBe(DeliveryTripStatus.Scheduled);
        await tripRepo.Received(1).UpdateAsync(dueTrip, Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await tripRepo.DidNotReceive().UpdateAsync(futureTrip, Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }
}
