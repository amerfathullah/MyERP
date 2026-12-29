using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Sales;
using MyERP.Sales.BackgroundJobs;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Emailing;
using Volo.Abp.Guids;
using Volo.Abp.Linq;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 69:
/// - AutoDunningJob excludes returns and converts FX overdue amounts &amp; interest via ExchangeRate.
/// - StatementAutoEmailJob excludes returns and converts FX total_outstanding via ExchangeRate.
/// - CashierClosingAppService excludes Draft/Cancelled invoices and converts FX shift totals.
/// </summary>
public class UpstreamBatch69ParityTests
{
    [Fact]
    public async Task AutoDunningJob_FxOverdueInvoice_DraftsInInvoiceCurrencyWithDefaultTypeCharges()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        // 80 USD overdue 5 days at 36.5% a year => 0.40 USD; fee of 45 MYR @ 4.5 => 10 USD
        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-DUN-USD", today.AddDays(-20))
        {
            DueDate = today.AddDays(-5),
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            AmountPaid = 20m,
        };
        usdSi.AddItem(itemId, "Export", 1m, 100m, 0m);
        usdSi.Submit();
        usdSi.Post();

        // Credit note (return) must be ignored
        var creditNote = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "CN-DUN-1", today.AddDays(-10))
        {
            IsReturn = true,
            DueDate = today.AddDays(-2),
        };
        creditNote.AddItem(itemId, "Return", -1m, 50m, 0m);
        creditNote.Submit();
        creditNote.Post();

        var inserted = new List<Dunning>();
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdSi, creditNote }.AsQueryable()));
        var dunningRepo = Substitute.For<IRepository<Dunning, Guid>>();
        dunningRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Dunning>().AsQueryable()));
        dunningRepo.InsertAsync(Arg.Do<Dunning>(d => inserted.Add(d)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<Dunning>()));
        var type = new DunningType(Guid.NewGuid(), companyId, "First Notice")
        {
            IsDefault = true,
            DunningFee = 45m,
            RateOfInterest = 36.5m,
        };

        var job = new AutoDunningJob(
            DunningTestFactory.CreateDraftService(dunningRepo, siRepo, type),
            dunningRepo,
            Substitute.For<ILogger<AutoDunningJob>>());
        await job.ExecuteAsync(new AutoDunningJobArgs
        {
            CompanyId = companyId,
            AsOfDate = today,
        });

        inserted.ShouldHaveSingleItem();
        var dunning = inserted[0];
        dunning.OverduePayments.ShouldHaveSingleItem();
        dunning.OverduePayments.Single().OutstandingAmount.ShouldBe(80m);
        dunning.Currency.ShouldBe("USD");
        dunning.InterestAmount.ShouldBe(0.40m);
        dunning.DunningFee.ShouldBe(10m);
        dunning.DunningTypeId.ShouldBe(type.Id);
    }

    [Fact]
    public async Task StatementAutoEmailJob_FxOpenInvoice_EmailsTotalOutstandingInCompanyCurrency()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var company = new Company(companyId, "MY Corp") { CurrencyCode = "MYR" };
        var customer = new Customer(customerId, companyId, "US Buyer") { Email = "buyer@us.example" };
        customer.SetStatementSchedule(StatementFrequency.Monthly, today);

        // 80 USD @ 4.5 = 360.00 MYR open balance
        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-SOA-USD", today.AddDays(-10))
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            AmountPaid = 20m,
        };
        usdSi.AddItem(itemId, "Export", 1m, 100m, 0m);
        usdSi.Submit();
        usdSi.Post();

        var template = new EmailTemplate(
            Guid.NewGuid(),
            "DefaultStatement",
            "Statement {{company_name}}",
            "Outstanding: {{total_outstanding}}")
        {
            DocumentType = "StatementOfAccounts",
            IsEnabled = true,
        };

        var customerRepo = Substitute.For<IRepository<Customer, Guid>>();
        customerRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { customer }.AsQueryable()));
        customerRepo.GetAsync(customerId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(customer));
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdSi }.AsQueryable()));
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Company?>(company));
        var templateRepo = Substitute.For<IRepository<EmailTemplate, Guid>>();
        templateRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { template }.AsQueryable()));
        var emailSender = Substitute.For<IEmailSender>();
        var pdfService = Substitute.For<IDocumentPdfService>();

        var emailService = new DocumentEmailService(emailSender, templateRepo, companyRepo, pdfService);
        var paymentRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        paymentRepo.WithDetailsAsync(Arg.Any<System.Linq.Expressions.Expression<Func<PaymentEntry, object>>[]>())
            .Returns(Array.Empty<PaymentEntry>().AsQueryable());
        var statementSender = new StatementEmailSender(siRepo, paymentRepo, emailService);
        var job = new StatementAutoEmailJob(
            customerRepo, siRepo, companyRepo, statementSender,
            Substitute.For<Volo.Abp.Uow.IUnitOfWorkManager>(), Substitute.For<ILogger<StatementAutoEmailJob>>());

        await job.ExecuteAsync(new StatementAutoEmailJobArgs { CompanyId = companyId, AsOfDate = today });

        await emailSender.Received(1).SendAsync(
            "buyer@us.example",
            Arg.Any<string>(),
            Arg.Is<string>(body => body.Contains("360.00")),
            Arg.Any<bool>(),
            Arg.Any<AdditionalEmailSendingArgs?>());
    }

    [Fact]
    public async Task CashierClosingAppService_CalculateShiftTotals_ConvertsFxAndExcludesDraftOrCancelled()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var cashierId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;
        var shiftTime = today.AddHours(10);

        // Posted USD invoice: 100 USD @ 4.5 = 450 MYR; 40 USD paid (180 MYR); 60 USD outstanding (270 MYR)
        var postedUsd = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-POS-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            AmountPaid = 40m,
        };
        postedUsd.AddItem(itemId, "POS Item", 1m, 100m, 0m);
        postedUsd.Submit();
        postedUsd.Post();
        typeof(SalesInvoice).GetProperty("CreatorId")!.SetValue(postedUsd, cashierId);
        typeof(SalesInvoice).GetProperty("CreationTime")!.SetValue(postedUsd, shiftTime);

        // Draft invoice must be excluded
        var draftInv = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-POS-DRAFT", today)
        {
            AmountPaid = 500m,
        };
        draftInv.AddItem(itemId, "Draft", 1m, 500m, 0m);
        typeof(SalesInvoice).GetProperty("CreatorId")!.SetValue(draftInv, cashierId);
        typeof(SalesInvoice).GetProperty("CreationTime")!.SetValue(draftInv, shiftTime);

        // Cancelled invoice must be excluded
        var cancelledInv = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-POS-CAN", today)
        {
            AmountPaid = 300m,
        };
        cancelledInv.AddItem(itemId, "Cancelled", 1m, 300m, 0m);
        cancelledInv.Submit();
        cancelledInv.Post();
        cancelledInv.Cancel();
        typeof(SalesInvoice).GetProperty("CreatorId")!.SetValue(cancelledInv, cashierId);
        typeof(SalesInvoice).GetProperty("CreationTime")!.SetValue(cancelledInv, shiftTime);

        var closingRepo = Substitute.For<IRepository<CashierClosing, Guid>>();
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { postedUsd, draftInv, cancelledInv }.AsQueryable()));

        var asyncExecuter = Substitute.For<IAsyncQueryableExecuter>();
        asyncExecuter.ToListAsync(Arg.Any<IQueryable<SalesInvoice>>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<IQueryable<SalesInvoice>>().ToList()));

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IAsyncQueryableExecuter>().Returns(asyncExecuter);

        var svc = new CashierClosingAppService(closingRepo, siRepo) { LazyServiceProvider = lazy };
        var totals = await svc.CalculateShiftTotalsAsync(new CalculateCashierClosingTotalsRequestDto
        {
            Date = today,
            FromTime = new TimeSpan(8, 0, 0),
            ToTime = new TimeSpan(16, 0, 0),
            UserId = cashierId,
        });

        totals.OutstandingAmount.ShouldBe(270m);
        totals.SuggestedPayments.ShouldHaveSingleItem();
        totals.SuggestedPayments[0].Amount.ShouldBe(180m);
    }
}
