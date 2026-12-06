using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 89:
/// - BankClearanceAppService.SetClearanceDateAsync enforces submitted/posted voucher status
///   (ERPNext bank_clearance.py validate_clearance_date) and prefers posted JE over cancelled JE
///   when clearing by Sales/Purchase Invoice ID.
/// - UpcomingPaymentsDueAppService.GetReportAsync converts FX invoice summary totals to base
///   currency via ExchangeRate and scopes TotalDueNext30Days to invoices due within 30 days.
/// </summary>
public class UpstreamBatch89ParityTests
{
    [Fact]
    public async Task BankClearanceSetClearanceDate_RejectsDraftOrCancelledVouchersAndPrefersPostedInvoiceJe()
    {
        var companyId = Guid.NewGuid();
        var bankAccountId = Guid.NewGuid();
        var otherAccountId = Guid.NewGuid();
        var fyId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 6, 15);
        var clearanceDate = new DateTime(2026, 6, 20);

        var draftPe = new PaymentEntry(
            Guid.NewGuid(), companyId, PaymentType.Receive, postingDate, 500m, otherAccountId, bankAccountId)
        {
            PaymentNumber = "PE-DRAFT-89",
        };

        var cancelledJe = new JournalEntry(Guid.NewGuid(), companyId, fyId, postingDate)
        {
            EntryNumber = "JE-CANC-89",
        };
        cancelledJe.AddLine(bankAccountId, 200m, true);
        cancelledJe.AddLine(otherAccountId, 200m, false);
        cancelledJe.Post();
        cancelledJe.Cancel();

        var invoiceId = Guid.NewGuid();
        var cancelledSiJe = new JournalEntry(Guid.NewGuid(), companyId, fyId, postingDate)
        {
            EntryNumber = "JE-SI-CANC-89",
            ReferenceType = "SalesInvoice",
            ReferenceId = invoiceId,
        };
        cancelledSiJe.AddLine(bankAccountId, 300m, true);
        cancelledSiJe.AddLine(otherAccountId, 300m, false);
        cancelledSiJe.Post();
        cancelledSiJe.Cancel();

        var postedSiJe = new JournalEntry(Guid.NewGuid(), companyId, fyId, postingDate)
        {
            EntryNumber = "JE-SI-POST-89",
            ReferenceType = "SalesInvoice",
            ReferenceId = invoiceId,
        };
        postedSiJe.AddLine(bankAccountId, 300m, true);
        postedSiJe.AddLine(otherAccountId, 300m, false);
        postedSiJe.Post();

        var draftOnlyInvoiceId = Guid.NewGuid();
        var draftSiJe = new JournalEntry(Guid.NewGuid(), companyId, fyId, postingDate)
        {
            EntryNumber = "JE-SI-DRAFT-89",
            ReferenceType = "SalesInvoice",
            ReferenceId = draftOnlyInvoiceId,
        };
        draftSiJe.AddLine(bankAccountId, 150m, true);
        draftSiJe.AddLine(otherAccountId, 150m, false);

        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.GetAsync(draftPe.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(draftPe));

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.GetAsync(cancelledJe.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(cancelledJe));
        jeRepo.GetQueryableAsync()
            .Returns(Task.FromResult(new[] { cancelledSiJe, postedSiJe, draftSiJe }.AsQueryable()));

        var btRepo = Substitute.For<IRepository<BankTransaction, Guid>>();
        btRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<BankTransaction>().AsQueryable()));

        var svc = new BankClearanceAppService(
            peRepo,
            jeRepo,
            Substitute.For<IRepository<JournalEntryLine, Guid>>(),
            Substitute.For<IRepository<Account, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>(),
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            btRepo);

        var peEx = await Should.ThrowAsync<BusinessException>(() => svc.SetClearanceDateAsync(new SetClearanceDateDto
        {
            ClearanceDate = clearanceDate,
            Entries = new List<BankClearanceDocRefDto>
            {
                new() { DocumentType = "PaymentEntry", DocumentId = draftPe.Id },
            },
        }));
        peEx.Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);

        var jeEx = await Should.ThrowAsync<BusinessException>(() => svc.SetClearanceDateAsync(new SetClearanceDateDto
        {
            ClearanceDate = clearanceDate,
            Entries = new List<BankClearanceDocRefDto>
            {
                new() { DocumentType = "JournalEntry", DocumentId = cancelledJe.Id },
            },
        }));
        jeEx.Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);

        var siDraftEx = await Should.ThrowAsync<BusinessException>(() => svc.SetClearanceDateAsync(new SetClearanceDateDto
        {
            ClearanceDate = clearanceDate,
            Entries = new List<BankClearanceDocRefDto>
            {
                new() { DocumentType = "SalesInvoice", DocumentId = draftOnlyInvoiceId },
            },
        }));
        siDraftEx.Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);

        var cleared = await svc.SetClearanceDateAsync(new SetClearanceDateDto
        {
            ClearanceDate = clearanceDate,
            Entries = new List<BankClearanceDocRefDto>
            {
                new() { DocumentType = "SalesInvoice", DocumentId = invoiceId },
            },
        });
        cleared.UpdatedCount.ShouldBe(1);
        postedSiJe.ClearanceDate.ShouldBe(clearanceDate);
        cancelledSiJe.ClearanceDate.ShouldBeNull();
    }

    [Fact]
    public async Task UpcomingPaymentsDue_ConvertsFxSummaryTotalsToBaseCurrencyAndScopesNext30Days()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var overdueUsd = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-USD-OVER", today.AddDays(-15))
        {
            DueDate = today.AddDays(-3),
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        overdueUsd.AddItem(itemId, "Cloud License", 1m, 100m, 0m);
        overdueUsd.Submit();
        overdueUsd.Post();

        var dueSoonMyr = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-MYR-SOON", today.AddDays(-2))
        {
            DueDate = today.AddDays(10),
            CurrencyCode = "MYR",
            ExchangeRate = 1m,
        };
        dueSoonMyr.AddItem(itemId, "Local Service", 1m, 300m, 0m);
        dueSoonMyr.Submit();
        dueSoonMyr.Post();

        var dueDay45Myr = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-MYR-45D", today)
        {
            DueDate = today.AddDays(45),
            CurrencyCode = "MYR",
            ExchangeRate = 1m,
        };
        dueDay45Myr.AddItem(itemId, "Future Batch", 1m, 1000m, 0m);
        dueDay45Myr.Submit();
        dueDay45Myr.Post();

        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { overdueUsd, dueSoonMyr, dueDay45Myr }.AsQueryable()));
        var suppRepo = Substitute.For<IRepository<Supplier, Guid>>();
        suppRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { new Supplier(supplierId, companyId, "Global Vendor") }.AsQueryable()));

        var svc = new UpcomingPaymentsDueAppService(piRepo, suppRepo);

        var report = await svc.GetReportAsync(new GetUpcomingPaymentsDueInput
        {
            CompanyId = companyId,
            DaysAhead = 60,
        });

        report.InvoiceCount.ShouldBe(3);
        report.TotalOverdue.ShouldBe(450m);
        report.TotalDueNext30Days.ShouldBe(750m);
        var usdRow = report.Invoices.Single(i => i.InvoiceNumber == "PI-USD-OVER");
        usdRow.CurrencyCode.ShouldBe("USD");
        usdRow.OutstandingAmount.ShouldBe(100m);
    }
}
