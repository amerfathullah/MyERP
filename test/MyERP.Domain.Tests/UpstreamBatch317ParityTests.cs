using System;
using System.Collections.Generic;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.HumanResources.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 317):
/// - PR #62671 (d6d6a30a85): Sync Payment Schedule rows to absolute invoice outstanding on reconciliation / reversal
/// - PR #61834 (00a4f08c54): Terms applicability (disabled / selling / buying), draft-only before_print, and author∩caller field intersection
/// - PR #60333 (3e6791e1d5): Department suffix rename check and disabled Department assignment guard
/// - PR #61502 (8e892f98ed): POS mandatory field validation skips consolidated invoices, Check fields, and HTML images
/// </summary>
public class UpstreamBatch317ParityTests
{
    [Fact]
    public void PaymentEntry_SyncPaymentScheduleToInvoiceOutstanding_ClearsEarliestAndRestoresLatest()
    {
        var term1 = new PaymentScheduleSyncTerm
        {
            Idx = 1, DueDate = new DateTime(2026, 11, 1),
            Outstanding = 50m, BaseOutstanding = 50m, PaidAmount = 0m, BasePaidAmount = 0m, DiscountedAmount = 0m
        };
        var term2 = new PaymentScheduleSyncTerm
        {
            Idx = 2, DueDate = new DateTime(2026, 12, 1),
            Outstanding = 50m, BaseOutstanding = 50m, PaidAmount = 0m, BasePaidAmount = 0m, DiscountedAmount = 0m
        };
        var terms = new List<PaymentScheduleSyncTerm> { term2, term1 };

        // Reconcile 70 -> invoice outstanding drops to 30; earliest term1 cleared (50), term2 partially cleared (20)
        PaymentEntry.SyncPaymentScheduleToInvoiceOutstanding(30m, 1m, true, terms);
        term1.Outstanding.ShouldBe(0m);
        term1.PaidAmount.ShouldBe(50m);
        term2.Outstanding.ShouldBe(30m);
        term2.PaidAmount.ShouldBe(20m);

        // Give term2 a 10 cash discount and reverse 25 (outstanding rises from 30 -> 55):
        // Restores latest term2 PaidAmount (20) first, then term1 PaidAmount (5) — keeping term2 DiscountedAmount intact!
        term2.DiscountedAmount = 10m;
        PaymentEntry.SyncPaymentScheduleToInvoiceOutstanding(55m, 1m, true, terms);
        term2.PaidAmount.ShouldBe(0m);
        term2.DiscountedAmount.ShouldBe(10m);
        term1.PaidAmount.ShouldBe(45m);
        (term1.Outstanding + term2.Outstanding).ShouldBe(55m);

        // Capping cancelled term reversal does not reverse more than what the term currently holds
        var (revAlloc, revDisc) = PaymentEntry.CapCancelledTermReversal(
            allocatedAmount: 50m, configuredDiscountedAmount: 10m,
            currentTermPaidAmount: 20m, currentTermDiscountedAmount: 5m);
        revDisc.ShouldBe(5m);
        revAlloc.ShouldBe(25m);
    }

    [Fact]
    public void TermsResolutionService_ApplicabilityPrintAndFieldSecurity_FollowPR61834()
    {
        // Disabled template rejected
        Should.Throw<BusinessException>(() =>
            TermsResolutionService.ValidateTermsApplicability("Old Terms", isDisabled: true, isSelling: true, isBuying: true, module: "selling"))
            .Data["detail"]!.ToString()!.ShouldContain("disabled");

        // Buying-only template rejected on Selling document
        Should.Throw<BusinessException>(() =>
            TermsResolutionService.ValidateTermsApplicability("PO Terms", isDisabled: false, isSelling: false, isBuying: true, module: "selling"))
            .Data["detail"]!.ToString()!.ShouldContain("not applicable to Selling");

        // Valid enabled Selling template passes
        Should.NotThrow(() =>
            TermsResolutionService.ValidateTermsApplicability("SO Terms", isDisabled: false, isSelling: true, isBuying: false, module: "selling"));

        // before_print renders missing terms only on Draft
        TermsResolutionService.ShouldRenderMissingTermsBeforePrint(isDraft: true).ShouldBeTrue();
        TermsResolutionService.ShouldRenderMissingTermsBeforePrint(isDraft: false).ShouldBeFalse();

        // Permitted query fields = (author ∩ caller) \ maskedOrPassword
        var permitted = TermsResolutionService.ResolvePermittedTermsQueryFields(
            authorPermittedFields: new[] { "name", "customer", "tax_id", "api_secret" },
            callerPermittedFields: new[] { "name", "customer", "api_secret", "grand_total" },
            maskedOrPasswordFields: new[] { "api_secret" });
        permitted.ShouldBe(new HashSet<string> { "name", "customer" }, ignoreOrder: true);
    }

    [Fact]
    public void Department_RenameSuffixAndDisabledAssignment_FollowPR60333()
    {
        // Name containing company abbr as prefix still gets " - ABBR" suffix appended
        Department.NormalizeAbbreviatedRename("ABC Logistics", "ABC").ShouldBe("ABC Logistics - ABC");
        // Name already ending with " - ABBR" is not double-suffixed
        Department.NormalizeAbbreviatedRename("Logistics - ABC", "ABC").ShouldBe("Logistics - ABC");

        // Assigning disabled department throws unless restoring previous value
        Should.Throw<BusinessException>(() =>
            Department.ValidateEmployeeDepartmentAssignment(departmentChanged: true, targetDepartmentDisabled: true, isRestoringDepartment: false))
            .Data["detail"]!.ToString()!.ShouldContain("disabled Department");

        Should.NotThrow(() =>
            Department.ValidateEmployeeDepartmentAssignment(departmentChanged: true, targetDepartmentDisabled: true, isRestoringDepartment: true));
    }

    [Fact]
    public void SalesInvoice_FindMissingMandatoryPosFields_FollowsPR61502()
    {
        var specs = new[]
        {
            new PosMandatoryFieldSpec("remarks", "Remarks", "Text Editor"),
            new PosMandatoryFieldSpec("po_no", "PO Number", "Data"),
            new PosMandatoryFieldSpec("is_vip", "VIP", "Check"),
            new PosMandatoryFieldSpec("nonexistent_field", "Missing Meta", "Data"),
        };

        var values = new Dictionary<string, object?>
        {
            ["remarks"] = "<p><img src=\"sig.png\"></p>", // Text Editor with <img> counts as populated
            ["po_no"] = "   ",                             // Blank whitespace is missing
            ["is_vip"] = false,                            // Check field skipped
        };

        // Regular POS Invoice flags only "PO Number"
        var missing = SalesInvoice.FindMissingMandatoryPosFields(
            "POS Invoice", "POS Invoice", isConsolidatedSalesInvoice: false, specs, values);
        missing.ShouldBe(new List<string> { "PO Number" });

        // Consolidated Sales Invoice skips mandatory POS field checks entirely
        SalesInvoice.FindMissingMandatoryPosFields(
            "Sales Invoice", "Sales Invoice", isConsolidatedSalesInvoice: true, specs, values)
            .ShouldBeEmpty();
    }
}
