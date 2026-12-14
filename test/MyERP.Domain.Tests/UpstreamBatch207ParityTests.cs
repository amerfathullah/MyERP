using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.BackgroundJobs;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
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
/// Upstream ERPNext parity tests (Batch 207):
/// - QuotationExpiryJob never expires Ordered, Partially Ordered, Converted, or Inactive quotations
/// - RecurringInvoiceJob, RecurringSalesOrderJob, RecurringPurchaseOrderJob, and RecurringJournalEntryJob
///   disable and persist AutoRepeat without calling RecordGenerationAsync when template is missing or Cancelled
/// - BlanketOrderExpiryJob does not treat empty-item blanket orders as fully consumed
/// </summary>
public class UpstreamBatch207ParityTests
{
    [Fact]
    public async Task QuotationExpiryJob_SkipsConvertedOrderedAndInactiveQuotations_ExpiresOpenExpiredOnly()
    {
        var companyId = Guid.NewGuid();
        var custId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var issueDate = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
        var validUntil = new DateTime(2026, 10, 31, 0, 0, 0, DateTimeKind.Utc);
        var asOfDate = new DateTime(2026, 11, 5, 0, 0, 0, DateTimeKind.Utc);

        // 1) Open expired quotation -> MUST expire to Lost (Rejected)
        var openExpired = new Quotation(Guid.NewGuid(), companyId, custId, "QTN-OPEN", issueDate)
        {
            ValidUntil = validUntil,
        };
        openExpired.AddItem(itemId, "Widget", 5m, 100m, 0m);
        openExpired.Submit();

        // 2) Converted quotation -> MUST NOT expire
        var converted = new Quotation(Guid.NewGuid(), companyId, custId, "QTN-CONV", issueDate)
        {
            ValidUntil = validUntil,
            ConvertedToSalesOrderId = Guid.NewGuid(),
        };
        converted.AddItem(itemId, "Widget", 5m, 100m, 0m);
        converted.Submit();

        // 3) Partially ordered quotation (OrderedQty > 0) -> MUST NOT expire
        var partialOrdered = new Quotation(Guid.NewGuid(), companyId, custId, "QTN-PART", issueDate)
        {
            ValidUntil = validUntil,
        };
        partialOrdered.AddItem(itemId, "Widget", 5m, 100m, 0m);
        partialOrdered.Submit();
        partialOrdered.Items[0].OrderedQty = 2m;

        // 4) Superseded inactive revision -> MUST NOT expire
        var inactiveRev = new Quotation(Guid.NewGuid(), companyId, custId, "QTN-OLD", issueDate)
        {
            ValidUntil = validUntil,
            IsActive = false,
        };
        inactiveRev.AddItem(itemId, "Widget", 5m, 100m, 0m);
        inactiveRev.Submit();

        var repo = Substitute.For<IRepository<Quotation, Guid>>();
        repo.GetQueryableAsync().Returns(Task.FromResult(
            new[] { openExpired, converted, partialOrdered, inactiveRev }.AsQueryable()));

        var job = new QuotationExpiryJob(repo, NullLogger<QuotationExpiryJob>.Instance);
        await job.ExecuteAsync(new QuotationExpiryJobArgs { CompanyId = companyId, AsOfDate = asOfDate });

        openExpired.Status.ShouldBe(DocumentStatus.Rejected);
        converted.Status.ShouldBe(DocumentStatus.Submitted);
        partialOrdered.Status.ShouldBe(DocumentStatus.Submitted);
        inactiveRev.Status.ShouldBe(DocumentStatus.Submitted);
    }

    [Fact]
    public async Task RecurringJobs_DisableAndPersistAutoRepeatWithoutAdvancingSchedule_WhenTemplateCancelledOrMissing()
    {
        var companyId = Guid.NewGuid();
        var asOf = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var numberGen = Substitute.For<IDocumentNumberGenerator>();
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        var fxService = new CurrencyExchangeService(
            Substitute.For<IRepository<CurrencyExchange, Guid>>(),
            Substitute.For<ICurrencyExchangeProvider>(),
            NullLogger<CurrencyExchangeService>.Instance);

        // 1) RecurringInvoiceJob with Cancelled SalesInvoice template
        var cancelledSi = new SalesInvoice(Guid.NewGuid(), companyId, Guid.NewGuid(), "SI-CANC-01", asOf.AddMonths(-1));
        cancelledSi.AddItem(Guid.NewGuid(), "Sub", 1m, 100m, 0m);
        cancelledSi.Submit();
        cancelledSi.Post();
        cancelledSi.Cancel();

        var siRepeat = new AutoRepeat(Guid.NewGuid(), companyId, "SalesInvoice", cancelledSi.Id, RepeatFrequency.Monthly, asOf.AddMonths(-1));
        siRepeat.NextScheduleDate = asOf;

        var arRepo1 = Substitute.For<IRepository<AutoRepeat, Guid>>();
        arRepo1.GetQueryableAsync().Returns(Task.FromResult(new[] { siRepeat }.AsQueryable()));
        arRepo1.GetListAsync(Arg.Any<Expression<Func<AutoRepeat, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new List<AutoRepeat> { siRepeat });
        var arService1 = new AutoRepeatService(arRepo1);

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.FindAsync(cancelledSi.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(cancelledSi);
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();

        var invJob = new RecurringInvoiceJob(
            arRepo1,
            siRepo,
            piRepo,
            Substitute.For<IRepository<PaymentTermsTemplate, Guid>>(),
            Substitute.For<IRepository<PaymentScheduleEntry, Guid>>(),
            companyRepo,
            fxService,
            numberGen,
            guidGen,
            NullLogger<RecurringInvoiceJob>.Instance,
            arService1);

        await invJob.ExecuteAsync(new RecurringInvoiceJobArgs { CompanyId = companyId, AsOfDate = asOf });

        siRepeat.IsEnabled.ShouldBeFalse();
        siRepeat.GeneratedCount.ShouldBe(0);
        await arRepo1.Received(1).UpdateAsync(siRepeat, autoSave: true, Arg.Any<CancellationToken>());
        await siRepo.DidNotReceiveWithAnyArgs().InsertAsync(default!, default, default);

        // 2) RecurringSalesOrderJob with missing template
        var soRepeat = new AutoRepeat(Guid.NewGuid(), companyId, "SalesOrder", Guid.NewGuid(), RepeatFrequency.Monthly, asOf.AddMonths(-1));
        soRepeat.NextScheduleDate = asOf;
        var arRepo2 = Substitute.For<IRepository<AutoRepeat, Guid>>();
        arRepo2.GetQueryableAsync().Returns(Task.FromResult(new[] { soRepeat }.AsQueryable()));
        arRepo2.GetListAsync(Arg.Any<Expression<Func<AutoRepeat, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new List<AutoRepeat> { soRepeat });
        var arService2 = new AutoRepeatService(arRepo2);
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();

        var soJob = new RecurringSalesOrderJob(
            arRepo2, soRepo, companyRepo, fxService, numberGen, guidGen,
            NullLogger<RecurringSalesOrderJob>.Instance, arService2);

        await soJob.ExecuteAsync(new RecurringSalesOrderJobArgs { CompanyId = companyId, AsOfDate = asOf });

        soRepeat.IsEnabled.ShouldBeFalse();
        soRepeat.GeneratedCount.ShouldBe(0);
        await arRepo2.Received(1).UpdateAsync(soRepeat, autoSave: true, Arg.Any<CancellationToken>());

        // 3) RecurringPurchaseOrderJob with missing template
        var poRepeat = new AutoRepeat(Guid.NewGuid(), companyId, "PurchaseOrder", Guid.NewGuid(), RepeatFrequency.Monthly, asOf.AddMonths(-1));
        poRepeat.NextScheduleDate = asOf;
        var arRepo3 = Substitute.For<IRepository<AutoRepeat, Guid>>();
        arRepo3.GetQueryableAsync().Returns(Task.FromResult(new[] { poRepeat }.AsQueryable()));
        arRepo3.GetListAsync(Arg.Any<Expression<Func<AutoRepeat, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new List<AutoRepeat> { poRepeat });
        var arService3 = new AutoRepeatService(arRepo3);
        var poRepo = Substitute.For<IRepository<PurchaseOrder, Guid>>();

        var poJob = new RecurringPurchaseOrderJob(
            arRepo3, poRepo, companyRepo, fxService, numberGen, guidGen,
            NullLogger<RecurringPurchaseOrderJob>.Instance, arService3);

        await poJob.ExecuteAsync(new RecurringPurchaseOrderJobArgs { CompanyId = companyId, AsOfDate = asOf });

        poRepeat.IsEnabled.ShouldBeFalse();
        poRepeat.GeneratedCount.ShouldBe(0);
        await arRepo3.Received(1).UpdateAsync(poRepeat, autoSave: true, Arg.Any<CancellationToken>());

        // 4) RecurringJournalEntryJob with Cancelled JournalEntry template
        var cancelledJe = new JournalEntry(Guid.NewGuid(), companyId, Guid.NewGuid(), asOf.AddMonths(-1));
        cancelledJe.AddLine(Guid.NewGuid(), 100m, isDebit: true);
        cancelledJe.AddLine(Guid.NewGuid(), 100m, isDebit: false);
        cancelledJe.Post();
        cancelledJe.Cancel();

        var jeRepeat = new AutoRepeat(Guid.NewGuid(), companyId, "JournalEntry", cancelledJe.Id, RepeatFrequency.Monthly, asOf.AddMonths(-1));
        jeRepeat.NextScheduleDate = asOf;
        var arRepo4 = Substitute.For<IRepository<AutoRepeat, Guid>>();
        arRepo4.GetQueryableAsync().Returns(Task.FromResult(new[] { jeRepeat }.AsQueryable()));
        arRepo4.GetListAsync(Arg.Any<Expression<Func<AutoRepeat, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new List<AutoRepeat> { jeRepeat });
        var arService4 = new AutoRepeatService(arRepo4);
        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.FindAsync(cancelledJe.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(cancelledJe);

        var jeJob = new RecurringJournalEntryJob(
            arRepo4, jeRepo, Substitute.For<IRepository<FiscalYear, Guid>>(),
            arService4, guidGen, NullLogger<RecurringJournalEntryJob>.Instance);

        await jeJob.ExecuteAsync(new RecurringJournalEntryJobArgs { CompanyId = companyId, AsOfDate = asOf });

        jeRepeat.IsEnabled.ShouldBeFalse();
        jeRepeat.GeneratedCount.ShouldBe(0);
        await arRepo4.Received(1).UpdateAsync(jeRepeat, autoSave: true, Arg.Any<CancellationToken>());
        await jeRepo.DidNotReceiveWithAnyArgs().InsertAsync(default!, default, default);
    }

    [Fact]
    public async Task BlanketOrderExpiryJob_DoesNotFlagEmptyItemBlanketOrderAsFullyConsumed()
    {
        var companyId = Guid.NewGuid();
        var asOf = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var farFutureOrder = new BlanketOrder(
            Guid.NewGuid(), companyId, "BO-EMPTY-01", "Selling", Guid.NewGuid(),
            asOf, asOf.AddMonths(6));
        typeof(BlanketOrder).GetProperty(nameof(BlanketOrder.Status))!
            .SetValue(farFutureOrder, DocumentStatus.Submitted); // simulates submitted row with no loaded/present items

        var boRepo = Substitute.For<IRepository<BlanketOrder, Guid>>();
        boRepo.WithDetailsAsync(Arg.Any<Expression<Func<BlanketOrder, object>>[]>())
            .Returns(Task.FromResult(new[] { farFutureOrder }.AsQueryable()));

        var userRepo = Substitute.For<IRepository<IdentityUser, Guid>>();
        userRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { new IdentityUser(Guid.NewGuid(), "sales", "sales@example.com") }.AsQueryable()));
        var emailSender = Substitute.For<IEmailSender>();

        var job = new BlanketOrderExpiryJob(boRepo, userRepo, emailSender, NullLogger<BlanketOrderExpiryJob>.Instance);
        await job.ExecuteAsync(new BlanketOrderExpiryJobArgs { CompanyId = companyId, AsOfDate = asOf });

        await emailSender.DidNotReceiveWithAnyArgs().SendAsync(default!, default!, default!, default, default);
    }
}
