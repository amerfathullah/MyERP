using System;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MyERP.Core;
using MyERP.CRM;
using MyERP.CRM.BackgroundJobs;
using MyERP.CRM.Entities;
using MyERP.Projects;
using MyERP.Projects.BackgroundJobs;
using MyERP.Projects.Entities;
using MyERP.Sales.BackgroundJobs;
using MyERP.Sales.Entities;
using MyERP.Settings;
using MyERP.Support.BackgroundJobs;
using MyERP.Support.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Emailing;
using Volo.Abp.Identity;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 208):
/// - DunningStatusSyncJob loads OverduePayments via WithDetailsAsync and never vacuously resolves unpaid/empty dunnings
/// - OpportunityAutoCloseJob honors MyERPSettings.CRM.CloseOpportunityAfterDays when InactiveDays is unset (0)
/// - TaskOverdueJob enforces CompanyId ownership on explicit ProjectId and marks PendingReview tasks Overdue
/// - SupportSlaBreachJob flags late FirstRespondedOn breaches and supports deterministic AsOfDate
/// </summary>
public class UpstreamBatch208ParityTests
{
    [Fact]
    public async Task DunningStatusSyncJob_DoesNotResolveUnpaidOrUnloadedDunning_ResolvesWhenInvoicesPaid()
    {
        var companyId = Guid.NewGuid();
        var custId = Guid.NewGuid();
        var unpaidInvId = Guid.NewGuid();
        var paidInvId = Guid.NewGuid();
        var today = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);

        var unpaidInv = new SalesInvoice(unpaidInvId, companyId, custId, "SI-DUN-01", today.AddDays(-30));
        unpaidInv.AddItem(Guid.NewGuid(), "Service", 1m, 500m, 0m);
        unpaidInv.Submit();
        unpaidInv.Post();

        var paidInv = new SalesInvoice(paidInvId, companyId, custId, "SI-DUN-02", today.AddDays(-30));
        paidInv.AddItem(Guid.NewGuid(), "Service", 1m, 200m, 0m);
        paidInv.Submit();
        paidInv.Post();
        paidInv.AmountPaid = 200m;

        // 1) Dunning with 0 fee and UNPAID underlying invoice -> must stay Submitted (Unresolved)
        var unpaidDunning = new Dunning(Guid.NewGuid(), companyId, custId, today, 1);
        unpaidDunning.AddOverduePayment(unpaidInvId, 500m, today.AddDays(-10), 10);
        unpaidDunning.Submit();

        // 2) Dunning with 0 fee and PAID underlying invoice -> must Resolve
        var paidDunning = new Dunning(Guid.NewGuid(), companyId, custId, today, 1);
        paidDunning.AddOverduePayment(paidInvId, 200m, today.AddDays(-10), 10);
        paidDunning.Submit();

        // 3) Submitted dunning with empty/unloaded OverduePayments and 0 fee -> must NOT vacuously resolve
        var emptyDunning = new Dunning(Guid.NewGuid(), companyId, custId, today, 1);
        typeof(Dunning).GetProperty(nameof(Dunning.Status))!.SetValue(emptyDunning, DocumentStatus.Submitted);

        var dunningRepo = Substitute.For<IRepository<Dunning, Guid>>();
        dunningRepo.WithDetailsAsync(Arg.Any<Expression<Func<Dunning, object>>[]>())
            .Returns(Task.FromResult(new[] { unpaidDunning, paidDunning, emptyDunning }.AsQueryable()));
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { unpaidInv, paidInv }.AsQueryable()));

        var job = new DunningStatusSyncJob(dunningRepo, siRepo, NullLogger<DunningStatusSyncJob>.Instance);
        await job.ExecuteAsync(new DunningStatusSyncJobArgs { CompanyId = companyId });

        unpaidDunning.Status.ShouldBe(DocumentStatus.Submitted);
        paidDunning.Status.ShouldBe(DocumentStatus.Posted);
        emptyDunning.Status.ShouldBe(DocumentStatus.Submitted);
    }

    [Fact]
    public async Task OpportunityAutoCloseJob_HonorsConfiguredSetting_WhenArgsInactiveDaysNotOverridden()
    {
        var companyId = Guid.NewGuid();
        var asOf = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);

        // Inactive 10 days: should be closed when CRM setting is 7 days (previously ignored because Args defaulted to 15!)
        var opp10Days = new Opportunity(Guid.NewGuid(), companyId, "OPP-10", "Stale 10d")
        {
            CreationTime = asOf.AddDays(-10),
        };
        var opp3Days = new Opportunity(Guid.NewGuid(), companyId, "OPP-03", "Fresh 3d")
        {
            CreationTime = asOf.AddDays(-3),
        };

        var repo = Substitute.For<IRepository<Opportunity, Guid>>();
        repo.GetQueryableAsync().Returns(Task.FromResult(new[] { opp10Days, opp3Days }.AsQueryable()));

        var settings = Substitute.For<ISettingProvider>();
        settings.GetOrNullAsync(MyERPSettings.CRM.CloseOpportunityAfterDays).Returns("7");

        var job = new OpportunityAutoCloseJob(repo, settings, NullLogger<OpportunityAutoCloseJob>.Instance);
        await job.ExecuteAsync(new OpportunityAutoCloseJobArgs
        {
            CompanyId = companyId,
            AsOfDate = asOf,
        });

        opp10Days.Status.ShouldBe(OpportunityStatus.Closed);
        opp3Days.Status.ShouldBe(OpportunityStatus.Open);
    }

    [Fact]
    public async Task TaskOverdueJob_MarksPendingReviewOverdue_AndBlocksCrossCompanyProjectOverride()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var projA = new Project(Guid.NewGuid(), companyA, "PROJ-A", "Project A");
        var projB = new Project(Guid.NewGuid(), companyB, "PROJ-B", "Project B");
        var asOf = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);

        var pendingReviewTaskA = new ProjectTask(Guid.NewGuid(), projA.Id, "TSK-A1", "Review Design")
        {
            ExpectedEndDate = asOf.AddDays(-2),
        };
        pendingReviewTaskA.SetStatus(ProjectTaskStatus.PendingReview);

        var foreignTaskB = new ProjectTask(Guid.NewGuid(), projB.Id, "TSK-B1", "Foreign Task")
        {
            ExpectedEndDate = asOf.AddDays(-2),
        };

        var projRepo = Substitute.For<IRepository<Project, Guid>>();
        projRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { projA, projB }.AsQueryable()));
        var taskRepo = Substitute.For<IRepository<ProjectTask, Guid>>();
        taskRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { pendingReviewTaskA, foreignTaskB }.AsQueryable()));

        var job = new TaskOverdueJob(taskRepo, projRepo, NullLogger<TaskOverdueJob>.Instance);

        // 1) Cross-company explicit ProjectId (projB under companyA) must NOT mutate foreignTaskB
        await job.ExecuteAsync(new TaskOverdueJobArgs { CompanyId = companyA, ProjectId = projB.Id, AsOfDate = asOf });
        foreignTaskB.Status.ShouldBe(ProjectTaskStatus.Open);

        // 2) PendingReview task under companyA past ExpectedEndDate is marked Overdue
        await job.ExecuteAsync(new TaskOverdueJobArgs { CompanyId = companyA, AsOfDate = asOf });
        pendingReviewTaskA.Status.ShouldBe(ProjectTaskStatus.Overdue);
    }

    [Fact]
    public async Task SupportSlaBreachJob_DetectsLateFirstResponseBreach()
    {
        var companyId = Guid.NewGuid();
        var opened = new DateTime(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc);

        // Responded 5 hours after opening when FirstResponseTime SLA was 2 hours -> breached!
        var lateResponded = new Issue(Guid.NewGuid(), companyId, "Late response ticket")
        {
            OpeningDate = opened,
            FirstResponseTime = 2m,
            FirstRespondedOn = opened.AddHours(5),
        };

        var issueRepo = Substitute.For<IRepository<Issue, Guid>>();
        issueRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { lateResponded }.AsQueryable()));
        var userRepo = Substitute.For<IRepository<IdentityUser, Guid>>();
        userRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<IdentityUser>().AsQueryable()));
        var emailSender = Substitute.For<IEmailSender>();

        var job = new SupportSlaBreachJob(issueRepo, userRepo, emailSender, NullLogger<SupportSlaBreachJob>.Instance);
        await job.ExecuteAsync(new SupportSlaBreachJobArgs
        {
            CompanyId = companyId,
            AsOfDate = opened.AddHours(6),
        });

        lateResponded.IsSlaBreach.ShouldBeTrue();
    }
}
