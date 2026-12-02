using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.EInvoice;
using MyERP.EInvoice.BackgroundJobs;
using MyERP.EInvoice.Entities;
using MyERP.EInvoice.Services;
using MyERP.Inventory.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 61:
/// - LhdnPendingStatusSyncJob normalizes LHDN status case-insensitively and propagates status + UUID/LongId/QR
///   to consolidated child SalesInvoices.
/// - CustomerRevenueAppService, SupplierPaymentSummaryAppService, and SalesPaymentSummaryAppService convert
///   multi-currency invoices to company currency via ExchangeRate.
/// </summary>
public class UpstreamBatch61ParityTests
{
    [Fact]
    public async Task LhdnPendingStatusSyncJob_NormalizesCaseAndSyncsConsolidatedChildren()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var parentConsolidated = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-CONS-SYNC", DateTime.UtcNow.Date)
        {
            IsConsolidated = true,
            EInvoiceStatus = EInvoiceStatus.Pending,
        };
        parentConsolidated.AddItem(itemId, "Bundle", 1m, 200m, 0m);
        parentConsolidated.Submit();
        parentConsolidated.Post();

        var child1 = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-C1", DateTime.UtcNow.Date)
        {
            ConsolidatedSalesInvoiceId = parentConsolidated.Id,
            EInvoiceStatus = EInvoiceStatus.Pending,
        };
        child1.AddItem(itemId, "POS 1", 1m, 100m, 0m);
        child1.Submit();
        child1.Post();

        var child2 = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-C2", DateTime.UtcNow.Date)
        {
            ConsolidatedSalesInvoiceId = parentConsolidated.Id,
            EInvoiceStatus = EInvoiceStatus.Pending,
        };
        child2.AddItem(itemId, "POS 2", 1m, 100m, 0m);
        child2.Submit();
        child2.Post();

        var sub = new EInvoiceSubmission(Guid.NewGuid(), companyId, "SalesInvoice", parentConsolidated.Id)
        {
            Status = "Pending",
            SubmissionUid = "SUB-SYNC-1",
            DocumentUuid = "UUID-SYNC-1",
        };

        var subRepo = Substitute.For<IRepository<EInvoiceSubmission, Guid>>();
        subRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { sub }.AsQueryable()));
        subRepo.GetAsync(sub.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(sub);

        var lhdnClient = Substitute.For<ILhdnApiClient>();
        lhdnClient.GetAccessTokenAsync("cid", "csec", Arg.Any<LhdnEnvironment>())
            .Returns(Task.FromResult("tok-1"));
        lhdnClient.GetDocumentStatusAsync(Arg.Any<string>(), "SUB-SYNC-1", Arg.Any<LhdnEnvironment>())
            .Returns(Task.FromResult(new LhdnStatusResponse
            {
                IsSuccess = true,
                Status = "VALID", // uppercase from LHDN
                DocumentUuid = "UUID-SYNC-1",
                LongId = "LONG-SYNC-1",
            }));

        var settings = Substitute.For<ISettingProvider>();
        settings.GetOrNullAsync("EInvoice.Environment").Returns("Sandbox");
        settings.GetOrNullAsync("EInvoice.ClientId").Returns("cid");
        settings.GetOrNullAsync("EInvoice.ClientSecret").Returns("csec");

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.FindAsync(parentConsolidated.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(parentConsolidated);
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentConsolidated, child1, child2 }.AsQueryable()));

        var eInvoiceService = new EInvoiceService(
            lhdnClient,
            subRepo,
            Substitute.For<IRepository<LhdnSuccessLog, Guid>>());

        var job = new LhdnPendingStatusSyncJob(
            subRepo,
            eInvoiceService,
            lhdnClient,
            settings,
            NullLogger<LhdnPendingStatusSyncJob>.Instance,
            siRepo,
            null);

        await job.ExecuteAsync(new LhdnPendingStatusSyncJobArgs { CompanyId = companyId });

        parentConsolidated.EInvoiceStatus.ShouldBe(EInvoiceStatus.Valid);
        parentConsolidated.LhdnLongId.ShouldBe("LONG-SYNC-1");
        child1.EInvoiceStatus.ShouldBe(EInvoiceStatus.Valid);
        child1.LhdnUuid.ShouldBe("UUID-SYNC-1");
        child1.LhdnLongId.ShouldBe("LONG-SYNC-1");
        child2.EInvoiceStatus.ShouldBe(EInvoiceStatus.Valid);
        child2.LhdnLongId.ShouldBe("LONG-SYNC-1");
    }

    [Fact]
    public async Task CustomerRevenue_SupplierPaymentSummary_AndSalesPaymentSummary_ConvertFxToCompanyCurrency()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        // Customer USD invoice: 100 USD * 4.5 = 450 MYR (40 paid = 180 MYR, 60 outstanding = 270 MYR)
        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-FX-1", today)
        {
            IsPos = true,
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            AmountPaid = 40m,
            WarehouseId = warehouseId,
        };
        usdSi.AddItem(itemId, "Export", 1m, 100m, 10m); // Net 100, Tax 10, Grand 110 -> Grand 495, Net 450, Tax 45, Paid 180, Out 315
        usdSi.Submit();
        usdSi.Post();

        // Local MYR invoice: 200 MYR (fully paid)
        var myrSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-MYR-1", today)
        {
            IsPos = true,
            CurrencyCode = "MYR",
            ExchangeRate = 1m,
            AmountPaid = 200m,
            WarehouseId = warehouseId,
        };
        myrSi.AddItem(itemId, "Local", 2m, 100m, 0m);
        myrSi.Submit();
        myrSi.Post();

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdSi, myrSi }.AsQueryable()));
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { new Customer(customerId, companyId, "Global Co") }.AsQueryable()));

        var custRevSvc = new CustomerRevenueAppService(siRepo, custRepo);
        var custReport = await custRevSvc.GetReportAsync(new RegisterFilterDto
        {
            CompanyId = companyId,
            FromDate = today.AddDays(-1),
            ToDate = today,
        });
        custReport.Items.ShouldHaveSingleItem();
        custReport.Items[0].TotalRevenue.ShouldBe(695m); // 495 + 200
        custReport.Items[0].TotalPaid.ShouldBe(380m);    // 180 + 200
        custReport.Items[0].TotalOutstanding.ShouldBe(315m);

        // SalesPaymentSummary FX conversion
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { new Warehouse(warehouseId, companyId, "Main WH") }.AsQueryable()));
        var posRepo = Substitute.For<IRepository<PosProfile, Guid>>();
        posRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<PosProfile>().AsQueryable()));
        posRepo.GetListAsync(Arg.Any<System.Linq.Expressions.Expression<Func<PosProfile, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new System.Collections.Generic.List<PosProfile>()));
        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<PaymentEntry>().AsQueryable()));

        var salesPaySvc = new SalesPaymentSummaryAppService(siRepo, whRepo, posRepo, peRepo);
        var salesPayReport = await salesPaySvc.GetReportAsync(new SalesPaymentSummaryFilterDto
        {
            CompanyId = companyId,
            FromDate = today.AddDays(-1),
            ToDate = today,
        });
        salesPayReport.Rows.ShouldHaveSingleItem();
        salesPayReport.TotalNet.ShouldBe(650m);          // 450 + 200
        salesPayReport.TotalTaxes.ShouldBe(45m);         // 45 + 0
        salesPayReport.TotalPaid.ShouldBe(380m);         // 180 + 200
        salesPayReport.TotalOutstanding.ShouldBe(315m);  // 315 + 0

        // SupplierPaymentSummary FX conversion (overdue USD invoice: 100 USD * 4.5 = 450 MYR, 20 paid = 90 MYR, 80 overdue = 360 MYR)
        var usdPi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-FX-1", today.AddDays(-10))
        {
            DueDate = today.AddDays(-2),
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            AmountPaid = 20m,
        };
        usdPi.AddItem(itemId, "Import", 1m, 100m, 0m);
        usdPi.Submit();
        usdPi.Post();

        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdPi }.AsQueryable()));
        var supRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { new Supplier(supplierId, companyId, "Foreign Vendor") }.AsQueryable()));

        var supPaySvc = new SupplierPaymentSummaryAppService(piRepo, supRepo);
        var supReport = await supPaySvc.GetReportAsync(new RegisterFilterDto
        {
            CompanyId = companyId,
            FromDate = today.AddDays(-30),
            ToDate = today,
        });
        supReport.Items.ShouldHaveSingleItem();
        supReport.TotalInvoiced.ShouldBe(450m);
        supReport.TotalPaid.ShouldBe(90m);
        supReport.TotalOutstanding.ShouldBe(360m);
        supReport.TotalOverdueAmount.ShouldBe(360m);
    }
}
