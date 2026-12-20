using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MyERP.Accounting.BackgroundJobs;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.CRM;
using MyERP.CRM.BackgroundJobs;
using MyERP.CRM.Entities;
using MyERP.HumanResources.BackgroundJobs;
using MyERP.HumanResources.Entities;
using MyERP.Notification.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.BackgroundJobs;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using MyERP.Support;
using MyERP.Support.BackgroundJobs;
using MyERP.Support.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.Identity;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 210):
/// - IssueAutoCloseJob honors per-company SupportSettings.CloseIssueAfterDays and disables auto-close when null or &lt;= 0
/// - ExpenseClaimPaymentStatusJob sums only Posted PaymentEntry references (excludes Draft and Cancelled payments)
/// - PaymentReminderJob scopes reminder cooldown per party/invoice, applies cooldown to PurchaseInvoice, and stamps TenantId
/// - ContractStatusUpdateJob loads FulfilmentChecklist via WithDetailsAsync and normalizes AsOfDate to date boundary
/// - SubscriptionBillingJob loads Plans via WithDetailsAsync, honors CancelAtPeriodEnd, and initializes Period 1 without double-billing
/// </summary>
public class UpstreamBatch210ParityTests
{
    [Fact]
    public async Task IssueAutoCloseJob_HonorsSupportSettings_AndDisablesWhenZeroOrNull()
    {
        var companyDisabled = Guid.NewGuid();
        var companyCustom = Guid.NewGuid();
        var asOf = new DateTime(2026, 12, 20, 14, 30, 0, DateTimeKind.Utc);

        // Company 1: SupportSettings.CloseIssueAfterDays == 0 -> auto-close disabled
        var issueDisabled = new Issue(Guid.NewGuid(), companyDisabled, "Disabled auto-close ticket");
        issueDisabled.Reply();
        typeof(Issue).GetProperty("CreationTime")!.SetValue(issueDisabled, asOf.Date.AddDays(-30));

        // Company 2: SupportSettings.CloseIssueAfterDays == 3 -> 4-day-old replied ticket closes, 2-day-old stays Replied
        var staleIssue = new Issue(Guid.NewGuid(), companyCustom, "Stale ticket");
        staleIssue.Reply();
        typeof(Issue).GetProperty("CreationTime")!.SetValue(staleIssue, asOf.Date.AddDays(-4));

        var recentIssue = new Issue(Guid.NewGuid(), companyCustom, "Recent ticket");
        recentIssue.Reply();
        typeof(Issue).GetProperty("CreationTime")!.SetValue(recentIssue, asOf.Date.AddDays(-2));

        var settingsDisabled = new SupportSettings(Guid.NewGuid(), companyDisabled) { CloseIssueAfterDays = 0 };
        var settingsCustom = new SupportSettings(Guid.NewGuid(), companyCustom) { CloseIssueAfterDays = 3 };

        var issueRepo = Substitute.For<IRepository<Issue, Guid>>();
        issueRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { issueDisabled, staleIssue, recentIssue }.AsQueryable()));
        var settingsRepo = Substitute.For<IRepository<SupportSettings, Guid>>();
        settingsRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { settingsDisabled, settingsCustom }.AsQueryable()));

        var job = new IssueAutoCloseJob(issueRepo, settingsRepo, NullLogger<IssueAutoCloseJob>.Instance);

        await job.ExecuteAsync(new IssueAutoCloseJobArgs { CompanyId = companyDisabled, AsOfDate = asOf });
        issueDisabled.Status.ShouldBe(IssueStatus.Replied);

        await job.ExecuteAsync(new IssueAutoCloseJobArgs { CompanyId = companyCustom, AsOfDate = asOf });
        staleIssue.Status.ShouldBe(IssueStatus.Closed);
        recentIssue.Status.ShouldBe(IssueStatus.Replied);
    }

    [Fact]
    public async Task ExpenseClaimPaymentStatusJob_CountsOnlyPostedPaymentEntries()
    {
        var companyId = Guid.NewGuid();
        var otherCompanyId = Guid.NewGuid();
        var employeeId = Guid.NewGuid();
        var bankId = Guid.NewGuid();
        var payableId = Guid.NewGuid();

        var claim = new ExpenseClaim(Guid.NewGuid(), companyId, employeeId, DateTime.UtcNow.Date);
        claim.AddExpense(DateTime.UtcNow.Date, "Flight", 1000m);
        claim.Approve();
        claim.Submit();

        var postedPe = new PaymentEntry(Guid.NewGuid(), companyId, PaymentType.Pay, DateTime.UtcNow.Date, 400m, bankId, payableId);
        postedPe.Submit();
        postedPe.Post();

        var draftPe = new PaymentEntry(Guid.NewGuid(), companyId, PaymentType.Pay, DateTime.UtcNow.Date, 300m, bankId, payableId);

        var cancelledPe = new PaymentEntry(Guid.NewGuid(), companyId, PaymentType.Pay, DateTime.UtcNow.Date, 200m, bankId, payableId);
        cancelledPe.Submit();
        cancelledPe.Post();
        cancelledPe.Cancel();

        var foreignPostedPe = new PaymentEntry(Guid.NewGuid(), otherCompanyId, PaymentType.Pay, DateTime.UtcNow.Date, 100m, bankId, payableId);
        foreignPostedPe.Submit();
        foreignPostedPe.Post();

        var refs = new[]
        {
            new PaymentEntryReference(Guid.NewGuid(), postedPe.Id, "ExpenseClaim", claim.Id, 1000m, 1000m, 400m),
            new PaymentEntryReference(Guid.NewGuid(), draftPe.Id, "ExpenseClaim", claim.Id, 1000m, 600m, 300m),
            new PaymentEntryReference(Guid.NewGuid(), cancelledPe.Id, "ExpenseClaim", claim.Id, 1000m, 600m, 200m),
            new PaymentEntryReference(Guid.NewGuid(), foreignPostedPe.Id, "ExpenseClaim", claim.Id, 1000m, 600m, 100m),
        };

        var claimRepo = Substitute.For<IRepository<ExpenseClaim, Guid>>();
        claimRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { claim }.AsQueryable()));
        var refRepo = Substitute.For<IRepository<PaymentEntryReference, Guid>>();
        refRepo.GetQueryableAsync().Returns(Task.FromResult(refs.AsQueryable()));
        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { postedPe, draftPe, cancelledPe, foreignPostedPe }.AsQueryable()));

        var job = new ExpenseClaimPaymentStatusJob(claimRepo, refRepo, peRepo, NullLogger<ExpenseClaimPaymentStatusJob>.Instance);
        await job.ExecuteAsync(new ExpenseClaimPaymentStatusJobArgs { CompanyId = companyId });

        claim.TotalAmountReimbursed.ShouldBe(400m);
    }

    [Fact]
    public async Task PaymentReminderJob_ScopesCooldownPerParty_AppliesToPayables_AndStampsTenantId()
    {
        var companyId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var customerA = Guid.NewGuid();
        var customerB = Guid.NewGuid();
        var supplierA = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);

        var siA = new SalesInvoice(Guid.NewGuid(), companyId, customerA, "SI-A", today.AddDays(-20), tenantId) { DueDate = today.AddDays(-10) };
        siA.AddItem(itemId, "Svc", 1m, 500m, 0m);
        siA.Submit();
        siA.Post();

        var siB = new SalesInvoice(Guid.NewGuid(), companyId, customerB, "SI-B", today.AddDays(-20), tenantId) { DueDate = today.AddDays(-5) };
        siB.AddItem(itemId, "Svc", 1m, 800m, 0m);
        siB.Submit();
        siB.Post();

        var piA = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierA, "PI-A", today.AddDays(-20), tenantId) { DueDate = today.AddDays(-4) };
        piA.AddItem(itemId, "Mat", 1m, 300m, 0m);
        piA.Submit();
        piA.Post();

        // Customer A and Supplier A were already reminded 2 days ago; Customer B has never been reminded
        var existingSiReminder = new AppNotification(Guid.NewGuid(), Guid.NewGuid(), "Payment Overdue: 1 invoice(s)", tenantId)
        {
            SourceDocumentType = "SalesInvoice",
            SourceDocumentId = siA.Id,
        };
        typeof(AppNotification).GetProperty("CreationTime")!.SetValue(existingSiReminder, today.AddDays(-2));

        var existingPiReminder = new AppNotification(Guid.NewGuid(), Guid.NewGuid(), "Payment Due: 1 supplier invoice(s)", tenantId)
        {
            SourceDocumentType = "PurchaseInvoice",
            SourceDocumentId = piA.Id,
        };
        typeof(AppNotification).GetProperty("CreationTime")!.SetValue(existingPiReminder, today.AddDays(-2));

        var inserted = new List<AppNotification>();
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { siA, siB }.AsQueryable()));
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { piA }.AsQueryable()));
        var notifRepo = Substitute.For<IRepository<AppNotification, Guid>>();
        notifRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { existingSiReminder, existingPiReminder }.AsQueryable()));
        notifRepo.InsertAsync(Arg.Do<AppNotification>(n => inserted.Add(n)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<AppNotification>()));

        var user = new IdentityUser(Guid.NewGuid(), "acct", "acct@company.my");
        user.SetIsActive(true);
        user.AddRole(Guid.NewGuid());
        var userRepo = Substitute.For<IIdentityUserRepository>();
        userRepo.GetListAsync(maxResultCount: 100, sorting: "UserName", includeDetails: true)
            .ReturnsForAnyArgs(Task.FromResult(new List<IdentityUser> { user }));

        var job = new PaymentReminderJob(siRepo, piRepo, notifRepo, userRepo, NullLogger<PaymentReminderJob>.Instance);
        await job.ExecuteAsync(new PaymentReminderJobArgs
        {
            CompanyId = companyId,
            TenantId = tenantId,
            AsOfDate = today,
            ReminderCooldownDays = 7,
        });

        // Only Customer B gets notified (Customer A and Supplier A are within cooldown), with TenantId stamped
        inserted.Count.ShouldBe(1);
        inserted[0].SourceDocumentType.ShouldBe("SalesInvoice");
        inserted[0].SourceDocumentId.ShouldBe(siB.Id);
        inserted[0].TenantId.ShouldBe(tenantId);
    }

    [Fact]
    public async Task ContractStatusUpdateJob_LoadsFulfilmentChecklist_AndNormalizesAsOfDate()
    {
        var companyId = Guid.NewGuid();
        var asOfWithTime = new DateTime(2026, 12, 20, 15, 45, 0, DateTimeKind.Utc);

        // 1) Contract expiring TODAY with time-of-day in AsOfDate must NOT be prematurely deactivated
        var expiringToday = new Contract(Guid.NewGuid(), companyId, "CT-TODAY", "Customer", Guid.NewGuid(), new DateTime(2026, 1, 1))
        {
            EndDate = new DateTime(2026, 12, 20),
            IsAutoRenewal = false,
        };
        expiringToday.Sign(new DateTime(2026, 1, 1));

        // 2) Contract past FulfilmentDeadline whose checklist items are ALL fulfilled -> must become Fulfilled, NOT Lapsed
        var fulfilledPastDeadline = new Contract(Guid.NewGuid(), companyId, "CT-FULFILLED", "Customer", Guid.NewGuid(), new DateTime(2026, 1, 1))
        {
            RequiresFulfilment = true,
            FulfilmentDeadline = new DateTime(2026, 12, 10),
        };
        var item = new ContractFulfilmentChecklistItem(Guid.NewGuid(), fulfilledPastDeadline.Id, "Deliver goods") { Fulfilled = true };
        fulfilledPastDeadline.AddFulfilmentChecklistItem(item);
        fulfilledPastDeadline.Sign(new DateTime(2026, 1, 1));
        // Simulate stale Unfulfilled status in DB while child checklist is loaded via WithDetailsAsync
        typeof(Contract).GetProperty("FulfilmentStatus")!.SetValue(fulfilledPastDeadline, ContractFulfilmentStatus.Unfulfilled);

        var contractRepo = Substitute.For<IRepository<Contract, Guid>>();
        contractRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { expiringToday, fulfilledPastDeadline }.AsQueryable()));
        contractRepo.WithDetailsAsync(Arg.Any<Expression<Func<Contract, object>>[]>())
            .Returns(Task.FromResult(new[] { expiringToday, fulfilledPastDeadline }.AsQueryable()));

        var job = new ContractStatusUpdateJob(contractRepo, NullLogger<ContractStatusUpdateJob>.Instance);
        await job.ExecuteAsync(new ContractStatusUpdateJobArgs { CompanyId = companyId, AsOfDate = asOfWithTime });

        expiringToday.Status.ShouldBe(ContractStatus.Active);
        fulfilledPastDeadline.FulfilmentStatus.ShouldBe(ContractFulfilmentStatus.Fulfilled);
    }

    [Fact]
    public async Task SubscriptionBillingJob_LoadsPlans_HonorsCancelAtPeriodEnd_AndAvoidsDoubleBillingPeriod1()
    {
        var companyId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var jan1 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var jan2 = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);

        // 1) Brand-new monthly subscription starting Jan 1 (CurrentInvoiceStart/End initially null)
        var newSub = new Subscription(Guid.NewGuid(), companyId, Guid.NewGuid(), "Customer", jan1, "Monthly", tenantId)
        {
            SubscriptionNumber = "001",
            DaysUntilDue = 15,
        };
        newSub.AddPlan(itemId, 1m, 250m, "Pro Plan");

        // 2) Subscription with CancelAtPeriodEnd whose current period ended Dec 31 -> must cancel, not bill
        var cancellingSub = new Subscription(Guid.NewGuid(), companyId, Guid.NewGuid(), "Customer", new DateTime(2025, 12, 1), "Monthly", tenantId)
        {
            SubscriptionNumber = "002",
            CancelAtPeriodEnd = true,
            CurrentInvoiceStart = new DateTime(2025, 12, 1),
            CurrentInvoiceEnd = new DateTime(2025, 12, 31),
        };
        cancellingSub.AddPlan(itemId, 1m, 100m, "Basic Plan");

        var insertedInvoices = new List<SalesInvoice>();
        var subRepo = Substitute.For<IRepository<Subscription, Guid>>();
        subRepo.WithDetailsAsync(Arg.Any<Expression<Func<Subscription, object>>[]>())
            .Returns(Task.FromResult(new[] { newSub, cancellingSub }.AsQueryable()));

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.InsertAsync(Arg.Do<SalesInvoice>(si => insertedInvoices.Add(si)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<SalesInvoice>()));

        var billingEngine = new SubscriptionBillingEngine(subRepo);
        var glRepost = Substitute.For<GlRepostService>(null!, null!, null!, null!, null!, null!);
        glRepost.RebuildSalesInvoiceGlAsync(Arg.Any<SalesInvoice>()).Returns(Task.FromResult((JournalEntry)null!));
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());

        var job = new SubscriptionBillingJob(subRepo, siRepo, billingEngine, glRepost, guidGen, NullLogger<SubscriptionBillingJob>.Instance);

        // Run 1 (Jan 1): bills Period 1 with populated ref/notes, advances to Feb 1..Feb 28, cancels cancellingSub
        await job.ExecuteAsync(new SubscriptionBillingJobArgs { CompanyId = companyId, TenantId = tenantId, AsOfDate = jan1 });

        cancellingSub.Status.ShouldBe(SubscriptionStatus.Cancelled);
        insertedInvoices.Count.ShouldBe(1);
        insertedInvoices[0].InvoiceNumber.ShouldBe("SUB-001-20260101");
        insertedInvoices[0].Notes!.ShouldContain("01/01/2026 to 31/01/2026");
        newSub.CurrentInvoiceStart.ShouldBe(new DateTime(2026, 2, 1));
        newSub.CurrentInvoiceEnd.ShouldBe(new DateTime(2026, 2, 28));

        // Run 2 (Jan 2): must NOT double-bill Period 1
        await job.ExecuteAsync(new SubscriptionBillingJobArgs { CompanyId = companyId, TenantId = tenantId, AsOfDate = jan2 });
        insertedInvoices.Count.ShouldBe(1);
    }
}
