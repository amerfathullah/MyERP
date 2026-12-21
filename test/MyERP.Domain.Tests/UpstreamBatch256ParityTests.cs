using System;
using MyERP.Assets.Entities;
using MyERP.Manufacturing.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

public class UpstreamBatch256ParityTests
{
    [Fact]
    public void SalesInvoice_ExemptsDropShipAndSkipDeliveryRowsFromMandatoryDeliveryNote_PR71440()
    {
        // Drop-ship row (DeliveredBySupplier = true) and SkipDelivery row do not require a Delivery Note
        SalesInvoice.DoesSalesInvoiceRowRequireDeliveryNote(
            isDeliveryNoteRequired: true,
            customerAllowsDeliveryNoteBypass: false,
            isUpdateStock: false,
            salesOrderRowSkipDelivery: false,
            salesOrderRowDeliveredBySupplier: true).ShouldBeFalse();

        SalesInvoice.DoesSalesInvoiceRowRequireDeliveryNote(
            isDeliveryNoteRequired: true,
            customerAllowsDeliveryNoteBypass: false,
            isUpdateStock: false,
            salesOrderRowSkipDelivery: true,
            salesOrderRowDeliveredBySupplier: false).ShouldBeFalse();

        // Standard stock row without Delivery Note still throws when DN is required
        Should.NotThrow(() =>
            SalesInvoice.ValidateMandatoryDeliveryNoteForRows(
                isDeliveryNoteRequired: true,
                customerAllowsDeliveryNoteBypass: false,
                isUpdateStock: false,
                rows: new[]
                {
                    ("DROP-ITEM-1", (Guid?)null, false, true),
                    ("SVC-ITEM-1", (Guid?)null, true, false),
                    ("STOCK-ITEM-1", (Guid?)Guid.NewGuid(), false, false),
                }));

        var ex = Should.Throw<BusinessException>(() =>
            SalesInvoice.ValidateMandatoryDeliveryNoteForRows(
                isDeliveryNoteRequired: true,
                customerAllowsDeliveryNoteBypass: false,
                isUpdateStock: false,
                rows: new[]
                {
                    ("STOCK-ITEM-MISSING-DN", (Guid?)null, false, false),
                }));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["itemCode"]?.ToString() ?? string.Empty).ShouldBe("STOCK-ITEM-MISSING-DN");
    }

    [Fact]
    public void ProductionPlan_ExcludesFullyDeliveredSalesOrdersAndClampsOverDeliveredToZero_PR70817()
    {
        // Over-delivered Sales Order row (delivered 12 of 10 ordered) must clamp pending qty to 0 (never negative)
        var pending = ProductionPlan.CalculateSalesOrderPendingQtyForProductionPlan(
            stockQty: 10m,
            stockReservedQty: 0m,
            reservedWorkOrderOutputQty: 0m,
            workOrderQty: 0m,
            deliveredQty: 12m,
            conversionFactor: 1m,
            productionPlanQty: 0m);
        pending.ShouldBe(0m);

        // Fully delivered row (delivered == ordered) is ineligible for Production Plan
        ProductionPlan.IsSalesOrderRowEligibleForProductionPlan(
            isSubmitted: true,
            isRowClosed: false,
            isOrderClosedOrStopped: false,
            stockQty: 10m,
            reservedFromStockQty: 0m,
            productionPlanQty: 0m,
            deliveredQty: 10m,
            orderedQty: 10m).ShouldBeFalse();

        // Partially delivered row (delivered 4 < ordered 10) remains eligible
        ProductionPlan.IsSalesOrderRowEligibleForProductionPlan(
            isSubmitted: true,
            isRowClosed: false,
            isOrderClosedOrStopped: false,
            stockQty: 10m,
            reservedFromStockQty: 0m,
            productionPlanQty: 0m,
            deliveredQty: 4m,
            orderedQty: 10m).ShouldBeTrue();

        ProductionPlan.NoSalesOrderItemsErrorTitle.ShouldBe("Nothing to Produce");
    }

    [Fact]
    public void JobCard_CompleteJobDialogRoundsQuantitiesAtPrecision_PR71079()
    {
        // Exact sum with decimal precision passes cleanly
        var (completed, pending, loss) = JobCard.ValidateCompleteJobDialogQuantities(
            forQuantity: 10.1m,
            completedQty: 3.2m,
            pendingQty: 6.9m,
            processLossQty: 0m,
            qtyPrecision: 4);
        completed.ShouldBe(3.2m);
        pending.ShouldBe(6.9m);
        loss.ShouldBe(0m);

        // Over-completing beyond forQuantity - processLossQty throws with rounded maxCompletedQty
        var ex = Should.Throw<BusinessException>(() =>
            JobCard.ValidateCompleteJobDialogQuantities(
                forQuantity: 10m,
                completedQty: 8m,
                pendingQty: 0m,
                processLossQty: 3m,
                qtyPrecision: 4));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["maxCompletedQty"]?.ToString() ?? string.Empty).ShouldBe("7");
    }

    [Fact]
    public void AssetMaintenance_FiltersTasksToSavedMaintenanceAndBuildsQuoteSafeRouteFilter_PR71350_PR71287()
    {
        var maintA = Guid.NewGuid();
        var maintB = Guid.NewGuid();
        var taskA1 = Guid.NewGuid();
        var taskB1 = Guid.NewGuid();

        var filtered = Asset.FilterMaintenanceTasksForAssetMaintenance(
            maintA,
            new[]
            {
                (taskA1, maintA, "Oil Change"),
                (taskB1, maintB, "Belt Inspection"),
            });
        filtered.Count.ShouldBe(1);
        filtered[0].TaskId.ShouldBe(taskA1);

        var routeFilter = Asset.BuildAssetMaintenanceLogRouteFilter("O'Reilly's \"Main\" Lathe", "Overdue");
        routeFilter["asset_name"].ShouldBe("O'Reilly's \"Main\" Lathe");
        routeFilter["maintenance_status"].ShouldBe("Overdue");
    }
}
