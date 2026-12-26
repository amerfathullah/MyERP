using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 295 upstream ERPNext fixes:
/// - PR #71423 (pos_profile.py / pos_invoice_merge_log.py / gl_composer.py / sales_and_purchase_return.py):
///   POS change adjustment profile validation, merge account conflict &amp; resolution, balanced GL legs, and return refund exclusion
/// - PR #72163 (purchase_invoice.py / billing_validation.py / purchase_receipt/services/billing_status.py):
///   exclude receipt-neutral debit notes from PR/PO amount billing while always capping debit notes against return rows
/// - PR #72464 (bank_account.py): guard party default_bank_account lookup for party types without the field (e.g. Student/Fees)
/// - PR #72137 (payment_request.py / payment_order.py): deduct billed invoice payments from requestable order amount &amp; cap payment order payout at owed amount
/// </summary>
public class UpstreamBatch295ParityTests
{
    #region PR #71423 — POS Change Adjustment Consolidation, GL & Return Refund

    [Fact]
    public void PosChangeAdjustment_ValidatesProfileMergeAccountGlBalanceAndReturnRefund_PR71423()
    {
        var companyId = Guid.NewGuid();
        var otherCompanyId = Guid.NewGuid();
        var gainAccId = Guid.NewGuid();
        var otherGainAccId = Guid.NewGuid();
        var receivableAccId = Guid.NewGuid();

        // 1. POS Profile ChangeAdjustmentAccount must be P&L, non-group, same company
        PosConsolidationService.ValidatePosProfileChangeAdjustmentAccount(
            companyId, (gainAccId, companyId, false, AccountType.Revenue));

        Should.Throw<BusinessException>(() =>
            PosConsolidationService.ValidatePosProfileChangeAdjustmentAccount(
                companyId, (gainAccId, otherCompanyId, false, AccountType.Revenue)))
            .Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);

        Should.Throw<BusinessException>(() =>
            PosConsolidationService.ValidatePosProfileChangeAdjustmentAccount(
                companyId, (gainAccId, companyId, false, AccountType.Asset)))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // 2. Merge log rejects POS invoices posting change adjustments to different accounts
        Should.Throw<BusinessException>(() =>
            PosConsolidationService.ValidateAndResolveChangeAdjustmentAccountForMerge(new[]
            {
                (0.05m, (Guid?)gainAccId, (string?)"Change Gain A"),
                (-0.10m, (Guid?)otherGainAccId, (string?)"Change Loss B"),
            })).Data["detail"]!.ToString()!.ShouldContain("different accounts");

        // Resolves single account even when last invoice had 0 adjustment and null account
        PosConsolidationService.ValidateAndResolveChangeAdjustmentAccountForMerge(new[]
        {
            (0.05m, (Guid?)gainAccId, (string?)"Change Gain A"),
            (0m, (Guid?)null, (string?)null),
        }).ShouldBe(gainAccId);

        // 3. Balanced double-entry GL legs (gain = DR Receivable / CR Adjustment; loss = DR Adjustment / CR Receivable)
        var gainLegs = PosConsolidationService.BuildChangeAdjustmentGlEntries(
            isPos: true, changeAdjustment: 0.25m, baseChangeAdjustment: 0.25m, receivableAccId, gainAccId);
        gainLegs.Count.ShouldBe(2);
        gainLegs.Sum(l => l.Debit).ShouldBe(gainLegs.Sum(l => l.Credit));
        gainLegs[0].AccountId.ShouldBe(receivableAccId);
        gainLegs[0].Debit.ShouldBe(0.25m);
        gainLegs[1].AccountId.ShouldBe(gainAccId);
        gainLegs[1].Credit.ShouldBe(0.25m);

        var lossLegs = PosConsolidationService.BuildChangeAdjustmentGlEntries(
            isPos: true, changeAdjustment: -0.50m, baseChangeAdjustment: -0.50m, receivableAccId, gainAccId);
        lossLegs.Sum(l => l.Debit).ShouldBe(lossLegs.Sum(l => l.Credit));
        lossLegs[0].AccountId.ShouldBe(receivableAccId);
        lossLegs[0].Credit.ShouldBe(0.50m);
        lossLegs[1].AccountId.ShouldBe(gainAccId);
        lossLegs[1].Debit.ShouldBe(0.50m);

        // 4. POS return excludes both change_amount (4.95) and change_adjustment (0.05) from refund (source paid 200 -> refund -195)
        var (returnPaid, changeByRow) = PosConsolidationService.CalculatePosReturnRefundExcludingChangeAdjustment(
            sourcePaidAmount: 200m,
            sourceChangeAmount: 4.95m,
            sourceChangeAdjustment: 0.05m,
            paymentRows: new[]
            {
                (RowIdx: 1, Amount: 197m, IsChangeRow: false),
                (RowIdx: 2, Amount: 3m, IsChangeRow: true), // smaller than 5.00 total change -> spills 2.00 to row 1
            });
        returnPaid.ShouldBe(-195m);
        changeByRow[2].ShouldBe(3m);
        changeByRow[1].ShouldBe(2m);
    }

    #endregion

    #region PR #72163 — Receipt-Neutral Debit Notes Out of PR Amount Billing

    [Fact]
    public void PurchaseInvoice_ExcludesReceiptNeutralDebitNotesFromAmountBillingAndCapsReturnReferences_PR72163()
    {
        var prItemId = Guid.NewGuid();
        var poItemId = Guid.NewGuid();

        PurchaseInvoice.UpdatesReceiptBilling(isReturn: false, updateBilledAmountInPurchaseReceipt: false).ShouldBeTrue();
        PurchaseInvoice.UpdatesReceiptBilling(isReturn: true, updateBilledAmountInPurchaseReceipt: false).ShouldBeFalse();
        PurchaseInvoice.UpdatesReceiptBilling(isReturn: true, updateBilledAmountInPurchaseReceipt: true).ShouldBeTrue();

        var billedPr = PurchaseInvoice.CalculateBilledAmountAgainstPurchaseReceipt(new[]
        {
            (prItemId, 100m, true, false, false), // regular PI counts
            (prItemId, -40m, true, true, false),  // receipt-neutral debit note excluded
            (prItemId, -10m, true, true, true),   // debit note updating PR counts
            (prItemId, 50m, false, false, false), // draft excluded
        });
        billedPr[prItemId].ShouldBe(90m);

        var billedPo = PurchaseInvoice.CalculateBilledAmountAgainstPurchaseOrderForReceipts(new[]
        {
            (poItemId, (Guid?)null, 200m, true, false, false, false), // direct PO invoice counts
            (poItemId, (Guid?)null, -50m, true, false, true, false),  // receipt-neutral debit note excluded
            (poItemId, (Guid?)prItemId, 100m, true, false, false, false), // linked to PR -> excluded from PO-only map
            (poItemId, (Guid?)null, 100m, true, true, false, false),  // update_stock -> excluded
        });
        billedPo[poItemId].ShouldBe(200m);

        // Multiple-billing check: receipt-neutral debit note skips normal PR billing check,
        // EXCEPT when made against a negative Purchase Return row (always capped!)
        PurchaseInvoice.ShouldSkipMultipleBillingValidationForDebitNote(
            isReturn: true, hasBillingFlag: true, updateBilledFlag: false, referencesNegativeReturnRow: false).ShouldBeTrue();
        PurchaseInvoice.ShouldSkipMultipleBillingValidationForDebitNote(
            isReturn: true, hasBillingFlag: true, updateBilledFlag: false, referencesNegativeReturnRow: true).ShouldBeFalse();
    }

    #endregion

    #region PR #72464 & PR #72137 — Payment Request Bank Account Guard & Order/Payment Order Caps

    [Fact]
    public void PaymentRequest_GuardsNonPartyBankAccountAndDeductsInvoicePaidAmounts_PR72464_PR72137()
    {
        var companyId = Guid.NewGuid();
        var otherCompanyId = Guid.NewGuid();
        var partyBankId = Guid.NewGuid();
        var companyBankId = Guid.NewGuid();

        // PR #72464: Student/Fees party type has no default_bank_account field -> falls back to company default
        PaymentRequest.ResolveDefaultCompanyBankAccountForParty(
            partyTypeHasDefaultBankAccountField: false,
            partyDefaultBankAccountId: partyBankId,
            partyBankAccountCompanyId: companyId,
            partyBankAccountDisabled: false,
            companyId: companyId,
            companyDefaultBankAccountId: companyBankId).ShouldBe(companyBankId);

        // Customer with active same-company default bank account uses party's account
        PaymentRequest.ResolveDefaultCompanyBankAccountForParty(
            partyTypeHasDefaultBankAccountField: true,
            partyDefaultBankAccountId: partyBankId,
            partyBankAccountCompanyId: companyId,
            partyBankAccountDisabled: false,
            companyId: companyId,
            companyDefaultBankAccountId: companyBankId).ShouldBe(partyBankId);

        // Disabled or wrong-company party bank account falls back to company default
        PaymentRequest.ResolveDefaultCompanyBankAccountForParty(
            partyTypeHasDefaultBankAccountField: true,
            partyDefaultBankAccountId: partyBankId,
            partyBankAccountCompanyId: otherCompanyId,
            partyBankAccountDisabled: false,
            companyId: companyId,
            companyDefaultBankAccountId: companyBankId).ShouldBe(companyBankId);

        // PR #72137 (77ffa99d51): deducts amounts already paid on order's invoices (not just order advance_paid)
        PaymentRequest.CalculateRequestableOrderAmount(
            orderGrandTotal: 1000m,
            orderAdvancePaid: 200m,
            billedInvoicesPaidAmount: 500m,
            existingRequestedAmount: 100m).ShouldBe(200m);

        PaymentRequest.CalculateRequestableOrderAmount(
            orderGrandTotal: 1000m,
            orderAdvancePaid: 200m,
            billedInvoicesPaidAmount: 900m,
            existingRequestedAmount: 0m).ShouldBe(0m);

        // PR #72137 (a20c37e4c4): Payment Order caps payout at what is still owed
        PaymentRequest.CalculatePaymentOrderPayableAmount(referenceOwedAmount: 350m, requestedAmount: 500m).ShouldBe(350m);
        PaymentRequest.CalculatePaymentOrderPayableAmount(referenceOwedAmount: 500m, requestedAmount: 300m).ShouldBe(300m);
        PaymentRequest.CalculatePaymentOrderPayableAmount(referenceOwedAmount: -10m, requestedAmount: 100m).ShouldBe(0m);
    }

    #endregion
}
