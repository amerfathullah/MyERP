using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Manufacturing.DomainServices;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Tax.DomainServices;
using MyERP.Tax.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Xunit;

namespace MyERP;

public class UpstreamBatch119ParityTests
{
    private static IAbpLazyServiceProvider BuildLazy()
    {
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var currentTenant = Substitute.For<ICurrentTenant>();
        currentTenant.Id.Returns((Guid?)null);

        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<IGuidGenerator>()).Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(currentTenant);
        lazy.LazyGetService<ICurrentTenant>().Returns(currentTenant);
        lazy.LazyGetService<ICurrentTenant>(Arg.Any<Func<IServiceProvider, object>>()).Returns(currentTenant);
        return lazy;
    }

    [Fact]
    public void WorkOrder_ValidateMandatoryWarehouses_RequiresSourceWarehouseOnRequiredItems_PR70378()
    {
        var manager = new WorkOrderManager(null!, null!, null!);
        var woId = Guid.NewGuid();
        var wo = new WorkOrder(woId, Guid.NewGuid(), "WO-119", Guid.NewGuid(), Guid.NewGuid(), 10m)
        {
            WipWarehouseId = Guid.NewGuid(),
            FgWarehouseId = Guid.NewGuid(),
        };
        wo.RequiredItems.Add(new WorkOrderItem(Guid.NewGuid(), woId, Guid.NewGuid(), "Steel Plate", 5m)
        {
            SourceWarehouseId = Guid.NewGuid(),
        });
        wo.RequiredItems.Add(new WorkOrderItem(Guid.NewGuid(), woId, Guid.NewGuid(), "Copper Bolt", 20m)
        {
            SourceWarehouseId = null,
        });

        var ex = Should.Throw<BusinessException>(() => manager.ValidateMandatoryWarehouses(wo));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        ex.Data["detail"]!.ToString()!.ShouldContain("Row #2");
        ex.Data["detail"]!.ToString()!.ShouldContain("Copper Bolt");

        // Once every required item has a SourceWarehouseId, validation passes.
        wo.RequiredItems[1].SourceWarehouseId = Guid.NewGuid();
        Should.NotThrow(() => manager.ValidateMandatoryWarehouses(wo));
    }

    [Fact]
    public async Task PaymentOrder_MakePaymentRecords_ForeignCurrencySupplierBooksMultiCurrencyAndGainLoss_PR70448()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var payableAcctId = Guid.NewGuid();
        var bankGlAcctId = Guid.NewGuid();
        var gainLossAcctId = Guid.NewGuid();
        var bankAcctId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var prId = Guid.NewGuid();
        var piId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 12, 5);

        var company = new Company(companyId, "MYR Co")
        {
            CurrencyCode = "MYR",
            ExchangeGainLossAccountId = gainLossAcctId,
        };
        var supplier = new Supplier(supplierId, companyId, "USD Vendor")
        {
            DefaultPayableAccountId = payableAcctId,
            DefaultCurrency = "USD",
        };
        var payableGl = new Account(payableAcctId, companyId, "2010", "Creditors USD", AccountType.Liability)
        {
            Currency = "USD",
        };
        var bankGl = new Account(bankGlAcctId, companyId, "1010", "USD Bank GL", AccountType.Asset)
        {
            Currency = "USD",
        };
        var bankAccount = new BankAccount(bankAcctId, companyId, "USD Bank", bankGlAcctId, "Maybank USD")
        {
            CurrencyCode = "USD",
        };
        var fy = new FiscalYear(Guid.NewGuid(), companyId, "FY2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));

        // Invoice booked at 4.50 MYR/USD; payment date rate is 4.40 MYR/USD -> 10.00 MYR exchange gain on USD 100
        var purchaseInvoice = new PurchaseInvoice(piId, companyId, supplierId, "PI-119", new DateTime(2026, 11, 15))
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.50m,
        };
        var paymentRequest = new PaymentRequest(prId, companyId, "PurchaseInvoice", piId, supplierId, "Supplier", 100m)
        {
            Currency = "USD",
            ReferenceNumber = "PI-119",
        };

        var order = new PaymentOrder(orderId, companyId, PaymentOrderType.PaymentRequest, postingDate, bankAcctId)
        {
            OrderNumber = "PMO-119-FX",
        };
        order.AddReference("PaymentRequest", prId, 100m, supplierId, "Bank Transfer", bankAcctId, "REF-FX");
        order.Submit();

        var orderRepo = Substitute.For<IRepository<PaymentOrder, Guid>>();
        orderRepo.WithDetailsAsync().Returns(Task.FromResult(new[] { order }.AsQueryable()));

        var supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supplierRepo.GetAsync(supplierId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(supplier);

        var bankRepo = Substitute.For<IRepository<BankAccount, Guid>>();
        bankRepo.GetAsync(bankAcctId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(bankAccount);

        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { fy }.AsQueryable()));

        JournalEntry? insertedJe = null;
        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.WithDetailsAsync(Arg.Any<Expression<Func<JournalEntry, object>>[]>())
            .Returns(Task.FromResult(Array.Empty<JournalEntry>().AsQueryable()));
        jeRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<JournalEntry>().AsQueryable()));
        jeRepo.InsertAsync(Arg.Any<JournalEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                insertedJe = ci.Arg<JournalEntry>();
                return Task.FromResult(insertedJe);
            });

        var prRepo = Substitute.For<IRepository<PaymentRequest, Guid>>();
        prRepo.FindAsync(prId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(paymentRequest);

        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.FindAsync(piId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(purchaseInvoice);

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var acctRepo = Substitute.For<IRepository<Account, Guid>>();
        acctRepo.FindAsync(payableAcctId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(payableGl);
        acctRepo.FindAsync(bankGlAcctId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(bankGl);

        var fxRepo = Substitute.For<IRepository<CurrencyExchange, Guid>>();
        fxRepo.GetQueryableAsync().Returns(Task.FromResult(new[]
        {
            new CurrencyExchange(Guid.NewGuid(), "USD", "MYR", 4.40m, new DateTime(2026, 12, 5))
        }.AsQueryable()));
        var fxProvider = Substitute.For<ICurrencyExchangeProvider>();
        fxProvider.FetchRateAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime>())
            .Returns(Task.FromResult<decimal?>(null));
        var fxService = new CurrencyExchangeService(fxRepo, fxProvider, Substitute.For<ILogger<CurrencyExchangeService>>());

        var lazy = BuildLazy();
        lazy.LazyGetService<IRepository<Company, Guid>>().Returns(companyRepo);
        lazy.LazyGetService<IRepository<Account, Guid>>().Returns(acctRepo);
        lazy.LazyGetService<IRepository<PurchaseInvoice, Guid>>().Returns(piRepo);
        lazy.LazyGetService<CurrencyExchangeService>().Returns(fxService);

        var svc = new PaymentOrderAppService(
            orderRepo,
            supplierRepo,
            bankRepo,
            fyRepo,
            jeRepo,
            prRepo,
            Substitute.For<IRepository<PaymentEntry, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>())
        { LazyServiceProvider = lazy };

        await svc.MakePaymentRecordsAsync(orderId, new MakePaymentRecordsDto { SupplierId = supplierId });

        insertedJe.ShouldNotBeNull();
        insertedJe!.IsMultiCurrency.ShouldBeTrue();
        insertedJe.TotalDebit.ShouldBe(450m);
        insertedJe.TotalCredit.ShouldBe(450m);

        var payableLine = insertedJe.Lines.Single(l => l.AccountId == payableAcctId);
        payableLine.AccountCurrency.ShouldBe("USD");
        payableLine.AmountInAccountCurrency.ShouldBe(100m);
        payableLine.ExchangeRate.ShouldBe(4.50m);
        payableLine.Amount.ShouldBe(450m);
        payableLine.IsDebit.ShouldBeTrue();

        var bankLine = insertedJe.Lines.Single(l => l.AccountId == bankGlAcctId);
        bankLine.AccountCurrency.ShouldBe("USD");
        bankLine.AmountInAccountCurrency.ShouldBe(100m);
        bankLine.ExchangeRate.ShouldBe(4.40m);
        bankLine.Amount.ShouldBe(440m);
        bankLine.IsDebit.ShouldBeFalse();

        var gainLine = insertedJe.Lines.Single(l => l.AccountId == gainLossAcctId);
        gainLine.Amount.ShouldBe(10m);
        gainLine.IsDebit.ShouldBeFalse();
    }

    [Fact]
    public void TaxesAndTotals_GetTotalForDiscountAmount_ExcludesActualChargeThroughIntermediateNetTotalRow_PR70471()
    {
        // Row 1: Actual 20 -> cumulative actual = 20
        // Row 2: On Net Total 10% (tax 100 on net 1000) -> no ReferenceRowIndex, still recorded with cumulative actual = 20
        // Row 3: On Previous Row Total (ref row 2) 5% -> 5% of (1000 + 20 + 100 = 1120) = 56;
        //        actual share carried via row 2's running total = 5% of 20 = 1. Total actual = 21.
        // Grand Total = 1176 -> discountable base = 1176 - 21 = 1155 (not 1156!)
        var parentId = Guid.NewGuid();
        var taxRows = new List<TransactionTaxRow>
        {
            new(Guid.NewGuid(), "SalesInvoice", parentId, 1, "Freight", "Actual", 20m) { TaxAmount = 20m, Total = 1020m },
            new(Guid.NewGuid(), "SalesInvoice", parentId, 2, "SST", "On Net Total", 10m) { TaxAmount = 100m, Total = 1120m },
            new(Guid.NewGuid(), "SalesInvoice", parentId, 3, "Surcharge", "On Previous Row Total", 5m)
            {
                ReferenceRowIndex = 2,
                TaxAmount = 56m,
                Total = 1176m,
            },
        };

        var discountBase = TaxesAndTotalsService.GetTotalForDiscountAmount(
            netTotal: 1000m,
            grandTotal: 1176m,
            applyDiscountOn: "Grand Total",
            taxRows: taxRows);

        discountBase.ShouldBe(1155m);

        // Net Total discount ignores taxes and returns netTotal directly.
        TaxesAndTotalsService.GetTotalForDiscountAmount(1000m, 1176m, "Net Total", taxRows)
            .ShouldBe(1000m);
    }

    [Fact]
    public void TaxesAndTotals_InclusiveTaxAdjustment_SkippedOnNetTotalDiscount_PR70474()
    {
        var parentId = Guid.NewGuid();
        var inclusiveRow = new TransactionTaxRow(Guid.NewGuid(), "SalesInvoice", parentId, 1, "SST Incl", "On Net Total", 10m)
        {
            IncludedInPrintRate = true,
            TaxAmount = 9.09m,
            TaxAmountAfterDiscount = 8.18m,
            Total = 98.98m,
        };

        // Net Total discount: skip adjustment so inclusive grand total is not inflated by tax on discount.
        TaxesAndTotalsService.ShouldAdjustGrandTotalForInclusiveTax(discountAmountApplied: true, applyDiscountOn: "Net Total")
            .ShouldBeFalse();
        TaxesAndTotalsService.CalculateInclusiveTaxGrandTotalDiff(
                documentTotal: 100m,
                taxRows: new[] { inclusiveRow },
                discountAmountApplied: true,
                applyDiscountOn: "Net Total",
                discountAmount: 1m)
            .ShouldBe(0m);

        // Grand Total discount: still computes rounding diff within tolerance (100 - 98.98 - 1 = 0.02).
        TaxesAndTotalsService.ShouldAdjustGrandTotalForInclusiveTax(discountAmountApplied: true, applyDiscountOn: "Grand Total")
            .ShouldBeTrue();
        TaxesAndTotalsService.CalculateInclusiveTaxGrandTotalDiff(
                documentTotal: 100m,
                taxRows: new[] { inclusiveRow },
                discountAmountApplied: true,
                applyDiscountOn: "Grand Total",
                discountAmount: 1m)
            .ShouldBe(0.02m);
    }
}
