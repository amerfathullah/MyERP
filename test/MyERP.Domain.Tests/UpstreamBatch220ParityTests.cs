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
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.EInvoice.BackgroundJobs;
using MyERP.EInvoice.Entities;
using MyERP.Purchasing.BackgroundJobs;
using MyERP.Purchasing.Entities;
using MyERP.Sales.BackgroundJobs;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Emailing;
using Volo.Abp.Identity;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 220:
/// - LhdnConsolidationReminderJob uses strict half-open [prevMonthStart, currentMonthStart) so 1st-of-month invoices are excluded.
/// - QuotationExpiryJob and SupplierQuotationExpiryJob normalize AsOfDate to date-only so quotations remain valid on their ValidUntil/ValidTill day.
/// - CustomerCreditLimitSyncJob skips inactive/disabled customers when evaluating credit limit alerts.
/// - BankTransactionAutoMatchJob applies asOfDate cutoff so post-dated bank transactions are not prematurely rule-matched.
/// </summary>
public class UpstreamBatch220ParityTests
{
    [Fact]
    public async Task LhdnConsolidationReminderJob_ExcludesCurrentMonthFirstDayInvoices()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var asOf = new DateTime(2026, 6, 3, 0, 0, 0, DateTimeKind.Utc);
        var prevMonthInv = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-MAY-31", new DateTime(2026, 5, 31, 0, 0, 0, DateTimeKind.Utc));
        prevMonthInv.AddItem(itemId, "Item May", 1m, 100m, 0m);
        prevMonthInv.Submit();
        prevMonthInv.Post();

        var currentMonthFirstDayInv = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-JUN-01", new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc));
        currentMonthFirstDayInv.AddItem(itemId, "Item June", 1m, 900m, 0m);
        currentMonthFirstDayInv.Submit();
        currentMonthFirstDayInv.Post();

        var company = new Company(companyId, "Retail MY") { EnableLhdnInvoice = true };
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { prevMonthInv, currentMonthFirstDayInv }.AsQueryable()));

        var consRepo = Substitute.For<IRepository<EInvoiceConsolidation, Guid>>();
        consRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<EInvoiceConsolidation>().AsQueryable()));

        var b2cCustomer = new Customer(customerId, companyId, "Walk-In");
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { b2cCustomer }.AsQueryable()));

        var financeUser = new IdentityUser(Guid.NewGuid(), "fin", "fin@example.com");
        var userRepo = Substitute.For<IRepository<IdentityUser, Guid>>();
        userRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { financeUser }.AsQueryable()));

        string? sentBody = null;
        var emailSender = Substitute.For<IEmailSender>();
        emailSender.SendAsync(
                "fin@example.com",
                Arg.Any<string>(),
                Arg.Do<string>(b => sentBody = b),
                Arg.Any<bool>(),
                Arg.Any<AdditionalEmailSendingArgs?>())
            .Returns(Task.CompletedTask);

        var job = new LhdnConsolidationReminderJob(
            siRepo, consRepo, companyRepo, userRepo, custRepo, emailSender,
            NullLogger<LhdnConsolidationReminderJob>.Instance);

        await job.ExecuteAsync(new LhdnConsolidationReminderJobArgs { CompanyId = companyId, AsOfDate = asOf });

        sentBody.ShouldNotBeNull();
        sentBody!.ShouldContain("MYR 100.00");
        sentBody.ShouldContain("Unconsolidated B2C Invoices:</strong> 1");
    }

    [Fact]
    public async Task QuotationAndSupplierQuotationExpiryJobs_DoNotExpireQuotationsOnValidUntilDayWhenRunMidDay()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var midDayRun = new DateTime(2026, 6, 30, 14, 30, 0, DateTimeKind.Utc);

        // Sales Quotations: one valid today (must stay Submitted), one valid yesterday (must expire)
        var validTodayQt = new Quotation(Guid.NewGuid(), companyId, customerId, "QT-TODAY", new DateTime(2026, 6, 1))
        {
            ValidUntil = new DateTime(2026, 6, 30, 0, 0, 0, DateTimeKind.Utc),
        };
        validTodayQt.AddItem(itemId, "Part", 1m, 100m, 0m);
        validTodayQt.Submit();

        var expiredQt = new Quotation(Guid.NewGuid(), companyId, customerId, "QT-PAST", new DateTime(2026, 6, 1))
        {
            ValidUntil = new DateTime(2026, 6, 29, 0, 0, 0, DateTimeKind.Utc),
        };
        expiredQt.AddItem(itemId, "Part", 1m, 100m, 0m);
        expiredQt.Submit();

        var qtRepo = Substitute.For<IRepository<Quotation, Guid>>();
        qtRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { validTodayQt, expiredQt }.AsQueryable()));
        qtRepo.UpdateAsync(Arg.Any<Quotation>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<Quotation>()));

        var qtJob = new QuotationExpiryJob(qtRepo, NullLogger<QuotationExpiryJob>.Instance);
        await qtJob.ExecuteAsync(new QuotationExpiryJobArgs { CompanyId = companyId, AsOfDate = midDayRun });

        validTodayQt.Status.ShouldBe(DocumentStatus.Submitted);
        expiredQt.Status.ShouldBe(DocumentStatus.Rejected);

        // Supplier Quotations: one valid today (must stay Submitted), one valid yesterday (must expire)
        var validTodaySq = new SupplierQuotation(Guid.NewGuid(), companyId, supplierId, new DateTime(2026, 6, 1))
        {
            ValidTill = new DateTime(2026, 6, 30, 0, 0, 0, DateTimeKind.Utc),
        };
        validTodaySq.AddItem(itemId, 1m, 50m, "Part");
        validTodaySq.Submit();

        var expiredSq = new SupplierQuotation(Guid.NewGuid(), companyId, supplierId, new DateTime(2026, 6, 1))
        {
            ValidTill = new DateTime(2026, 6, 29, 0, 0, 0, DateTimeKind.Utc),
        };
        expiredSq.AddItem(itemId, 1m, 50m, "Part");
        expiredSq.Submit();

        var sqRepo = Substitute.For<IRepository<SupplierQuotation, Guid>>();
        sqRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { validTodaySq, expiredSq }.AsQueryable()));
        sqRepo.UpdateAsync(Arg.Any<SupplierQuotation>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<SupplierQuotation>()));

        var sqJob = new SupplierQuotationExpiryJob(sqRepo, NullLogger<SupplierQuotationExpiryJob>.Instance);
        await sqJob.ExecuteAsync(new SupplierQuotationExpiryJobArgs { CompanyId = companyId, AsOfDate = midDayRun });

        validTodaySq.Status.ShouldBe(DocumentStatus.Submitted);
        expiredSq.Status.ShouldBe(DocumentStatus.Cancelled);
    }

    [Fact]
    public async Task CustomerCreditLimitSyncJob_SkipsInactiveCustomers()
    {
        var companyId = Guid.NewGuid();
        var activeCustId = Guid.NewGuid();
        var inactiveCustId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = new DateTime(2026, 6, 15, 0, 0, 0, DateTimeKind.Utc);

        var activeCust = new Customer(activeCustId, companyId, "Active Corp")
        {
            IsActive = true,
            CreditLimit = 1000m,
        };
        var inactiveCust = new Customer(inactiveCustId, companyId, "Disabled Corp")
        {
            IsActive = false,
            CreditLimit = 1000m,
        };

        var activeInv = new SalesInvoice(Guid.NewGuid(), companyId, activeCustId, "SI-ACT", today);
        activeInv.AddItem(itemId, "Goods", 1m, 950m, 0m); // 95% utilization
        activeInv.Submit();
        activeInv.Post();

        var inactiveInv = new SalesInvoice(Guid.NewGuid(), companyId, inactiveCustId, "SI-INACT", today);
        inactiveInv.AddItem(itemId, "Goods", 1m, 2000m, 0m); // 200% utilization, but customer disabled
        inactiveInv.Submit();
        inactiveInv.Post();

        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { activeCust, inactiveCust }.AsQueryable()));
        var limitRepo = Substitute.For<IRepository<CustomerCreditLimit, Guid>>();
        limitRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<CustomerCreditLimit>().AsQueryable()));
        var invRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        invRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { activeInv, inactiveInv }.AsQueryable()));

        var officer = new IdentityUser(Guid.NewGuid(), "credit", "credit@example.com");
        var userRepo = Substitute.For<IRepository<IdentityUser, Guid>>();
        userRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { officer }.AsQueryable()));

        string? sentBody = null;
        var emailSender = Substitute.For<IEmailSender>();
        emailSender.SendAsync(
                "credit@example.com",
                Arg.Any<string>(),
                Arg.Do<string>(b => sentBody = b),
                Arg.Any<bool>(),
                Arg.Any<AdditionalEmailSendingArgs?>())
            .Returns(Task.CompletedTask);

        var job = new CustomerCreditLimitSyncJob(
            custRepo, limitRepo, invRepo, userRepo, emailSender,
            NullLogger<CustomerCreditLimitSyncJob>.Instance);

        await job.ExecuteAsync(new CustomerCreditLimitSyncJobArgs { CompanyId = companyId });

        sentBody.ShouldNotBeNull();
        sentBody!.ShouldContain("Active Corp");
        sentBody.ShouldNotContain("Disabled Corp");
    }

    [Fact]
    public async Task BankTransactionAutoMatchJob_ExcludesFutureDatedTransactionsBeyondAsOfDate()
    {
        var companyId = Guid.NewGuid();
        var bankAccountId = Guid.NewGuid();
        var asOfDate = new DateTime(2026, 6, 30, 0, 0, 0, DateTimeKind.Utc);

        var rule = new BankTransactionRule(Guid.NewGuid(), companyId, "Bank Fee Rule", 1);
        rule.AddCondition(BankRuleMatchType.Contains, "SERVICE FEE");

        var onDateTx = new BankTransaction(
            Guid.NewGuid(), companyId, bankAccountId,
            new DateTime(2026, 6, 30, 15, 0, 0, DateTimeKind.Utc),
            "MONTHLY SERVICE FEE", -15m);
        var futureTx = new BankTransaction(
            Guid.NewGuid(), companyId, bankAccountId,
            new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc),
            "MONTHLY SERVICE FEE", -15m);

        var ruleRepo = Substitute.For<IRepository<BankTransactionRule, Guid>>();
        ruleRepo.WithDetailsAsync(Arg.Any<Expression<Func<BankTransactionRule, object>>[]>())
            .Returns(Task.FromResult(new[] { rule }.AsQueryable()));

        var updatedTxs = new List<BankTransaction>();
        var txRepo = Substitute.For<IRepository<BankTransaction, Guid>>();
        txRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { onDateTx, futureTx }.AsQueryable()));
        txRepo.UpdateAsync(Arg.Do<BankTransaction>(t => updatedTxs.Add(t)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<BankTransaction>()));

        var job = new BankTransactionAutoMatchJob(txRepo, ruleRepo, NullLogger<BankTransactionAutoMatchJob>.Instance);
        await job.ExecuteAsync(new BankTransactionAutoMatchJobArgs { CompanyId = companyId, AsOfDate = asOfDate });

        onDateTx.IsRuleEvaluated.ShouldBeTrue();
        onDateTx.MatchedTransactionRuleId.ShouldBe(rule.Id);
        futureTx.IsRuleEvaluated.ShouldBeFalse();
        futureTx.MatchedTransactionRuleId.ShouldBeNull();
        updatedTxs.ShouldHaveSingleItem();
    }
}
