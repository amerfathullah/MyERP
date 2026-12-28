using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MyERP.Accounting;
using MyERP.Accounting.BackgroundJobs;
using MyERP.Accounting.Entities;
using MyERP.CRM;
using MyERP.CRM.BackgroundJobs;
using MyERP.CRM.Entities;
using MyERP.Maintenance.BackgroundJobs;
using MyERP.Maintenance.Entities;
using MyERP.Sales.Entities;
using MyERP.Inventory.Entities;
using MyERP.HumanResources.Entities;
using MyERP.Projects.BackgroundJobs;
using MyERP.Projects.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Emailing;
using Volo.Abp.Identity;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 222:
/// - CrmEventReopenJob respects LeadStatus.DoNotContact opt-out and enforces CompanyId ownership.
/// - ProjectStatusEmailJob honors Project.CollectProgress opt-in flag and custom Subject/Message.
/// - PaymentOrderNotificationJob includes same-day orders with non-midnight PostingDate timestamps.
/// - MaintenanceScheduleReminderJob emails the assigned sales person, including visits with non-midnight ScheduledDate on day asOfDate + 7.
/// </summary>
public class UpstreamBatch222ParityTests
{
    [Fact]
    public async Task CrmEventReopenJob_DoesNotReopenDoNotContactOrForeignCompanyLeadsAndOpps()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var asOf = new DateTime(2026, 6, 15, 0, 0, 0, DateTimeKind.Utc);

        var lostLeadA = new Lead(Guid.NewGuid(), companyA, "LD-1", "Aina");
        lostLeadA.MarkLost();

        var dncLeadA = new Lead(Guid.NewGuid(), companyA, "LD-2", "Bala");
        dncLeadA.MarkDoNotContact();

        var foreignLostLeadB = new Lead(Guid.NewGuid(), companyB, "LD-3", "Chong");
        foreignLostLeadB.MarkLost();

        var foreignOppB = new Opportunity(Guid.NewGuid(), companyB, "OPP-1", "Foreign Deal");
        foreignOppB.Close();

        var appt1 = new Appointment(Guid.NewGuid(), companyA, "Aina", asOf.AddHours(10)) { PartyType = "Lead", PartyId = lostLeadA.Id };
        var appt2 = new Appointment(Guid.NewGuid(), companyA, "Bala", asOf.AddHours(11)) { PartyType = "Lead", PartyId = dncLeadA.Id };
        var appt3 = new Appointment(Guid.NewGuid(), companyA, "Chong", asOf.AddHours(12)) { PartyType = "Lead", PartyId = foreignLostLeadB.Id };
        var appt4 = new Appointment(Guid.NewGuid(), companyA, "Deal", asOf.AddHours(13)) { PartyType = "Opportunity", PartyId = foreignOppB.Id };

        var apptRepo = Substitute.For<IRepository<Appointment, Guid>>();
        apptRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { appt1, appt2, appt3, appt4 }.AsQueryable()));

        var leadRepo = Substitute.For<IRepository<Lead, Guid>>();
        leadRepo.FindAsync(lostLeadA.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<Lead?>(lostLeadA));
        leadRepo.FindAsync(dncLeadA.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<Lead?>(dncLeadA));
        leadRepo.FindAsync(foreignLostLeadB.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<Lead?>(foreignLostLeadB));
        leadRepo.UpdateAsync(Arg.Any<Lead>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<Lead>()));

        var oppRepo = Substitute.For<IRepository<Opportunity, Guid>>();
        oppRepo.FindAsync(foreignOppB.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<Opportunity?>(foreignOppB));

        var job = new CrmEventReopenJob(apptRepo, leadRepo, oppRepo, NullLogger<CrmEventReopenJob>.Instance);
        await job.ExecuteAsync(new CrmEventReopenJobArgs { CompanyId = companyA, AsOfDate = asOf });

        lostLeadA.Status.ShouldBe(LeadStatus.Open);
        dncLeadA.Status.ShouldBe(LeadStatus.DoNotContact);
        foreignLostLeadB.Status.ShouldBe(LeadStatus.Lost);
        foreignOppB.Status.ShouldBe(OpportunityStatus.Closed);
    }

    [Fact]
    public async Task ProjectStatusEmailJob_OnlyEmailsProjectsWithCollectProgressAndUsesCustomSubjectMessage()
    {
        var companyId = Guid.NewGuid();
        var user = new IdentityUser(Guid.NewGuid(), "pm", "pm@acme.my");
        user.SetIsActive(true);

        var optInProject = new Project(Guid.NewGuid(), companyId, "PRJ-IN", "ERP Go-Live")
        {
            CollectProgress = true,
            Subject = "Weekly Go-Live Check-in",
            Message = "Please reply with blockers.",
        };
        optInProject.Users.Add(new ProjectUser(Guid.NewGuid(), optInProject.Id, user.Id));

        var optOutProject = new Project(Guid.NewGuid(), companyId, "PRJ-OUT", "Silent Project")
        {
            CollectProgress = false,
        };
        optOutProject.Users.Add(new ProjectUser(Guid.NewGuid(), optOutProject.Id, user.Id));

        var projRepo = Substitute.For<IRepository<Project, Guid>>();
        projRepo.WithDetailsAsync(Arg.Any<Expression<Func<Project, object>>[]>())
            .Returns(Task.FromResult(new[] { optInProject, optOutProject }.AsQueryable()));
        var userRepo = Substitute.For<IRepository<IdentityUser, Guid>>();
        userRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { user }.AsQueryable()));

        var sent = new List<(string Subject, string Body)>();
        var emailSender = Substitute.For<IEmailSender>();
        emailSender.SendAsync(
                "pm@acme.my",
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<AdditionalEmailSendingArgs?>())
            .Returns(ci =>
            {
                sent.Add((ci.ArgAt<string>(1), ci.ArgAt<string>(2)));
                return Task.CompletedTask;
            });

        var job = new ProjectStatusEmailJob(projRepo, userRepo, emailSender, NullLogger<ProjectStatusEmailJob>.Instance);
        await job.ExecuteAsync(new ProjectStatusEmailJobArgs { CompanyId = companyId, AsOfDate = new DateTime(2026, 6, 15) });

        sent.ShouldHaveSingleItem();
        sent[0].Subject.ShouldBe("Weekly Go-Live Check-in");
        sent[0].Body.ShouldContain("Please reply with blockers.");
        sent[0].Body.ShouldNotContain("Silent Project");
    }

    [Fact]
    public async Task PaymentOrderNotificationJob_IncludesSameDayOrderWithTimestampedPostingDate()
    {
        var companyId = Guid.NewGuid();
        var bankAccountId = Guid.NewGuid();
        var asOf = new DateTime(2026, 6, 15, 0, 0, 0, DateTimeKind.Utc);

        var sameDayOrder = new PaymentOrder(
            Guid.NewGuid(), companyId, PaymentOrderType.PaymentRequest,
            new DateTime(2026, 6, 15, 14, 30, 0, DateTimeKind.Utc), bankAccountId)
        {
            OrderNumber = "PO-PAY-TODAY",
        };
        sameDayOrder.AddReference("PaymentRequest", Guid.NewGuid(), 1250m, Guid.NewGuid(), "Bank Transfer", bankAccountId);
        sameDayOrder.Submit();

        var tomorrowOrder = new PaymentOrder(
            Guid.NewGuid(), companyId, PaymentOrderType.PaymentRequest,
            new DateTime(2026, 6, 16, 0, 0, 0, DateTimeKind.Utc), bankAccountId)
        {
            OrderNumber = "PO-PAY-TOMORROW",
        };
        tomorrowOrder.AddReference("PaymentRequest", Guid.NewGuid(), 5000m, Guid.NewGuid(), "Bank Transfer", bankAccountId);
        tomorrowOrder.Submit();

        var orderRepo = Substitute.For<IRepository<PaymentOrder, Guid>>();
        orderRepo.WithDetailsAsync(Arg.Any<Expression<Func<PaymentOrder, object>>[]>())
            .Returns(Task.FromResult(new[] { sameDayOrder, tomorrowOrder }.AsQueryable()));

        var treasuryUser = new IdentityUser(Guid.NewGuid(), "treasury", "treasury@acme.my");
        var userRepo = Substitute.For<IRepository<IdentityUser, Guid>>();
        userRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { treasuryUser }.AsQueryable()));

        string? sentBody = null;
        var emailSender = Substitute.For<IEmailSender>();
        emailSender.SendAsync(
                "treasury@acme.my",
                Arg.Any<string>(),
                Arg.Do<string>(b => sentBody = b),
                Arg.Any<bool>(),
                Arg.Any<AdditionalEmailSendingArgs?>())
            .Returns(Task.CompletedTask);

        var job = new PaymentOrderNotificationJob(orderRepo, userRepo, emailSender, NullLogger<PaymentOrderNotificationJob>.Instance);
        await job.ExecuteAsync(new PaymentOrderNotificationJobArgs { CompanyId = companyId, AsOfDate = asOf });

        sentBody.ShouldNotBeNull();
        sentBody!.ShouldContain("PO-PAY-TODAY");
        sentBody.ShouldNotContain("PO-PAY-TOMORROW");
    }

    [Fact]
    public async Task MaintenanceScheduleReminderJob_IncludesTimestampedVisitOnSeventhDay()
    {
        var companyId = Guid.NewGuid();
        var asOf = new DateTime(2026, 6, 15, 0, 0, 0, DateTimeKind.Utc);

        var tech = new IdentityUser(Guid.NewGuid(), "tech", "tech@acme.my");
        var bystander = new IdentityUser(Guid.NewGuid(), "clerk", "clerk@acme.my");
        var employee = new Employee(Guid.NewGuid(), companyId, "EMP-1", "Ali") { UserId = tech.Id };
        var salesPerson = new SalesPerson(Guid.NewGuid(), "Ali") { EmployeeId = employee.Id };

        var schedule = new MaintenanceSchedule(Guid.NewGuid(), companyId, asOf, asOf.AddMonths(6), "Quarterly");
        schedule.AddDetail(new MaintenanceScheduleDetail(Guid.NewGuid(), schedule.Id, new DateTime(2026, 6, 22, 10, 30, 0, DateTimeKind.Utc)) { SalesPersonId = salesPerson.Id });
        schedule.AddDetail(new MaintenanceScheduleDetail(Guid.NewGuid(), schedule.Id, new DateTime(2026, 6, 23, 0, 0, 0, DateTimeKind.Utc)) { SalesPersonId = salesPerson.Id });
        schedule.Submit();

        var schedRepo = Substitute.For<IRepository<MaintenanceSchedule, Guid>>();
        schedRepo.WithDetailsAsync(Arg.Any<Expression<Func<MaintenanceSchedule, object>>[]>())
            .Returns(Task.FromResult(new[] { schedule }.AsQueryable()));
        var userRepo = Substitute.For<IRepository<IdentityUser, Guid>>();
        userRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { bystander, tech }.AsQueryable()));
        var salesPersonRepo = Substitute.For<IRepository<SalesPerson, Guid>>();
        salesPersonRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { salesPerson }.AsQueryable()));
        var employeeRepo = Substitute.For<IRepository<Employee, Guid>>();
        employeeRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { employee }.AsQueryable()));

        string? sentBody = null;
        var emailSender = Substitute.For<IEmailSender>();
        emailSender.SendAsync(
                "tech@acme.my",
                Arg.Any<string>(),
                Arg.Do<string>(b => sentBody = b),
                Arg.Any<bool>(),
                Arg.Any<AdditionalEmailSendingArgs?>())
            .Returns(Task.CompletedTask);

        var job = new MaintenanceScheduleReminderJob(
            schedRepo, userRepo, salesPersonRepo, employeeRepo,
            Substitute.For<IRepository<Customer, Guid>>(), Substitute.For<IRepository<Item, Guid>>(),
            emailSender, NullLogger<MaintenanceScheduleReminderJob>.Instance);
        await job.ExecuteAsync(new MaintenanceScheduleReminderJobArgs { CompanyId = companyId, AsOfDate = asOf });

        sentBody.ShouldNotBeNull();
        sentBody!.ShouldContain("Due visits: 1");
        await emailSender.DidNotReceive().SendAsync(
            "clerk@acme.my", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<AdditionalEmailSendingArgs?>());
    }
}
