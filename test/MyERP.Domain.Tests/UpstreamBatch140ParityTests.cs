using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.Entities;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

public class UpstreamBatch140ParityTests
{
    [Fact]
    public void SalesInvoice_ResolvePosPaymentGlNetting_NetsOnlyMatchingChangeAccountOrEmitsChangeGl()
    {
        // Per ERPNext PR #71548: when post_change_gl_entries is off, net change from the payment
        // whose account matches AccountForChangeAmount without mutating input; if no payment matches
        // that account (e.g., card-only payment with cash change account), still emit separate change GL.
        var cashAccountId = Guid.NewGuid();
        var cardAccountId = Guid.NewGuid();

        var cashPayment = new PosPaymentGlRowInput(cashAccountId, BaseAmount: 100m, TransactionAmount: 100m);
        var cardPayment = new PosPaymentGlRowInput(cardAccountId, BaseAmount: 50m, TransactionAmount: 50m);

        var netted = SalesInvoice.ResolvePosPaymentGlNetting(
            new[] { cashPayment, cardPayment },
            accountForChangeAmountId: cashAccountId,
            baseChangeAmount: 20m,
            postChangeGlEntries: false);
        netted.EmitSeparateChangeGlEntries.ShouldBeFalse();
        netted.PaymentEntries.Count.ShouldBe(2);
        netted.PaymentEntries[0].EffectiveBaseAmount.ShouldBe(80m);
        netted.PaymentEntries[1].EffectiveBaseAmount.ShouldBe(50m);
        cashPayment.BaseAmount.ShouldBe(100m); // original input never mutated

        // Card-only payment while change account is Cash -> no matching payment -> emit separate change GL
        var fallback = SalesInvoice.ResolvePosPaymentGlNetting(
            new[] { cardPayment },
            accountForChangeAmountId: cashAccountId,
            baseChangeAmount: 10m,
            postChangeGlEntries: false);
        fallback.EmitSeparateChangeGlEntries.ShouldBeTrue();
        fallback.PaymentEntries.Single().EffectiveBaseAmount.ShouldBe(50m);

        // When postChangeGlEntries is true -> never net off payment, always emit separate change GL
        var explicitChangeGl = SalesInvoice.ResolvePosPaymentGlNetting(
            new[] { cashPayment },
            accountForChangeAmountId: cashAccountId,
            baseChangeAmount: 20m,
            postChangeGlEntries: true);
        explicitChangeGl.EmitSeparateChangeGlEntries.ShouldBeTrue();
        explicitChangeGl.PaymentEntries.Single().EffectiveBaseAmount.ShouldBe(100m);
    }

    [Fact]
    public async Task PosConsolidation_DisablesAutoWriteOffFlagAndSumsPerInvoiceWriteOffs()
    {
        // Per ERPNext PR #70419: consolidated POS Sales Invoice sums per-invoice write-offs and
        // forces WriteOffOutstandingAmountAutomatically = false so unpaid balances are not wiped out.
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var date = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);

        var inv1 = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "POS-001", date)
        {
            IsPos = true,
            WriteOffAmount = 0.25m,
        };
        inv1.AddItem(itemId, "Item A", 1m, 100m, 0m);

        var inv2 = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "POS-002", date)
        {
            IsPos = true,
            WriteOffAmount = 0.75m,
        };
        inv2.AddItem(itemId, "Item A", 1m, 100m, 0m);

        var invoiceRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        invoiceRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { inv1, inv2 }.AsQueryable()));
        var svc = new PosConsolidationService(invoiceRepo);
        var results = await svc.ConsolidateAsync(new[] { inv1.Id, inv2.Id }, companyId, customerId, date);

        results.Count.ShouldBe(1);
        results[0].WriteOffAmount.ShouldBe(1.00m);
        results[0].WriteOffOutstandingAmountAutomatically.ShouldBeFalse();
    }

    [Fact]
    public void BillOfMaterials_ExcludesSemiFinishedGoodConsumedByLaterOperationFromRawMaterialCost()
    {
        // Per ERPNext PR #71416: when TrackSemiFinishedGoods is enabled, an intermediate semi-finished
        // good produced at operation 1 and consumed at operation 2 adds no RM cost because op 1's inputs carry it.
        var companyId = Guid.NewGuid();
        var fgId = Guid.NewGuid();
        var sfgId = Guid.NewGuid();
        var rawMat1Id = Guid.NewGuid();
        var rawMat2Id = Guid.NewGuid();

        var bom = new BillOfMaterials(Guid.NewGuid(), companyId, "BOM-SFG-01", fgId)
        {
            TrackSemiFinishedGoods = true,
            WithOperations = true,
        };
        bom.Operations.Add(new BomOperation(Guid.NewGuid(), bom.Id, Guid.NewGuid(), sequenceId: 1, timeInMins: 10m)
        {
            FinishedGoodItemId = sfgId,
            IsFinalFinishedGood = false,
        });
        bom.Operations.Add(new BomOperation(Guid.NewGuid(), bom.Id, Guid.NewGuid(), sequenceId: 2, timeInMins: 15m)
        {
            FinishedGoodItemId = fgId,
            IsFinalFinishedGood = true,
        });

        var madeBy = bom.GetSemiFinishedGoodsFirstOperationIndex();
        madeBy[sfgId].ShouldBe(1);
        madeBy.ContainsKey(fgId).ShouldBeFalse();

        var rmCost = bom.CalculateRawMaterialCostExcludingProducedSemiFinished(new[]
        {
            (ItemId: rawMat1Id, Amount: 40m, OperationRowIndex: 1),
            (ItemId: sfgId, Amount: 40m, OperationRowIndex: 2), // produced at op 1 -> excluded at op 2
            (ItemId: rawMat2Id, Amount: 25m, OperationRowIndex: 2),
        });
        rmCost.ShouldBe(65m);

        // When TrackSemiFinishedGoods is off, all rows count normally
        bom.TrackSemiFinishedGoods = false;
        bom.CalculateRawMaterialCostExcludingProducedSemiFinished(new[]
        {
            (ItemId: rawMat1Id, Amount: 40m, OperationRowIndex: 1),
            (ItemId: sfgId, Amount: 40m, OperationRowIndex: 2),
            (ItemId: rawMat2Id, Amount: 25m, OperationRowIndex: 2),
        }).ShouldBe(105m);
    }

    [Fact]
    public void StockReconciliation_FilterBlockingExistingLedgerEntries_IgnoresPriorDimensionlessOpeningReco()
    {
        // Per ERPNext PR #71498: a second Opening Stock Reconciliation skips prior dimension-less
        // Opening Stock Reconciliation SLEs, while still flagging non-opening or dimension-carrying SLEs.
        var currentRecoId = Guid.NewGuid();
        var priorOpeningId = Guid.NewGuid();
        var receiptId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var whId = Guid.NewGuid();
        var postingDt = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

        var priorOpeningNoDim = new OpeningLedgerEntryCandidate(
            itemId, whId, priorOpeningId, postingDt.AddDays(-1), IsCancelled: false,
            IsOpeningStockReconciliation: true, HasInventoryDimension: false);
        var priorOpeningWithDim = new OpeningLedgerEntryCandidate(
            itemId, whId, priorOpeningId, postingDt.AddDays(-1), IsCancelled: false,
            IsOpeningStockReconciliation: true, HasInventoryDimension: true);
        var normalReceipt = new OpeningLedgerEntryCandidate(
            itemId, whId, receiptId, postingDt.AddDays(-1), IsCancelled: false,
            IsOpeningStockReconciliation: false, HasInventoryDimension: false);
        var cancelledReceipt = new OpeningLedgerEntryCandidate(
            itemId, whId, receiptId, postingDt.AddDays(-1), IsCancelled: true,
            IsOpeningStockReconciliation: false, HasInventoryDimension: false);
        var futureReceipt = new OpeningLedgerEntryCandidate(
            itemId, whId, receiptId, postingDt.AddDays(1), IsCancelled: false,
            IsOpeningStockReconciliation: false, HasInventoryDimension: false);
        var selfEntry = new OpeningLedgerEntryCandidate(
            itemId, whId, currentRecoId, postingDt, IsCancelled: false,
            IsOpeningStockReconciliation: false, HasInventoryDimension: false);

        var blocking = StockReconciliation.FilterBlockingExistingLedgerEntries(
            new[] { priorOpeningNoDim, priorOpeningWithDim, normalReceipt, cancelledReceipt, futureReceipt, selfEntry },
            currentRecoId,
            postingDt);

        blocking.Count.ShouldBe(2);
        blocking.ShouldContain(priorOpeningWithDim);
        blocking.ShouldContain(normalReceipt);
        blocking.ShouldNotContain(priorOpeningNoDim);
    }
}
