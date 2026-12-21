using System;
using System.Collections.Generic;
using MyERP.Core.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.Entities;
using MyERP.Projects.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Support;
using MyERP.Support.BackgroundJobs;
using MyERP.Support.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

public class UpstreamBatch252ParityTests
{
    [Fact]
    public void StockReconciliation_SpecificSerialBatchSelectionPostsAsMovementAndZeroesOutOfStock_PR72211()
    {
        var bundleId = Guid.NewGuid();

        StockReconciliation.IsSpecificSerialBatchSelectionCount(bundleId, reconcileAllSerialBatch: false).ShouldBeTrue();
        StockReconciliation.IsSpecificSerialBatchSelectionCount(bundleId, reconcileAllSerialBatch: true).ShouldBeFalse();
        StockReconciliation.IsSpecificSerialBatchSelectionCount(null, reconcileAllSerialBatch: false).ShouldBeFalse();

        // Selected serials out of stock -> current qty & rate zeroed instead of falling back to whole warehouse balance
        var (curQty, curRate) = StockReconciliation.ResolveSpecificSelectionOutOfStockCurrentState(
            bundleId, reconcileAllSerialBatch: false, anySelectedInStock: false,
            fallbackCurrentQty: 10m, fallbackCurrentValuationRate: 50m);
        curQty.ShouldBe(0m);
        curRate.ShouldBe(0m);

        // Even with skipSerialBatchValuation=true, specific serial selection posts as movement (not full balance reset)
        StockReconciliation.ShouldTreatReconciliationAsFullBalanceReset(
            hasBatchNo: false,
            hasLegacyBatchOrSerial: false,
            hasInventoryDimensions: false,
            hasSerialNo: true,
            skipSerialBatchValuation: true,
            serialAndBatchBundleId: bundleId,
            reconcileAllSerialBatch: false).ShouldBeFalse();

        // Reconcile All with skipSerialBatchValuation=true still resets warehouse balance
        StockReconciliation.ShouldTreatReconciliationAsFullBalanceReset(
            hasBatchNo: false,
            hasLegacyBatchOrSerial: false,
            hasInventoryDimensions: false,
            hasSerialNo: true,
            skipSerialBatchValuation: true,
            serialAndBatchBundleId: bundleId,
            reconcileAllSerialBatch: true).ShouldBeTrue();
    }

    [Fact]
    public void Project_TemplateDependencyMappingSetsAllParentsFirstAndMergesExistingChildLinks_PR71900()
    {
        var tmplRoot = Guid.NewGuid();
        var tmplSubGroup = Guid.NewGuid();
        var tmplChild = Guid.NewGuid();
        var tmplPrereq = Guid.NewGuid();

        var projRoot = Guid.NewGuid();
        var projSubGroup = Guid.NewGuid();
        var projChild = Guid.NewGuid();
        var projPrereq = Guid.NewGuid();

        // SubGroup is listed AFTER Child and has its own dependency on Prereq while Child links to SubGroup
        var templates = new[]
        {
            new ProjectTemplateTaskSpec(tmplRoot, null, null),
            new ProjectTemplateTaskSpec(tmplPrereq, null, null),
            new ProjectTemplateTaskSpec(tmplChild, tmplSubGroup, new[] { tmplPrereq }),
            new ProjectTemplateTaskSpec(tmplSubGroup, tmplRoot, new[] { tmplPrereq }),
        };
        var projectTasks = new[]
        {
            new ProjectTaskMappingState(projRoot, tmplRoot, null),
            new ProjectTaskMappingState(projPrereq, tmplPrereq, null),
            new ProjectTaskMappingState(projChild, tmplChild, null),
            new ProjectTaskMappingState(projSubGroup, tmplSubGroup, null),
        };

        var plan = Project.PlanProjectTemplateDependencyMapping(templates, projectTasks);
        plan.Count.ShouldBe(4);

        // Root has no template deps -> DependencySaveRequired is false even though SubGroup added itself to Root's deps
        plan[0].DependencySaveRequired.ShouldBeFalse();
        plan[0].DependsOnTaskIds.ShouldContain(projSubGroup);

        // SubGroup keeps Child in DependsOn AND adds its own template dependency (Prereq)
        plan[3].ParentTaskId.ShouldBe(projRoot);
        plan[3].DependsOnTaskIds.ShouldContain(projChild);
        plan[3].DependsOnTaskIds.ShouldContain(projPrereq);
        plan[3].DependencySaveRequired.ShouldBeTrue();
    }

    [Fact]
    public void InterCompany_PurchaseInvoiceFromReceiptsLinksSplitRowsAndClearsMultiSiHeader_PR71901_PR71902()
    {
        var prItem1 = Guid.NewGuid();
        var prItem2 = Guid.NewGuid();
        var dnItem1 = Guid.NewGuid();
        var dnItem2 = Guid.NewGuid();
        var si1 = Guid.NewGuid();
        var si2 = Guid.NewGuid();
        var siItem1 = Guid.NewGuid();
        var siItem2 = Guid.NewGuid();
        var piRow1 = Guid.NewGuid();
        var piRow2 = Guid.NewGuid();

        // Split receipts referencing the same SI item via DN.si_detail -> both rows link and header resolves to si1
        var splitResult = InterCompanyTransactionService.ResolveInternalPurchaseInvoiceSalesReferences(
            isReturn: false,
            isInternalTransfer: true,
            existingInterCompanyInvoiceId: null,
            receiptItems: new[]
            {
                new InternalReceiptItemLink(prItem1, dnItem1, siItem1),
                new InternalReceiptItemLink(prItem2, dnItem2, siItem1),
            },
            purchaseInvoiceRows: new[]
            {
                new InternalPurchaseInvoiceRowInput(piRow1, prItem1),
                new InternalPurchaseInvoiceRowInput(piRow2, prItem2),
            },
            submittedSalesInvoiceItems: new[]
            {
                new SubmittedSalesInvoiceItemLink(siItem1, si1, DeliveryNoteItemId: null, Qty: 10m),
            });

        splitResult.InterCompanyInvoiceId.ShouldBe(si1);
        splitResult.SalesInvoiceItemIdByPurchaseInvoiceRowId[piRow1].ShouldBe(siItem1);
        splitResult.SalesInvoiceItemIdByPurchaseInvoiceRowId[piRow2].ShouldBe(siItem1);

        // When receipts bill two different Sales Invoices, row links populate but header clears to null
        var multiSiResult = InterCompanyTransactionService.ResolveInternalPurchaseInvoiceSalesReferences(
            isReturn: false,
            isInternalTransfer: true,
            existingInterCompanyInvoiceId: null,
            receiptItems: new[]
            {
                new InternalReceiptItemLink(prItem1, dnItem1),
                new InternalReceiptItemLink(prItem2, dnItem2),
            },
            purchaseInvoiceRows: new[]
            {
                new InternalPurchaseInvoiceRowInput(piRow1, prItem1),
                new InternalPurchaseInvoiceRowInput(piRow2, prItem2),
            },
            submittedSalesInvoiceItems: new[]
            {
                new SubmittedSalesInvoiceItemLink(siItem1, si1, dnItem1, Qty: 5m),
                new SubmittedSalesInvoiceItemLink(siItem2, si2, dnItem2, Qty: 5m),
            });

        multiSiResult.InterCompanyInvoiceId.ShouldBeNull();
        multiSiResult.SalesInvoiceItemIdByPurchaseInvoiceRowId[piRow1].ShouldBe(siItem1);
        multiSiResult.SalesInvoiceItemIdByPurchaseInvoiceRowId[piRow2].ShouldBe(siItem2);

        // PR #71902: cancelled doc keeps own reference (for amendment), clears cancelled counterparts and active counterpart
        var docId = Guid.NewGuid();
        var unlinkPlan = InterCompanyTransactionService.ResolveInterCompanyUnlinkOnCancel(
            cancelledDocumentId: docId,
            interCompanyReferenceId: si1,
            counterpartPointsToId: docId,
            hasCancelledCounterpartPointingToThis: true);

        unlinkPlan.KeepReferenceOnCancelledDocument.ShouldBeTrue();
        unlinkPlan.ClearReferenceOnCancelledCounterparts.ShouldBeTrue();
        unlinkPlan.ClearReferenceOnActiveCounterpart.ShouldBeTrue();
    }

    [Fact]
    public void PurchaseInvoice_DebitNoteWithoutUpdateStockKeepsReceivedQtyInStepWithReturnedQty_PR72053()
    {
        var prItemId = Guid.NewGuid();

        // Debit note edited from -60 to -10 with 0 rejected -> received_qty aligns to -10 (not stale -60 -> 600%)
        var (recQty, rejQty) = PurchaseInvoice.ResolveReceiptQtyWhenUpdateStockDisabled(
            updateStock: false,
            isReturn: true,
            purchaseReceiptItemId: prItemId,
            rowQty: -10m,
            rowRejectedQty: 0m,
            currentReceivedQty: -60m);

        recQty.ShouldBe(-10m);
        rejQty.ShouldBe(0m);

        // Without pr_detail and UpdateStock off -> zeroes both
        var (zeroRec, zeroRej) = PurchaseInvoice.ResolveReceiptQtyWhenUpdateStockDisabled(
            updateStock: false,
            isReturn: false,
            purchaseReceiptItemId: null,
            rowQty: 10m,
            rowRejectedQty: 2m,
            currentReceivedQty: 10m);

        zeroRec.ShouldBe(0m);
        zeroRej.ShouldBe(0m);
    }

    [Fact]
    public void JobCard_RefusesReturnWhenFgQtyExceedsReturnedComponentsCoverage_PR71765()
    {
        var jcItem1 = Guid.NewGuid();
        var transferredByItem = new Dictionary<Guid, decimal>
        {
            [jcItem1] = 20m // 20 units of component transferred for 10 FG (2 per FG)
        };

        // Returning 6 component units covers 10 * 6 / 20 = 3 FG; requesting FG return of 5 must throw
        var ex = Should.Throw<BusinessException>(() =>
            JobCard.ValidateReturnedFgQtyWithinComponents(
                fgCompletedQty: 5m,
                jobCardTransferredQty: 10m,
                returnRows: new[] { (jcItem1, ReturnedQty: 6m, ConversionFactor: 1m) },
                jobCardItemTransferredQtyById: transferredByItem));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["coveredQty"]?.ToString() ?? string.Empty).ShouldBe("3");

        // Requesting FG return <= 3 passes
        Should.NotThrow(() =>
            JobCard.ValidateReturnedFgQtyWithinComponents(
                fgCompletedQty: 3m,
                jobCardTransferredQty: 10m,
                returnRows: new[] { (jcItem1, ReturnedQty: 6m, ConversionFactor: 1m) },
                jobCardItemTransferredQtyById: transferredByItem));
    }

    [Fact]
    public void SupportSlaBreachJob_FailingOverdueAgreementPreservesLastModificationTimestamp_PR71189()
    {
        var issue = new Issue(Guid.NewGuid(), Guid.NewGuid(), "Server down");
        var originalModified = new DateTime(2026, 12, 10, 8, 30, 0, DateTimeKind.Utc);
        var originalModifier = Guid.NewGuid();
        issue.LastModificationTime = originalModified;
        issue.LastModifierId = originalModifier;

        SupportSlaBreachJob.ApplyOverdueFailurePreservingModified(issue);

        issue.IsSlaBreach.ShouldBeTrue();
        issue.AgreementStatus.ShouldBe(AgreementStatus.Failed);
        issue.LastModificationTime.ShouldBe(originalModified);
        issue.LastModifierId.ShouldBe(originalModifier);
    }
}
