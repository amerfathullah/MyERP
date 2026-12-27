using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.EInvoice;
using MyERP.EInvoice.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using MyERP.Tax.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Linq;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 77:
/// - EInvoiceAppService.GetLhdnVatReportAsync converts FX SalesInvoice &amp; PurchaseInvoice
///   amounts and VAT to MYR base currency via ExchangeRate.
/// - EInvoiceAppService.GetConsolidationCandidatesAsync enforces LHDN RM 10,000 ceiling
///   in MYR base currency (excluding FX invoices whose MYR equivalent exceeds ceiling).
/// - UnreconcilePaymentAppService.SubmitAsync validates allocations against live non-delinked
///   PLE rows belonging to the voucher before mutating state (ERPNext PR #69546), and CancelAsync
///   skips already-relinked PLE rows to avoid double-restoring order AdvancePaid.
/// </summary>
public class UpstreamBatch77ParityTests
{
    [Fact]
    public async Task EInvoiceAppService_LhdnVatReportAndConsolidationCeiling_ConvertFxToMyr()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var customer = new Customer(customerId, companyId, "Walk-In Consumer"); // no TIN -> B2C

        // USD Sales Invoice: 3000 USD net + 180 USD tax = 3180 USD @ 4.5 = 14310 MYR (> RM 10,000 ceiling!)
        var usdSiHigh = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-LHDN-HIGH", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdSiHigh.AddItem(itemId, "Export Goods", 1m, 3000m, 180m);
        usdSiHigh.Submit();
        usdSiHigh.Post();

        // USD Sales Invoice: 1000 USD net + 60 USD tax = 1060 USD @ 4.5 = 4770 MYR (<= RM 10,000 ceiling -> eligible)
        var usdSiLow = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-LHDN-LOW", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdSiLow.AddItem(itemId, "Export Goods", 1m, 1000m, 60m);
        usdSiLow.Submit();
        usdSiLow.Post();

        // USD Purchase Invoice: 200 USD net + 12 USD tax = 212 USD @ 4.0 => 800 MYR base, 48 MYR tax
        var usdPi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-LHDN-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.0m,
        };
        usdPi.AddItem(itemId, "Import Service", 1m, 200m, 12m);
        usdPi.Submit();
        usdPi.Post();

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesInvoice, object>>[]>())
            .Returns(Task.FromResult(new[] { usdSiHigh, usdSiLow }.AsQueryable()));
        siRepo.GetQueryableAsync()
            .Returns(Task.FromResult(new[] { usdSiHigh, usdSiLow }.AsQueryable()));

        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.WithDetailsAsync(Arg.Any<Expression<Func<PurchaseInvoice, object>>[]>())
            .Returns(Task.FromResult(new[] { usdPi }.AsQueryable()));

        var consolRepo = Substitute.For<IRepository<EInvoiceConsolidation, Guid>>();
        consolRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<EInvoiceConsolidation>().AsQueryable()));

        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { customer }.AsQueryable()));

        var taxCatRepo = Substitute.For<IRepository<TaxCategory, Guid>>();
        taxCatRepo.GetListAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<TaxCategory>()));

        var asyncExecuter = Substitute.For<IAsyncQueryableExecuter>();
        asyncExecuter.ToListAsync(Arg.Any<IQueryable<SalesInvoice>>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<IQueryable<SalesInvoice>>().ToList()));
        asyncExecuter.ToListAsync(Arg.Any<IQueryable<PurchaseInvoice>>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<IQueryable<PurchaseInvoice>>().ToList()));
        asyncExecuter.ToListAsync(Arg.Any<IQueryable<ConsolidationCandidateDto>>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<IQueryable<ConsolidationCandidateDto>>().ToList()));

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IAsyncQueryableExecuter>().Returns(asyncExecuter);
        lazy.LazyGetRequiredService<IRepository<TaxCategory, Guid>>().Returns(taxCatRepo);
        lazy.LazyGetService<IRepository<TaxCategory, Guid>>().Returns(taxCatRepo);

        var svc = new EInvoiceAppService(
            null!, null!, null!, null!, null!, null!,
            Substitute.For<IRepository<EInvoiceSubmission, Guid>>(),
            consolRepo,
            Substitute.For<IRepository<LhdnSuccessLog, Guid>>(),
            siRepo,
            piRepo,
            custRepo,
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>(),
            Substitute.For<ISettingProvider>())
        {
            LazyServiceProvider = lazy,
        };

        // 1. LHDN VAT Report converts FX sales & purchases to MYR
        var vatReport = await svc.GetVatReportAsync(new LhdnVatReportRequestDto
        {
            CompanyId = companyId,
            FromDate = today.AddDays(-1),
            ToDate = today,
        });
        // Sales: (3000 + 1000) * 4.5 = 18000 MYR base, (180 + 60) * 4.5 = 1080 MYR tax
        vatReport.TotalSalesAmount.ShouldBe(18000m);
        vatReport.TotalSalesVat.ShouldBe(1080m);
        // Purchases: 200 * 4.0 = 800 MYR base, 12 * 4.0 = 48 MYR tax
        vatReport.TotalPurchaseAmount.ShouldBe(800m);
        vatReport.TotalPurchaseVat.ShouldBe(48m);

        // 2. Consolidation candidates enforce RM 10,000 ceiling in MYR base currency
        var candidates = await svc.GetConsolidationCandidatesAsync(new GetConsolidationCandidatesInputDto
        {
            CompanyId = companyId,
            FromDate = today.AddDays(-1),
            ToDate = today,
            MaxAmount = 10000m,
        });
        var eligible = candidates.ShouldHaveSingleItem();
        eligible.InvoiceId.ShouldBe(usdSiLow.Id);
    }

    [Fact]
    public async Task UnreconcilePaymentAppService_SubmitAsync_RejectsDelinkedOrMismatchedPle()
    {
        var companyId = Guid.NewGuid();
        var peId = Guid.NewGuid();
        var otherPeId = Guid.NewGuid();
        var siId = Guid.NewGuid();
        var delinkedPleId = Guid.NewGuid();
        var wrongVoucherPleId = Guid.NewGuid();

        // Already-delinked PLE
        var delinkedPle = new PaymentLedgerEntry(
            delinkedPleId, companyId, DateTime.UtcNow.Date,
            Guid.NewGuid(), "Customer", Guid.NewGuid(),
            "PaymentEntry", peId, "SalesInvoice", siId,
            100m, 100m, "MYR")
        {
            Delinked = true,
        };

        var unreconDelinked = new UnreconcilePayment(Guid.NewGuid(), companyId, UnreconcileVoucherType.PaymentEntry, peId);
        unreconDelinked.AddAllocation(delinkedPleId, "SalesInvoice", siId, 100m);

        // PLE belonging to a different payment entry
        var wrongPle = new PaymentLedgerEntry(
            wrongVoucherPleId, companyId, DateTime.UtcNow.Date,
            Guid.NewGuid(), "Customer", Guid.NewGuid(),
            "PaymentEntry", otherPeId, "SalesInvoice", siId,
            100m, 100m, "MYR");

        var unreconWrong = new UnreconcilePayment(Guid.NewGuid(), companyId, UnreconcileVoucherType.PaymentEntry, peId);
        unreconWrong.AddAllocation(wrongVoucherPleId, "SalesInvoice", siId, 100m);

        var unreconRepo = Substitute.For<IRepository<UnreconcilePayment, Guid>>();
        unreconRepo.WithDetailsAsync().Returns(Task.FromResult(new[] { unreconDelinked, unreconWrong }.AsQueryable()));

        var pleRepo = Substitute.For<IRepository<PaymentLedgerEntry, Guid>>();
        pleRepo.GetAsync(delinkedPleId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(delinkedPle));
        pleRepo.GetAsync(wrongVoucherPleId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(wrongPle));

        var postingOrchestrator = Substitute.For<DocumentPostingOrchestrator>();
        var svc = new UnreconcilePaymentAppService(unreconRepo, pleRepo, postingOrchestrator);

        await Should.ThrowAsync<BusinessException>(() => svc.SubmitAsync(unreconDelinked.Id));
        unreconDelinked.Status.ShouldBe(DocumentStatus.Draft);

        await Should.ThrowAsync<BusinessException>(() => svc.SubmitAsync(unreconWrong.Id));
        unreconWrong.Status.ShouldBe(DocumentStatus.Draft);

        await postingOrchestrator.DidNotReceive()
            .ReverseExchangeGainLossJournalEntriesAsync(Arg.Any<string>(), Arg.Any<Guid>());
    }
}
