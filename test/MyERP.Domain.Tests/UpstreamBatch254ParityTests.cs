using System;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

public class UpstreamBatch254ParityTests
{
    [Fact]
    public void QualityInspection_SkipsReferenceNotifyWhenReferenceWasDeleted_PR71770()
    {
        var refId = Guid.NewGuid();
        QualityInspection.ShouldNotifyReferenceUpdate("Purchase Receipt", refId, referenceExists: false).ShouldBeFalse();
        QualityInspection.ShouldNotifyReferenceUpdate("Purchase Receipt", refId, referenceExists: true).ShouldBeTrue();
        QualityInspection.ShouldNotifyReferenceUpdate(null, refId, referenceExists: true).ShouldBeFalse();
    }

    [Fact]
    public void Item_ValidatesExpensePairDefaultAccountsAreInCompanyCurrency_PR71772()
    {
        // All accounts in MYR pass
        Should.NotThrow(() =>
            Item.ValidateItemDefaultExpensePairAccountCurrencies(
                rowIdx: 1,
                companyCurrency: "MYR",
                expensePairAccounts: new (string, string?, string?)[]
                {
                    ("Purchase Expense Account", "Purchase Expense - TC", "MYR"),
                    ("Purchase Expense Contra Account", "Purchase Contra - TC", "MYR"),
                    ("Expenses Added To Stock Account", null, null),
                }));

        // Foreign-currency expense pair account throws
        var ex = Should.Throw<BusinessException>(() =>
            Item.ValidateItemDefaultExpensePairAccountCurrencies(
                rowIdx: 1,
                companyCurrency: "MYR",
                expensePairAccounts: new (string, string?, string?)[]
                {
                    ("Expenses Added To Stock Account", "Expenses USD - TC", "USD"),
                }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("MYR");
    }

    [Fact]
    public void Shipment_PreservesUserDeclaredValueAndUpdatesCalculatedValueOnly_PR71790()
    {
        // Requires submitted Delivery Note (customer mismatch & split shipments are allowed)
        Should.NotThrow(() => Shipment.ValidateDeliveryNoteForShipment(1, "DN-001", isSubmitted: true));
        var ex = Should.Throw<BusinessException>(() =>
            Shipment.ValidateDeliveryNoteForShipment(1, "DN-DRAFT", isSubmitted: false));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Empty value defaults to DN total
        Shipment.ResolveValueOfGoods(null, null, false, 0m, 500m).ShouldBe(500m);

        // User entered custom split value (200 vs 500 DN total) -> preserved when DN list changes
        Shipment.ResolveValueOfGoods(200m, 200m, valueOfGoodsChangedByUser: false, previousDeliveryNotesTotal: 500m, currentDeliveryNotesTotal: 800m)
            .ShouldBe(200m);

        // Previously calculated value (500 == 500) and not user-edited -> updates to new DN total (800)
        Shipment.ResolveValueOfGoods(500m, 500m, valueOfGoodsChangedByUser: false, previousDeliveryNotesTotal: 500m, currentDeliveryNotesTotal: 800m)
            .ShouldBe(800m);

        // User explicitly edited value on this save -> keep user's value even if previous matched DN total
        Shipment.ResolveValueOfGoods(350m, 500m, valueOfGoodsChangedByUser: true, previousDeliveryNotesTotal: 500m, currentDeliveryNotesTotal: 800m)
            .ShouldBe(350m);
    }

    [Fact]
    public void UomConversion_DoesNotAssumeOneWhenNonStockUomMissingAndGuardsStaleResponses_PR71763()
    {
        // Stock UOM or blank UOM defaults to 1
        UomConversionService.ResolveRowConversionFactorWithoutImplicitOne("Nos", "Nos", null).ShouldBe(1m);
        UomConversionService.ResolveRowConversionFactorWithoutImplicitOne(null, "Nos", null).ShouldBe(1m);

        // Non-stock UOM with missing conversion factor returns 0 (NOT 1!)
        UomConversionService.ResolveRowConversionFactorWithoutImplicitOne("Box", "Nos", null).ShouldBe(0m);
        UomConversionService.ResolveRowConversionFactorWithoutImplicitOne("Box", "Nos", 12m).ShouldBe(12m);

        // Stale async response guard
        UomConversionService.ShouldApplyAsyncUomConversionResponse("ITEM-A", "Box", "ITEM-A", "Box").ShouldBeTrue();
        UomConversionService.ShouldApplyAsyncUomConversionResponse("ITEM-A", "Box", "ITEM-A", "Nos").ShouldBeFalse();
        UomConversionService.ShouldApplyAsyncUomConversionResponse("ITEM-A", "Box", "ITEM-B", "Box").ShouldBeFalse();
    }

    [Fact]
    public void PickList_ReleasesHoldForStoppedOrTransferredMaterialRequests_PR71758()
    {
        PickListManager.IsMaterialRequestItemSettledForPickHold("Stopped", orderedQty: 0m, stockQty: 10m).ShouldBeTrue();
        PickListManager.IsMaterialRequestItemSettledForPickHold("Transferred", orderedQty: 10m, stockQty: 10m).ShouldBeTrue();
        PickListManager.IsMaterialRequestItemSettledForPickHold("Pending", orderedQty: 9.99996m, stockQty: 10m, precision: 4).ShouldBeTrue();
        PickListManager.IsMaterialRequestItemSettledForPickHold("Pending", orderedQty: 5m, stockQty: 10m).ShouldBeFalse();
    }

    [Fact]
    public void SerialNoLedger_MarksSendToSubcontractorOutwardStockEntriesAsActive_PR71687()
    {
        SerialNoLedgerAppService.ResolveSerialLedgerStatus("Stock Entry", -1m, "Send to Subcontractor").ShouldBe("Active");
        SerialNoLedgerAppService.ResolveSerialLedgerStatus("Stock Entry", -1m, "Material Transfer").ShouldBe("Active");
        SerialNoLedgerAppService.ResolveSerialLedgerStatus("Stock Entry", -1m, "Material Transfer for Manufacture").ShouldBe("Active");
        SerialNoLedgerAppService.ResolveSerialLedgerStatus("Stock Entry", -1m, "Material Issue").ShouldBe("Consumed");
        SerialNoLedgerAppService.ResolveSerialLedgerStatus("Delivery Note", -1m).ShouldBe("Delivered");
        SerialNoLedgerAppService.ResolveSerialLedgerStatus("Purchase Receipt", 1m).ShouldBe("Active");
    }

    [Fact]
    public void PriceList_DoesNotDefaultMissingForeignRateToOneAndUsesTxRateWhenSameCurrency_PR68193()
    {
        // Missing foreign price list rate (EUR price list on USD tx in MYR company) -> returns 0 (not 1!)
        PriceList.ResolvePriceListConversionRate("EUR", "MYR", "USD", fetchedExchangeRate: null, transactionConversionRate: 4.5m)
            .ShouldBe(0m);

        // Price list in transaction currency (USD) falls back to transaction conversion rate (4.5)
        PriceList.ResolvePriceListConversionRate("USD", "MYR", "USD", fetchedExchangeRate: null, transactionConversionRate: 4.5m)
            .ShouldBe(4.5m);

        // Price list in company currency (MYR) resolves to 1
        PriceList.ResolvePriceListConversionRate("MYR", "MYR", "USD", fetchedExchangeRate: null, transactionConversionRate: 4.5m)
            .ShouldBe(1m);

        // Validation throws when price is used with 0 rate, but skips when no price is used
        Should.NotThrow(() =>
            PriceList.ValidatePriceListConversionRateWhenPriceUsed(hasPriceList: true, priceIsUsed: false, "EUR", 0m));

        var ex = Should.Throw<BusinessException>(() =>
            PriceList.ValidatePriceListConversionRateWhenPriceUsed(hasPriceList: true, priceIsUsed: true, "EUR", 0m));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }
}
