using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 90:
/// - StatementOfAccountsAppService.GetSupplierStatementAsync and ProcessBatchStatementAsync
///   include PurchaseInvoice.WriteOffAmount, Customer POS/Loyalty credits, and opposite-sign
///   refund payments (Customer PaymentType.Pay / Supplier PaymentType.Receive).
/// - CashFlowForecastAppService filters current cash balance by AsOfDate and reconciles
///   overdue inflows/outflows into the first forecast period so final CumulativeBalance equals
///   ProjectedClosingBalance.
/// </summary>
public class UpstreamBatch90ParityTests
{
    [Fact]
    public async Task StatementOfAccounts_SupplierWriteOffAndRefundSigns_MatchBetweenDetailAndBatch()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var fromDate = new DateTime(2026, 7, 1);
        var toDate = new DateTime(2026, 7, 31);

        // Purchase Invoice 1000 with 100 write-off -> net payable 900
        var pi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-90-1", new DateTime(2026, 7, 5))
        {
            WriteOffAmount = 100m,
        };
        pi.AddItem(itemId, "Goods", 1m, 1000m, 0m);
        pi.Submit();
        pi.Post();

        // Supplier payment 600 (reduces payable to 300) + Supplier refund 50 (increases payable to 350)
        var payPe = new PaymentEntry(Guid.NewGuid(), companyId, PaymentType.Pay, new DateTime(2026, 7, 10), 600m, Guid.NewGuid(), Guid.NewGuid())
        {
            PartyType = "Supplier",
            PartyId = supplierId,
        };
        payPe.Submit();
        payPe.Post();

        var refundPe = new PaymentEntry(Guid.NewGuid(), companyId, PaymentType.Receive, new DateTime(2026, 7, 15), 50m, Guid.NewGuid(), Guid.NewGuid())
        {
            PartyType = "Supplier",
            PartyId = supplierId,
        };
        refundPe.Submit();
        refundPe.Post();

        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { pi }.AsQueryable()));
        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { payPe, refundPe }.AsQueryable()));
        peRepo.WithDetailsAsync(Arg.Any<Expression<Func<PaymentEntry, object>>[]>())
            .Returns(Task.FromResult(new[] { payPe, refundPe }.AsQueryable()));
        var supRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { new Supplier(supplierId, companyId, "Supply Co") }.AsQueryable()));

        var svc = new StatementOfAccountsAppService(
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            piRepo,
            peRepo,
            Substitute.For<IRepository<Customer, Guid>>(),
            supRepo);

        var detail = await svc.GetSupplierStatementAsync(supplierId, companyId, fromDate, toDate);
        var batch = await svc.ProcessBatchStatementAsync(new BatchStatementOfAccountsInput
        {
            CompanyId = companyId,
            PartyType = "Supplier",
            FromDate = fromDate,
            ToDate = toDate,
        });

        detail.ClosingBalance.ShouldBe(350m);
        batch.Statements.ShouldHaveSingleItem();
        batch.Statements[0].ClosingBalance.ShouldBe(350m);
    }

    [Fact]
    public async Task StatementOfAccounts_BatchCustomer_IncludesPosLoyaltyCreditsAndRefundSign()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var fromDate = new DateTime(2026, 7, 1);
        var toDate = new DateTime(2026, 7, 31);

        // POS Sales Invoice 500, paid 300 in-invoice + 50 loyalty redemption -> net receivable 150
        var posSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-POS-90", new DateTime(2026, 7, 5))
        {
            IsPos = true,
            AmountPaid = 300m,
            LoyaltyRedemptionAmount = 50m,
        };
        posSi.AddItem(itemId, "Retail", 1m, 500m, 0m);
        posSi.Submit();
        posSi.Post();

        // Customer refund 40 (PaymentType.Pay -> increases receivable to 190)
        var refundPe = new PaymentEntry(Guid.NewGuid(), companyId, PaymentType.Pay, new DateTime(2026, 7, 12), 40m, Guid.NewGuid(), Guid.NewGuid())
        {
            PartyType = "Customer",
            PartyId = customerId,
        };
        refundPe.Submit();
        refundPe.Post();

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { posSi }.AsQueryable()));
        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { refundPe }.AsQueryable()));
        peRepo.WithDetailsAsync(Arg.Any<Expression<Func<PaymentEntry, object>>[]>())
            .Returns(Task.FromResult(new[] { refundPe }.AsQueryable()));
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { new Customer(customerId, companyId, "Walk-In Co") }.AsQueryable()));

        var svc = new StatementOfAccountsAppService(
            siRepo,
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            peRepo,
            custRepo,
            Substitute.For<IRepository<Supplier, Guid>>());

        var detail = await svc.GetCustomerStatementAsync(customerId, companyId, fromDate, toDate);
        var batch = await svc.ProcessBatchStatementAsync(new BatchStatementOfAccountsInput
        {
            CompanyId = companyId,
            PartyType = "Customer",
            FromDate = fromDate,
            ToDate = toDate,
        });

        detail.ClosingBalance.ShouldBe(190m);
        batch.Statements.ShouldHaveSingleItem();
        batch.Statements[0].ClosingBalance.ShouldBe(190m);
    }

    [Fact]
    public async Task CashFlowForecast_ExcludesFutureCashJeAndReconcilesOverdueInPeriods()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var fyId = Guid.NewGuid();
        var cashAccountId = Guid.NewGuid();
        var revenueAccountId = Guid.NewGuid();
        var asOfDate = new DateTime(2026, 7, 15);

        var cashAccount = new Account(cashAccountId, companyId, "1110", "Cash", AccountType.Asset)
        {
            AccountSubType = AccountSubType.CashAccount,
        };

        var pastJe = new JournalEntry(Guid.NewGuid(), companyId, fyId, asOfDate.AddDays(-5));
        pastJe.AddLine(cashAccountId, 1000m, true);
        pastJe.AddLine(revenueAccountId, 1000m, false);
        pastJe.Post();

        var futureJe = new JournalEntry(Guid.NewGuid(), companyId, fyId, asOfDate.AddDays(5));
        futureJe.AddLine(cashAccountId, 5000m, true);
        futureJe.AddLine(revenueAccountId, 5000m, false);
        futureJe.Post();

        // Overdue receivable 400 due 3 days before asOfDate
        var overdueSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-OVER-90", asOfDate.AddDays(-20))
        {
            DueDate = asOfDate.AddDays(-3),
        };
        overdueSi.AddItem(itemId, "Consulting", 1m, 400m, 0m);
        overdueSi.Submit();
        overdueSi.Post();

        var accRepo = Substitute.For<IRepository<Account, Guid>>();
        accRepo.GetListAsync(Arg.Any<Expression<Func<Account, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Account> { cashAccount }));
        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { pastJe, futureJe }.AsQueryable()));
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { overdueSi }.AsQueryable()));
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<PurchaseInvoice>().AsQueryable()));
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { new Customer(customerId, companyId, "Acme") }.AsQueryable()));
        var suppRepo = Substitute.For<IRepository<Supplier, Guid>>();
        suppRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Supplier>().AsQueryable()));

        var svc = new CashFlowForecastAppService(siRepo, piRepo, jeRepo, accRepo, custRepo, suppRepo);
        var forecast = await svc.GetForecastAsync(new CashFlowForecastRequestDto
        {
            CompanyId = companyId,
            AsOfDate = asOfDate,
            ForecastDays = 14,
        });

        forecast.CurrentCashBalance.ShouldBe(1000m);
        forecast.TotalExpectedInflows.ShouldBe(400m);
        forecast.ProjectedClosingBalance.ShouldBe(1400m);
        forecast.Periods.Last().CumulativeBalance.ShouldBe(forecast.ProjectedClosingBalance);
    }
}
