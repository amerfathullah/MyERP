using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Inventory.DomainServices;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using MyERP.Sales.EventHandlers;
using MyERP.Telephony;
using MyERP.Telephony.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch248ParityTests
{
    [Fact]
    public async Task DunningAutoResolutionHandler_ResolvesOnSettledOverdueInstallmentAndReopensOnCancel_PR71703()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var sched1Id = Guid.NewGuid();
        var sched2Id = Guid.NewGuid();

        var invoice = new SalesInvoice(invoiceId, companyId, customerId, "SI-DUN-248", new DateTime(2026, 11, 1));
        invoice.AddItem(Guid.NewGuid(), "Service", 1m, 1000m, 0m);
        invoice.Submit();
        invoice.Post();

        // Two installments: 500 due Nov 15 (overdue), 500 due Dec 30 (future)
        var sched1 = new PaymentScheduleEntry(sched1Id, "SalesInvoice", invoiceId, new DateTime(2026, 11, 15), 50m, 500m, "1st");
        var sched2 = new PaymentScheduleEntry(sched2Id, "SalesInvoice", invoiceId, new DateTime(2026, 12, 30), 50m, 500m, "2nd");

        // Dunning covers ONLY the overdue 1st installment (with 0 dunning fee so resolution depends solely on installment)
        var dunning = new Dunning(Guid.NewGuid(), companyId, customerId, new DateTime(2026, 12, 1), 1);
        dunning.AddOverduePayment(invoiceId, 500m, new DateTime(2026, 11, 15), 16, sched1Id);
        dunning.Submit();

        // Untagged payment of 500 settles invoice from 1000 down to 500 (still > 0 overall, but settles oldest installment sched1!)
        invoice.AmountPaid = 500m;

        var dunningRepo = Substitute.For<IRepository<Dunning, Guid>>();
        var invoiceRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        var scheduleRepo = Substitute.For<IRepository<PaymentScheduleEntry, Guid>>();

        dunningRepo.WithDetailsAsync().Returns(_ => Task.FromResult(new List<Dunning> { dunning }.AsQueryable()));
        invoiceRepo.GetQueryableAsync().Returns(_ => Task.FromResult(new List<SalesInvoice> { invoice }.AsQueryable()));
        scheduleRepo.GetQueryableAsync().Returns(_ => Task.FromResult(new List<PaymentScheduleEntry> { sched1, sched2 }.AsQueryable()));

        var handler = new DunningAutoResolutionHandler(
            dunningRepo,
            invoiceRepo,
            NullLogger<DunningAutoResolutionHandler>.Instance,
            scheduleRepo);

        var pe = new PaymentEntry(Guid.NewGuid(), companyId, PaymentType.Receive, new DateTime(2026, 12, 2), 500m, Guid.NewGuid(), Guid.NewGuid())
        {
            PartyType = "Customer",
            PartyId = customerId,
        };

        await handler.HandleEventAsync(new PaymentEntryPostedEvent(pe));
        dunning.Status.ShouldBe(DocumentStatus.Posted); // Auto-resolved even though invoice still has 500 future installment

        // Cancelling the untagged payment restores invoice outstanding to 1000 -> sched1 unpaid again -> Dunning reopens
        invoice.AmountPaid = 0m;
        await handler.HandleEventAsync(new PaymentEntryCancelledEvent(pe));
        dunning.Status.ShouldBe(DocumentStatus.Submitted);
    }

    [Fact]
    public void SalesInvoice_ResolvePosReturnDefaultModeOfPayment_AdjustsPartialReturnRefund_PR71709()
    {
        var origInvoiceId = Guid.NewGuid();

        // Case 1: Original POS invoice paid 500 by Card; partial return is -200, copied payment row has -500.
        // pendingAmount = -200 - (-500) = +300 > 0 -> single non-zero paid mode (Card) adjusts to -200.
        var singleMode = SalesInvoice.ResolvePosReturnDefaultModeOfPayment(
            effectiveGrandTotal: -200m,
            totalAdvance: 0m,
            writeOffAmount: 0m,
            partyAccountCurrency: "MYR",
            invoiceCurrency: "MYR",
            conversionRate: 1m,
            returnAgainstId: origInvoiceId,
            defaultModeOfPayment: "Cash",
            currentPayments: new[] { ("Card", -500m, false) });

        singleMode.Count.ShouldBe(1);
        singleMode[0].ModeOfPayment.ShouldBe("Card");
        singleMode[0].Amount.ShouldBe(-200m);

        // Case 2: Original POS invoice paid across two modes (Cash -300, Card -200); partial return is -200.
        // Replaces with default MOP ("Cash") at full totalAmountToPay (-200), NOT pendingAmount (+300).
        var multiMode = SalesInvoice.ResolvePosReturnDefaultModeOfPayment(
            effectiveGrandTotal: -200m,
            totalAdvance: 0m,
            writeOffAmount: 0m,
            partyAccountCurrency: "MYR",
            invoiceCurrency: "MYR",
            conversionRate: 1m,
            returnAgainstId: origInvoiceId,
            defaultModeOfPayment: "Cash",
            currentPayments: new[] { ("Cash", -300m, true), ("Card", -200m, false) });

        multiMode.Count.ShouldBe(1);
        multiMode[0].ModeOfPayment.ShouldBe("Cash");
        multiMode[0].Amount.ShouldBe(-200m);
        multiMode[0].IsDefault.ShouldBeTrue();

        // Case 3: Cross-currency advance (-80 MYR @ FX 4 = -20 USD) subtracted from -200 USD return -> -180 USD
        var fxMode = SalesInvoice.ResolvePosReturnDefaultModeOfPayment(
            effectiveGrandTotal: -200m,
            totalAdvance: -80m,
            writeOffAmount: 0m,
            partyAccountCurrency: "MYR",
            invoiceCurrency: "USD",
            conversionRate: 4m,
            returnAgainstId: origInvoiceId,
            defaultModeOfPayment: "Cash",
            currentPayments: new[] { ("Card", -500m, false) });

        fxMode.Single().Amount.ShouldBe(-180m);
    }

    [Fact]
    public void SubcontractingInwardOrder_MergesRepeatedMaterialRowsAndProposesProportionalLossQty_PR71967()
    {
        var fg1 = Guid.NewGuid();
        var rmSteel = Guid.NewGuid();
        var rmPaint = Guid.NewGuid();

        var merged = SubcontractingInwardOrder.MergeRepeatedInwardRawMaterialRows(new[]
        {
            (fg1, rmSteel, 3m),
            (fg1, rmSteel, 2m),
            (fg1, rmPaint, 1.5m),
        });

        merged.Count.ShouldBe(2);
        merged.Single(r => r.RmItemId == rmSteel).RequiredQty.ShouldBe(5m);
        merged.Single(r => r.RmItemId == rmPaint).RequiredQty.ShouldBe(1.5m);

        // Merged row required 5 units for 10 FG units (0.5/FG across both BOM rows).
        // With process loss of 2 FG units, proportional loss = 5 * 2 / 10 = 1 unit.
        // Already received 5 -> proposed receipt qty = 5 - 5 + 0 + 1 = 1 unit.
        var detailId = Guid.NewGuid();
        var whId = Guid.NewGuid();
        var proposals = SubcontractingInwardOrder.ProposeCustomerProvidedMaterialReceiptQuantitiesProportional(new[]
        {
            (detailId, rmSteel, true, RequiredQty: 5m, ReceivedQty: 5m, ReturnedQty: 0m, FgQty: 10m, FgConversionFactor: 1m, FgProcessLossQty: 2m, (Guid?)whId)
        });

        proposals.Count.ShouldBe(1);
        proposals[0].ProposedQty.ShouldBe(1m);
    }

    [Fact]
    public void InventoryDimensionValidation_EnforcesServerMandatoryAndSkipsNonStockInvoices_PR71878_PR71879()
    {
        var rules = new[]
        {
            new InventoryDimensionRule("Rack", "rack", "Rack", row => row.SourceWarehouseId.HasValue),
        };
        var whId = Guid.NewGuid();
        var missingRow = new InventoryDimensionRowSnapshot(1, IsStockItem: true, new Dictionary<string, string?>(), SourceWarehouseId: whId);
        var serviceRow = new InventoryDimensionRowSnapshot(2, IsStockItem: false, new Dictionary<string, string?>(), SourceWarehouseId: whId);
        var populatedRow = new InventoryDimensionRowSnapshot(1, IsStockItem: true, new Dictionary<string, string?> { ["rack"] = "R-01" }, SourceWarehouseId: whId);

        // StockEntry with missing dimension on stock row throws
        var ex = Should.Throw<BusinessException>(() =>
            InventoryDimensionValidationService.ValidateMandatoryDimensions(
                "StockEntry", isCancelled: false, isDraft: false, ignoreMandatory: false, updateStock: true, rules, new[] { missingRow }));
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Row #1: Rack is mandatory for the Inventory Dimension Rack.");

        // Non-stock/service row skipped
        Should.NotThrow(() =>
            InventoryDimensionValidationService.ValidateMandatoryDimensions(
                "StockEntry", isCancelled: false, isDraft: false, ignoreMandatory: false, updateStock: true, rules, new[] { serviceRow }));

        // Populated dimension passes
        Should.NotThrow(() =>
            InventoryDimensionValidationService.ValidateMandatoryDimensions(
                "StockEntry", isCancelled: false, isDraft: false, ignoreMandatory: false, updateStock: true, rules, new[] { populatedRow }));

        // PR #71879: SalesInvoice / PurchaseInvoice with updateStock = false skips check
        Should.NotThrow(() =>
            InventoryDimensionValidationService.ValidateMandatoryDimensions(
                "SalesInvoice", isCancelled: false, isDraft: false, ignoreMandatory: false, updateStock: false, rules, new[] { missingRow }));
        Should.NotThrow(() =>
            InventoryDimensionValidationService.ValidateMandatoryDimensions(
                "PurchaseInvoice", isCancelled: false, isDraft: false, ignoreMandatory: false, updateStock: false, rules, new[] { missingRow }));

        // SalesInvoice with updateStock = true enforces check
        Should.Throw<BusinessException>(() =>
            InventoryDimensionValidationService.ValidateMandatoryDimensions(
                "SalesInvoice", isCancelled: false, isDraft: false, ignoreMandatory: false, updateStock: true, rules, new[] { missingRow }));

        // Draft with ignoreMandatory = true skips check, but submit (isDraft = false) enforces it
        Should.NotThrow(() =>
            InventoryDimensionValidationService.ValidateMandatoryDimensions(
                "DeliveryNote", isCancelled: false, isDraft: true, ignoreMandatory: true, updateStock: true, rules, new[] { missingRow }));
        Should.Throw<BusinessException>(() =>
            InventoryDimensionValidationService.ValidateMandatoryDimensions(
                "DeliveryNote", isCancelled: false, isDraft: false, ignoreMandatory: true, updateStock: true, rules, new[] { missingRow }));

        // Cancel never blocked
        Should.NotThrow(() =>
            InventoryDimensionValidationService.ValidateMandatoryDimensions(
                "StockEntry", isCancelled: true, isDraft: false, ignoreMandatory: false, updateStock: true, rules, new[] { missingRow }));
    }

    [Fact]
    public void CallLogAppService_PermissionScope_LimitsEmployeesToOwnCallsUnlessEmployeePermitted_PR72116()
    {
        var emp1UserId = Guid.NewGuid();
        var emp2UserId = Guid.NewGuid();
        var emp2Id = Guid.NewGuid();

        var ownCall = new CallLog(Guid.NewGuid(), "C-1", "+6011", "+6012", employeeUserId: emp1UserId);
        var otherReceivedCall = new CallLog(Guid.NewGuid(), "C-2", "+6013", "+6014", employeeUserId: emp2UserId, callReceivedByEmployeeId: emp2Id);
        var unassignedOtherCall = new CallLog(Guid.NewGuid(), "C-3", "+6015", "+6016", employeeUserId: emp2UserId);

        var allLogs = new[] { ownCall, otherReceivedCall, unassignedOtherCall }.AsQueryable();

        // Plain employee (no Employee user permission, not unrestricted): sees ONLY own call
        CallLogAppService.CanAccessCallLog(ownCall, emp1UserId, hasUnrestrictedAccess: false, hasEmployeeUserPermission: false).ShouldBeTrue();
        CallLogAppService.CanAccessCallLog(otherReceivedCall, emp1UserId, hasUnrestrictedAccess: false, hasEmployeeUserPermission: false).ShouldBeFalse();
        CallLogAppService.CanAccessCallLog(unassignedOtherCall, emp1UserId, hasUnrestrictedAccess: false, hasEmployeeUserPermission: false).ShouldBeFalse();

        var plainVisible = CallLogAppService.ApplyCallLogPermissionScope(allLogs, emp1UserId, hasUnrestrictedAccess: false, hasEmployeeUserPermission: false).ToList();
        plainVisible.Select(c => c.CallId).ShouldBe(new[] { "C-1" });

        // Employee WITH Employee user permission: sees own calls + received calls
        CallLogAppService.CanAccessCallLog(otherReceivedCall, emp1UserId, hasUnrestrictedAccess: false, hasEmployeeUserPermission: true).ShouldBeTrue();
        var permittedVisible = CallLogAppService.ApplyCallLogPermissionScope(allLogs, emp1UserId, hasUnrestrictedAccess: false, hasEmployeeUserPermission: true).ToList();
        permittedVisible.Select(c => c.CallId).ShouldBe(new[] { "C-1", "C-2" });

        // Unrestricted user sees all calls
        var adminVisible = CallLogAppService.ApplyCallLogPermissionScope(allLogs, emp1UserId, hasUnrestrictedAccess: true, hasEmployeeUserPermission: false).ToList();
        adminVisible.Count.ShouldBe(3);
    }
}
