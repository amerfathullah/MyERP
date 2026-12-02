using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Sales.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for upstream ERPNext PRs #70291, #70292, #70293, #70294,
/// #70338, #70339, #70340, #70341, and #70392.
/// </summary>
public class UpstreamBatch44ParityTests
{
    // -------------------------------------------------------------------------
    // PR #70392: Deferred accounting — book days of a run cut inside last month on Months basis
    // -------------------------------------------------------------------------

    [Fact]
    public void Pr70392_DeferredMonthsBasis_RunCutInsideLastMonthBooksDaysOfFullMonthNotRemainder()
    {
        // Service: Jan 1 – Feb 15, 2026 (total = 1500, prorate = 45/58, actualMonths = round(2 * 45/58, 1) = 1.6 -> full month = 937.50).
        // Run ends Feb 10 (inside last month, 10 of 28 days).
        // Old bug capped 937.50 to remainder 562.50 FIRST, then multiplied by 10/28 = 200.89.
        // Fixed PR #70392: 937.50 * (10 / 28) = 334.82, then capped against remaining 562.50 -> 334.82.
        var schedule = DeferredAccountingService.ProjectSchedule(
            serviceStartDate: new DateTime(2026, 1, 1),
            serviceEndDate: new DateTime(2026, 2, 15),
            serviceStopDate: null,
            netAmount: 1500m,
            baseNetAmount: 1500m,
            basedOn: "Months",
            postingDate: new DateTime(2026, 2, 10));

        schedule.Count.ShouldBe(2);
        schedule[0].BaseAmount.ShouldBe(937.50m); // Full Jan
        schedule[1].IsLast.ShouldBeFalse();
        schedule[1].BaseAmount.ShouldBe(Math.Round(937.50m * 10m / 28m, 2)); // 334.82, NOT 200.89

        // Remaining days Feb 11 – Feb 15 close the row exactly to 1500
        var remaining = DeferredAccountingService.SimulateUpcomingPeriods(
            serviceStartDate: new DateTime(2026, 1, 1),
            serviceEndDate: new DateTime(2026, 2, 15),
            serviceStopDate: null,
            netAmount: 1500m,
            baseNetAmount: 1500m,
            basedOn: "Months",
            previousPostingDate: new DateTime(2026, 2, 10),
            alreadyBooked: schedule.Sum(p => p.Amount),
            alreadyBookedBase: schedule.Sum(p => p.BaseAmount));

        remaining.Count.ShouldBe(1);
        remaining[0].IsLast.ShouldBeTrue();
        (schedule.Sum(p => p.BaseAmount) + remaining[0].BaseAmount).ShouldBe(1500m);
    }

    [Fact]
    public void Pr70392_DeferredMonthsBasis_SubMonthServiceCapsMonthlyRateAtRowAmount()
    {
        // Service shorter than a month: Jan 1 – Jan 15 (15 days, actualMonths = 0.5 -> raw monthly = 2000 > row 1000).
        // Run ends Jan 10 (10 of 31 days). Monthly rate is capped at row amount 1000 before proration: 1000 * 10/31 = 322.58.
        var schedule = DeferredAccountingService.ProjectSchedule(
            serviceStartDate: new DateTime(2026, 1, 1),
            serviceEndDate: new DateTime(2026, 1, 15),
            serviceStopDate: null,
            netAmount: 1000m,
            baseNetAmount: 1000m,
            basedOn: "Months",
            postingDate: new DateTime(2026, 1, 10));

        schedule.Count.ShouldBe(1);
        schedule[0].IsLast.ShouldBeFalse();
        schedule[0].BaseAmount.ShouldBe(Math.Round(1000m * 10m / 31m, 2));
    }

    // -------------------------------------------------------------------------
    // PR #70340: Refuse supplier/employee Pay payment against net negative references
    // -------------------------------------------------------------------------

    [Fact]
    public void Pr70340_PaymentEntry_RefusesPayAgainstNetNegativeReferencesForPayableParties()
    {
        var companyId = Guid.NewGuid();
        var bankId = Guid.NewGuid();
        var apId = Guid.NewGuid();

        foreach (var partyType in new[] { "Supplier", "Employee" })
        {
            var pe = new PaymentEntry(Guid.NewGuid(), companyId, PaymentType.Pay, DateTime.UtcNow.Date, 100m, bankId, apId)
            {
                PartyType = partyType,
                PartyId = Guid.NewGuid(),
            };
            pe.References.Add(new PaymentEntryReference(Guid.NewGuid(), pe.Id, "PurchaseInvoice", Guid.NewGuid(), 100m, 100m, 100m));
            pe.References.Add(new PaymentEntryReference(Guid.NewGuid(), pe.Id, "PurchaseInvoice", Guid.NewGuid(), -250m, -250m, -250m));

            var ex = Should.Throw<BusinessException>(() => pe.Submit());
            ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
            (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain($"Cannot pay {partyType}");
        }

        // Net positive Supplier Pay is allowed
        var positivePe = new PaymentEntry(Guid.NewGuid(), companyId, PaymentType.Pay, DateTime.UtcNow.Date, 150m, bankId, apId)
        {
            PartyType = "Supplier",
            PartyId = Guid.NewGuid(),
        };
        positivePe.References.Add(new PaymentEntryReference(Guid.NewGuid(), positivePe.Id, "PurchaseInvoice", Guid.NewGuid(), 250m, 250m, 250m));
        positivePe.References.Add(new PaymentEntryReference(Guid.NewGuid(), positivePe.Id, "PurchaseInvoice", Guid.NewGuid(), -100m, -100m, -100m));
        Should.NotThrow(() => positivePe.Submit());

        // Receive against Supplier negative references is allowed (party owes company)
        var receiveFromSupplier = new PaymentEntry(Guid.NewGuid(), companyId, PaymentType.Receive, DateTime.UtcNow.Date, 150m, apId, bankId)
        {
            PartyType = "Supplier",
            PartyId = Guid.NewGuid(),
        };
        receiveFromSupplier.References.Add(new PaymentEntryReference(Guid.NewGuid(), receiveFromSupplier.Id, "PurchaseInvoice", Guid.NewGuid(), -150m, -150m, -150m));
        Should.NotThrow(() => receiveFromSupplier.Submit());
    }

    // -------------------------------------------------------------------------
    // PR #70339: Book early payment discount at the payment exchange rate
    // -------------------------------------------------------------------------

    [Fact]
    public void Pr70339_EarlyPaymentDiscount_UsesPaymentExchangeRateOverDocumentRate()
    {
        // Invoice in USD at document rate 4.00; paid when rate is 4.50; 10% early discount on 100 USD = 10 USD.
        var (paidAfter, receivedAfter, totalDiscount) = PaymentEntryManager.ApplyEarlyPaymentDiscount(
            paidAmount: 100m,
            receivedAmount: 450m,
            paymentType: PaymentType.Receive,
            partyAccountCurrency: "USD",
            bankAccountCurrency: "MYR",
            isMultiCurrency: true,
            documentConversionRate: 4.00m,
            eligibleTermDiscounts: new[] { ("Percentage", 10m, 100m) },
            partyExchangeRate: 4.50m);

        totalDiscount.ShouldBe(10m);
        paidAfter.ShouldBe(90m);
        // Bank side discount = 10 USD * 4.50 (payment rate) = 45 MYR (not 40 MYR at doc rate 4.00)
        receivedAfter.ShouldBe(405m);

        // Discount loss split also scales by paymentRate / documentRate = 4.50 / 4.00 = 1.125
        var discountAcct = Guid.NewGuid();
        var taxAcct = Guid.NewGuid();
        var (rows, baseTotalLoss) = PaymentEntryManager.SplitEarlyPaymentDiscountLoss(
            documentGrandTotal: 110m,
            documentBaseTotal: 400m, // 100 USD * 4.00
            documentTaxes: new[] { (taxAcct, 40m) }, // 10 USD * 4.00
            validDiscounts: new[] { ("Percentage", 10m) },
            paymentType: PaymentType.Receive,
            defaultDiscountAccountId: discountAcct,
            costCenterId: null,
            partyExchangeRate: 4.50m,
            documentConversionRate: 4.00m);

        // Income loss: 400 * 10% * (4.5/4.0) = 45.00; Tax loss: 40 * 10% * (4.5/4.0) = 4.50; Total = 49.50
        rows.Count.ShouldBe(2);
        rows[0].Amount.ShouldBe(45m);
        rows[1].Amount.ShouldBe(4.50m);
        baseTotalLoss.ShouldBe(49.50m);

        // Pending discount loss converts multi-currency discount at payment rate (11 USD * 4.50 = 49.50 -> pending = 0)
        var pending = PaymentEntryManager.ResolvePendingEarlyPaymentDiscountLoss(
            discountAmount: 11m,
            baseTotalDiscountLoss: baseTotalLoss,
            isPay: false,
            bookTaxDiscountLoss: true,
            roundOffAccountId: Guid.NewGuid(),
            defaultDiscountAccountId: discountAcct,
            costCenterId: null,
            isMultiCurrency: true,
            partyExchangeRate: 4.50m,
            documentConversionRate: 4.00m);

        pending.ShouldBeNull();
    }

    // -------------------------------------------------------------------------
    // PR #70341: List payment term balances of 0.10 and less
    // -------------------------------------------------------------------------

    [Fact]
    public void Pr70341_FilterOutstandingPaymentTerms_IncludesSmallPositiveBalancesUpToPrecision()
    {
        var invoiceId = Guid.NewGuid();
        var schedules = new List<PaymentScheduleEntry>
        {
            new(Guid.NewGuid(), "SalesInvoice", invoiceId, new DateTime(2026, 1, 10), 50m, 100m, "Term 0.10") { PaidAmount = 99.90m },
            new(Guid.NewGuid(), "SalesInvoice", invoiceId, new DateTime(2026, 1, 20), 25m, 50m, "Term 0.05") { PaidAmount = 49.95m },
            new(Guid.NewGuid(), "SalesInvoice", invoiceId, new DateTime(2026, 1, 25), 25m, 50m, "Term 0.01") { PaidAmount = 49.99m },
            new(Guid.NewGuid(), "SalesInvoice", invoiceId, new DateTime(2026, 1, 30), 0m, 1m, "Term 0.001") { PaidAmount = 0.999m },
            new(Guid.NewGuid(), "SalesInvoice", invoiceId, new DateTime(2026, 2, 1), 0m, 10m, "Term Zero") { PaidAmount = 10m },
        };

        var kept = PaymentEntryManager.FilterOutstandingPaymentTerms(schedules, precision: 2);

        kept.Select(t => t.Description).ShouldBe(new[] { "Term 0.10", "Term 0.05", "Term 0.01" });
    }

    // -------------------------------------------------------------------------
    // PR #70338: Post included tax amounts from one validation/submit pass
    // -------------------------------------------------------------------------

    [Fact]
    public void Pr70338_PaymentEntry_IncludedTaxesAndUnallocatedUpdateInSingleSubmitPass()
    {
        var pe = new PaymentEntry(Guid.NewGuid(), Guid.NewGuid(), PaymentType.Receive, DateTime.UtcNow.Date, 1000m, Guid.NewGuid(), Guid.NewGuid())
        {
            PartyType = "Customer",
            PartyId = Guid.NewGuid(),
            ReceivedAmount = 1000m,
        };
        pe.AddTax(new PaymentEntryTax(Guid.NewGuid(), pe.Id, Guid.NewGuid())
        {
            ChargeType = PaymentTaxChargeType.OnPaidAmount,
            Rate = 10m,
            AddDeductTax = TaxAddDeduct.Add,
            IncludedInPaidAmount = true,
        });

        // Simulate editing PaidAmount & ReceivedAmount after initial draft, then submitting in one pass
        pe.PaidAmount = 3000m;
        pe.ReceivedAmount = 3000m;
        pe.Submit();

        pe.TotalIncludedTaxes.ShouldBe(300m);
        pe.SignedIncludedTaxes.ShouldBe(300m);
        pe.UnallocatedAmount.ShouldBe(2700m);
    }

    // -------------------------------------------------------------------------
    // PR #70291 & PR #70292: Zero-amount DN billing by qty & returned qty in row UOM
    // -------------------------------------------------------------------------

    [Fact]
    public void Pr70291_Pr70292_DeliveryNoteBillingPercentage_ZeroAmountByQtyAndReturnedQtyInRowUom()
    {
        // PR #70292: 10 Boxes (conversionFactor = 12 -> 120 Nos stock). 24 Nos returned in stock UOM = 2 Boxes in row UOM.
        // Net qty = 8 Boxes. Billed 8 Boxes -> 100% billed! (Without UOM conversion, 10 - 24 = negative!)
        var rowId = Guid.NewGuid();
        var returnedInRowUom = DeliveryNoteBillingStatusService.GetReturnedQtyInRowUom(24m, 12m);
        returnedInRowUom.ShouldBe(2m);

        var pctUom = DeliveryNoteBillingStatusService.CalculateDeliveryNoteBillingPercentage(
            new[]
            {
                new DeliveryNoteBillingRow(
                    RowId: rowId,
                    Quantity: 10m,
                    ReturnedQty: 24m,
                    ConversionFactor: 12m,
                    Rate: 100m,
                    Amount: 1000m,
                    BilledAmount: 800m,
                    ReturnedQtyIsStockUom: true)
            });
        pctUom.ShouldBe(100m);

        // PR #70291: Zero-amount Delivery Note bills purely by qty; row delivered against SI (si_detail) counts as invoiced in full.
        var freeRow1 = Guid.NewGuid();
        var freeRow2 = Guid.NewGuid();
        var pctZero = DeliveryNoteBillingStatusService.CalculateDeliveryNoteBillingPercentage(
            new[]
            {
                new DeliveryNoteBillingRow(freeRow1, Quantity: 4m, ReturnedQty: 0m, ConversionFactor: 1m, Rate: 0m, Amount: 0m, BilledAmount: 0m, SalesInvoiceItemId: Guid.NewGuid()),
                new DeliveryNoteBillingRow(freeRow2, Quantity: 6m, ReturnedQty: 0m, ConversionFactor: 1m, Rate: 0m, Amount: 0m, BilledAmount: 0m),
            },
            invoicedQtyMap: new Dictionary<Guid, decimal> { [freeRow2] = 3m });

        // (4 + 3) / (4 + 6) = 70%
        pctZero.ShouldBe(70m);
    }

    // -------------------------------------------------------------------------
    // PR #70293: Carry no negative Sales Order billing onto later Delivery Notes
    // -------------------------------------------------------------------------

    [Fact]
    public void Pr70293_NegativeSalesOrderBillingBalanceNeverReducesLaterDeliveryNotes()
    {
        var dn1Item = Guid.NewGuid();
        var dn2Item = Guid.NewGuid();

        var rows = new[]
        {
            new SalesOrderLinkedDeliveryRow(dn1Item, Quantity: 5m, ReturnedQty: 0m, ConversionFactor: 1m, Amount: 500m, DirectBilledAmountAgainstDn: 500m, DirectInvoicedQtyAgainstDn: 5m),
            new SalesOrderLinkedDeliveryRow(dn2Item, Quantity: 5m, ReturnedQty: 0m, ConversionFactor: 1m, Amount: 500m, DirectBilledAmountAgainstDn: 300m, DirectInvoicedQtyAgainstDn: 3m),
        };

        // Credit note directly against SO left SO billed balance at -200 (qty -2)
        var amounts = DeliveryNoteBillingStatusService.DistributeSalesOrderBillingAmountAcrossDeliveryNotes(-200m, rows);
        amounts[dn1Item].ShouldBe(500m);
        amounts[dn2Item].ShouldBe(300m); // Must NOT become 100!

        var qtys = DeliveryNoteBillingStatusService.CalculateInvoicedQtyBasedOnSalesOrder(-2m, rows);
        qtys[dn1Item].ShouldBe(5m);
        qtys[dn2Item].ShouldBe(3m); // Must NOT become 1!

        // OrderBillingPool also refuses to apply a negative remaining pool to later rows
        var pool = new OrderBillingPool(-200m);
        pool.Consume(rowAmount: 500m, alreadyBilledAgainstRow: 300m).ShouldBe(0m);
        pool.RemainingAmount.ShouldBe(-200m);
    }

    // -------------------------------------------------------------------------
    // PR #70294: Do not over-pick a Sales Order partly delivered without a Pick List
    // -------------------------------------------------------------------------

    [Fact]
    public void Pr70294_PickListFromSalesOrder_DoesNotOverPickWhenPartlyDeliveredWithoutPickList()
    {
        var soItemId = Guid.NewGuid();

        // Scenario 1: Order 10; 4 delivered directly WITHOUT Pick List; 3 picked on PL-1 (not yet delivered).
        // Old bug: 10 - max(3, 4) = 6 (over-picks 3!). Fixed: 10 - 3 - (4 - 0) = 3.
        var deliveredByPl = ProductBundleDecompositionService.GetQtyDeliveredByPickLists(new[]
        {
            ((Guid?)soItemId, (Guid?)null, 3m, 0m)
        });
        var remaining = ProductBundleDecompositionService.GetStockQtyToPick(
            orderStockQty: 10m,
            pickedStockQty: 3m,
            deliveredWithoutPickListStockQty: 4m - deliveredByPl.GetValueOrDefault(soItemId, 0m));
        remaining.ShouldBe(3m);

        // Scenario 2: Over-delivery beyond Pick List (PL picked 3, delivered 5 via over-delivery allowance):
        // Only min(5, 3) = 3 was delivered from the pick; the extra 2 were not picked.
        var deliveredOverPick = ProductBundleDecompositionService.GetQtyDeliveredByPickLists(new[]
        {
            ((Guid?)soItemId, (Guid?)null, 3m, 5m)
        });
        deliveredOverPick[soItemId].ShouldBe(3m);
        ProductBundleDecompositionService.GetStockQtyToPick(
            orderStockQty: 10m,
            pickedStockQty: 3m,
            deliveredWithoutPickListStockQty: 5m - deliveredOverPick[soItemId]).ShouldBe(5m);

        // Scenario 3: Repeated bundle component rows — surplus picked on row 1 covers row 2 in order.
        var row1 = Guid.NewGuid();
        var row2 = Guid.NewGuid();
        var bundleRemaining = ProductBundleDecompositionService.GetPackedComponentQuantitiesToPick(
            new[]
            {
                (row1, PackedQty: 4m, PickedQty: 6m, DeliveredByPickListsQty: 0m), // balance = -2 (surplus 2)
                (row2, PackedQty: 4m, PickedQty: 0m, DeliveredByPickListsQty: 0m), // balance = +4 -> covered by 2 -> 2 left
            },
            parentOrderQty: 2m,
            parentDeliveredQty: 0m);

        bundleRemaining[row1].ShouldBe(-2m);
        bundleRemaining[row2].ShouldBe(2m);
    }
}
