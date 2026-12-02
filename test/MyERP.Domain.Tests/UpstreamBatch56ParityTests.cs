using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Automation;
using MyERP.Automation.DomainServices;
using MyERP.Automation.Entities;
using MyERP.Notification.Entities;
using MyERP.Projects.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Emailing;
using Volo.Abp.Guids;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 56:
/// - BankReconciliationAppService.CreateJournalEntryFromTransactionAsync rejects missing or closed FiscalYear
///   instead of stuffing CompanyId into JournalEntry.FiscalYearId.
/// - AutomationEngine executes SendEmail via IEmailSender and CreateFollowUpTask via ProjectTask / AppNotification.
/// </summary>
public class UpstreamBatch56ParityTests
{
    private static (BankReconciliationAppService Service, Guid CompanyId, Guid TxId, Guid SecondAccId, IRepository<FiscalYear, Guid> FyRepo) CreateBankRecon()
    {
        var companyId = Guid.NewGuid();
        var bankAccountId = Guid.NewGuid();
        var bankGlId = Guid.NewGuid();
        var secondAccId = Guid.NewGuid();
        var txId = Guid.NewGuid();

        var tx = new BankTransaction(txId, companyId, bankAccountId, new DateTime(2026, 7, 15), "Bank Charges", -50m);
        var bankAcc = new BankAccount(bankAccountId, companyId, "Main Bank", bankGlId, "Maybank");

        var txRepo = Substitute.For<IRepository<BankTransaction, Guid>>();
        txRepo.GetAsync(txId).Returns(tx);
        var bankAccRepo = Substitute.For<IRepository<BankAccount, Guid>>();
        bankAccRepo.GetAsync(bankAccountId).Returns(bankAcc);
        var accRepo = Substitute.For<IRepository<Account, Guid>>();
        accRepo.FindAsync(secondAccId).Returns(new Account(secondAccId, companyId, "6100", "Bank Charges", AccountType.Expense));
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<Account, Guid>>().Returns(accRepo);
        lazy.LazyGetRequiredService<IRepository<FiscalYear, Guid>>().Returns(fyRepo);

        var svc = new BankReconciliationAppService(
            txRepo,
            Substitute.For<IRepository<PaymentEntry, Guid>>(),
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            bankAccRepo,
            null!,
            null!)
        {
            LazyServiceProvider = lazy,
        };

        return (svc, companyId, txId, secondAccId, fyRepo);
    }

    [Fact]
    public async Task BankReconCreateJe_MissingFiscalYear_ThrowsValidationFailed()
    {
        var (svc, companyId, txId, secondAccId, fyRepo) = CreateBankRecon();
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(Enumerable.Empty<FiscalYear>().AsQueryable()));

        var ex = await Should.ThrowAsync<BusinessException>(() => svc.CreateJournalEntryFromTransactionAsync(new CreateJEFromTransactionDto
        {
            BankTransactionId = txId,
            CompanyId = companyId,
            SecondAccountId = secondAccId,
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }

    [Fact]
    public async Task BankReconCreateJe_ClosedFiscalYear_ThrowsFiscalYearClosed()
    {
        var (svc, companyId, txId, secondAccId, fyRepo) = CreateBankRecon();
        var closedFy = new FiscalYear(Guid.NewGuid(), companyId, "FY 2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31))
        {
            IsClosed = true,
        };
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { closedFy }.AsQueryable()));

        var ex = await Should.ThrowAsync<BusinessException>(() => svc.CreateJournalEntryFromTransactionAsync(new CreateJEFromTransactionDto
        {
            BankTransactionId = txId,
            CompanyId = companyId,
            SecondAccountId = secondAccId,
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.FiscalYearClosed);
    }

    [Fact]
    public async Task AutomationEngine_SendEmailAction_ResolvesTemplatesAndSendsEmail()
    {
        var rule = new AutomationRule(Guid.NewGuid(), "Invoice Posted Email", AutomationTrigger.DocumentPosted, AutomationAction.SendEmail)
        {
            DocumentType = "SalesInvoice",
            ActionConfig = """{"to":"{{CustomerEmail}}","subject":"Invoice {{InvoiceNumber}}","body":"Posted {{InvoiceNumber}}"}""",
        };

        var ruleRepo = Substitute.For<IRepository<AutomationRule, Guid>>();
        ruleRepo.GetListAsync(Arg.Any<Expression<Func<AutomationRule, bool>>>(), Arg.Any<bool>(), default)
            .Returns(Task.FromResult(new List<AutomationRule> { rule }));
        var logRepo = Substitute.For<IRepository<AutomationExecutionLog, Guid>>();
        var notifRepo = Substitute.For<IRepository<AppNotification, Guid>>();
        var emailSender = Substitute.For<IEmailSender>();
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IEmailSender>().Returns(emailSender);
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);

        var engine = new AutomationEngine(ruleRepo, logRepo, notifRepo)
        {
            LazyServiceProvider = lazy,
        };

        var logs = await engine.ExecuteAsync(
            AutomationTrigger.DocumentPosted,
            "SalesInvoice",
            Guid.NewGuid(),
            contextData: new Dictionary<string, object>
            {
                ["CustomerEmail"] = "buyer@example.com",
                ["InvoiceNumber"] = "SI-2026-0099",
            });

        logs.ShouldHaveSingleItem();
        logs[0].IsSuccess.ShouldBeTrue();
        await emailSender.Received(1).SendAsync("buyer@example.com", "Invoice SI-2026-0099", "Posted SI-2026-0099");
    }

    [Fact]
    public async Task AutomationEngine_CreateFollowUpTaskAction_InsertsProjectTaskWhenProjectConfigured()
    {
        var projectId = Guid.NewGuid();
        var rule = new AutomationRule(Guid.NewGuid(), "Follow up Lead", AutomationTrigger.DocumentSubmitted, AutomationAction.CreateFollowUpTask)
        {
            DocumentType = "Lead",
            ActionConfig = "{\"projectId\":\"" + projectId + "\",\"subject\":\"Call {{LeadName}}\"}",
        };

        var ruleRepo = Substitute.For<IRepository<AutomationRule, Guid>>();
        ruleRepo.GetListAsync(Arg.Any<Expression<Func<AutomationRule, bool>>>(), Arg.Any<bool>(), default)
            .Returns(Task.FromResult(new List<AutomationRule> { rule }));
        var logRepo = Substitute.For<IRepository<AutomationExecutionLog, Guid>>();
        var notifRepo = Substitute.For<IRepository<AppNotification, Guid>>();
        var taskRepo = Substitute.For<IRepository<ProjectTask, Guid>>();
        ProjectTask? createdTask = null;
        taskRepo.InsertAsync(Arg.Any<ProjectTask>(), Arg.Any<bool>())
            .Returns(call =>
            {
                createdTask = call.Arg<ProjectTask>();
                return Task.FromResult(createdTask);
            });

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<ProjectTask, Guid>>().Returns(taskRepo);
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);

        var engine = new AutomationEngine(ruleRepo, logRepo, notifRepo)
        {
            LazyServiceProvider = lazy,
        };

        var logs = await engine.ExecuteAsync(
            AutomationTrigger.DocumentSubmitted,
            "Lead",
            Guid.NewGuid(),
            contextData: new Dictionary<string, object> { ["LeadName"] = "Acme Corp" });

        logs.ShouldHaveSingleItem();
        logs[0].IsSuccess.ShouldBeTrue();
        createdTask.ShouldNotBeNull();
        createdTask!.ProjectId.ShouldBe(projectId);
        createdTask.Subject.ShouldBe("Call Acme Corp");
    }
}
