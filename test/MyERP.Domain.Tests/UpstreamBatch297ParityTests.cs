using System;
using MyERP.Assets.DomainServices;
using MyERP.Inventory.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 297 upstream ERPNext fixes:
/// - PR #72760 (get_item_details.py / transaction.js): hold back only priced rows when Price List
///   exchange rate is missing and defer per-row exchange rate lookup until a price comes from the list
/// - PR #72684 (stock_reposting_settings.json): reject negative parallel reposting count
/// - PR #71717 (party.py / party.js): reset currency and price list on party change while preserving
///   same-party reloads and respecting POS Profile currency fallback
/// - PR #71722 (deppreciation_schedule_controller.py): start first pending period of existing asset
///   on month-end posting date via period-offset schedule date + 1 day
/// - PR #72802 (uom_conversion_data.json): corrected Joule -&gt; Kilojoule (0.001) and Meter -&gt; Ells (UK) (0.874890639)
/// </summary>
public class UpstreamBatch297ParityTests
{
    #region PR #72760 — Deferred Price List Exchange Rate Lookup & Selective Row Hold-Back

    [Fact]
    public void ItemDetails_HoldsBackOnlyPricedRowsWhenPriceListExchangeRateMissing_PR72760()
    {
        // Row with price in new foreign price list and missing plc_conversion_rate (0) -> held back
        ItemDetailsResolverService.ShouldHoldBackRowForMissingPriceListExchangeRate(
            hasPriceList: true, priceListConversionRate: 0m, rowHasItemOrTemplatePrice: true).ShouldBeTrue();

        // Row without a price in the new price list -> NOT held back (pricing rules still update)
        ItemDetailsResolverService.ShouldHoldBackRowForMissingPriceListExchangeRate(
            hasPriceList: true, priceListConversionRate: 0m, rowHasItemOrTemplatePrice: false).ShouldBeFalse();

        // Once user enters plc_conversion_rate -> NOT held back
        ItemDetailsResolverService.ShouldHoldBackRowForMissingPriceListExchangeRate(
            hasPriceList: true, priceListConversionRate: 0.5m, rowHasItemOrTemplatePrice: true).ShouldBeFalse();

        // Deferred exchange rate lookup: only runs when item has price from list, rate is 0, and wasn't already looked up
        ItemDetailsResolverService.ShouldLookupPriceListExchangeRateOnItem(
            alreadyLookedUpForPriceListCurrency: false, priceListConversionRate: 0m, itemHasPriceFromList: true).ShouldBeTrue();
        ItemDetailsResolverService.ShouldLookupPriceListExchangeRateOnItem(
            alreadyLookedUpForPriceListCurrency: true, priceListConversionRate: 0m, itemHasPriceFromList: true).ShouldBeFalse();
        ItemDetailsResolverService.ShouldLookupPriceListExchangeRateOnItem(
            alreadyLookedUpForPriceListCurrency: false, priceListConversionRate: 0m, itemHasPriceFromList: false).ShouldBeFalse();
    }

    #endregion

    #region PR #72684 — Reject Negative Parallel Reposting Count

    [Fact]
    public void StockRepostGuard_RejectsNegativeParallelRepostingCount_PR72684()
    {
        StockRepostGuardService.ValidateParallelRepostingCount(0);
        StockRepostGuardService.ValidateParallelRepostingCount(4);

        var ex = Should.Throw<BusinessException>(() => StockRepostGuardService.ValidateParallelRepostingCount(-1));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        ex.Data["detail"]!.ToString()!.ShouldContain("negative");
    }

    #endregion

    #region PR #71717 — Reset Currency & Price List on Party Change

    [Fact]
    public void PartyDetails_ResetsCurrencyAndPriceListOnPartyChangeAndKeepsOnSamePartyReload_PR71717()
    {
        var partyA = Guid.NewGuid();
        var partyB = Guid.NewGuid();

        // Switching from Party A (USD / USD Selling) to Party B (no default currency) resets to POS/company currency & default price list
        var onSwitch = ItemDetailsResolverService.ResolvePartyDetailsDefaultsOnPartyChange(
            previousDetailsPartyId: partyA,
            newPartyId: partyB,
            partyDefaultCurrency: null,
            currentDocCurrency: "USD",
            posProfileCurrency: "SGD",
            companyCurrency: "MYR",
            defaultPriceList: "Standard Selling",
            currentDocPriceList: "USD Price List");
        onSwitch.Currency.ShouldBe("SGD");
        onSwitch.PriceList.ShouldBe("Standard Selling");

        // Without POS profile currency, falls back to company currency
        var onSwitchNoPos = ItemDetailsResolverService.ResolvePartyDetailsDefaultsOnPartyChange(
            previousDetailsPartyId: partyA,
            newPartyId: partyB,
            partyDefaultCurrency: null,
            currentDocCurrency: "USD",
            posProfileCurrency: null,
            companyCurrency: "MYR",
            defaultPriceList: "Standard Selling",
            currentDocPriceList: "USD Price List");
        onSwitchNoPos.Currency.ShouldBe("MYR");

        // Reloading same Party A (amend/mapping) keeps doc's USD currency and USD Price List
        var onReload = ItemDetailsResolverService.ResolvePartyDetailsDefaultsOnPartyChange(
            previousDetailsPartyId: partyA,
            newPartyId: partyA,
            partyDefaultCurrency: null,
            currentDocCurrency: "USD",
            posProfileCurrency: null,
            companyCurrency: "MYR",
            defaultPriceList: "Standard Selling",
            currentDocPriceList: "USD Price List");
        onReload.Currency.ShouldBe("USD");
        onReload.PriceList.ShouldBe("USD Price List");
    }

    #endregion

    #region PR #71722 — Existing Asset First Pending Period on Month-End Posting Date

    [Fact]
    public void AssetLifecycle_StartsFirstPendingPeriodAfterPriorMonthEndScheduleDate_PR71722()
    {
        // Monthly schedule starting 2026-04-30 with 24 opening booked depreciations:
        // prior schedule date = 2026-03-31 -> first pending period starts 2026-04-01 (NOT 2026-03-31!)
        var startMonthly = AssetLifecycleManager.CalculateExistingAssetFirstPendingPeriodStartDate(
            depreciationStartDate: new DateTime(2026, 4, 30),
            frequencyMonths: 1,
            openingNumberOfBookedDepreciations: 24,
            availableForUseDate: new DateTime(2024, 4, 15),
            shouldGetLastDay: true);
        startMonthly.ShouldBe(new DateTime(2026, 4, 1));

        // Quarterly (3-month) schedule starting 2026-06-30 with 4 opening booked depreciations:
        // prior schedule date = 2026-03-31 -> first pending period starts 2026-04-01
        var startQuarterly = AssetLifecycleManager.CalculateExistingAssetFirstPendingPeriodStartDate(
            depreciationStartDate: new DateTime(2026, 6, 30),
            frequencyMonths: 3,
            openingNumberOfBookedDepreciations: 4,
            availableForUseDate: new DateTime(2025, 5, 16),
            shouldGetLastDay: true);
        startQuarterly.ShouldBe(new DateTime(2026, 4, 1));

        // Last booked date steps back 1 period snapped to month end
        var lastBooked = AssetLifecycleManager.CalculateExistingAssetLastBookedDepreciationDate(
            depreciationStartDate: new DateTime(2026, 6, 30),
            frequencyMonths: 3,
            openingNumberOfBookedDepreciations: 4,
            priorBookedRowScheduleDate: null,
            shouldGetLastDay: true);
        lastBooked.ShouldBe(new DateTime(2026, 3, 31));

        // New asset (0 opening booked) starts on available_for_use_date
        var newAssetStart = AssetLifecycleManager.CalculateExistingAssetFirstPendingPeriodStartDate(
            depreciationStartDate: new DateTime(2026, 4, 30),
            frequencyMonths: 1,
            openingNumberOfBookedDepreciations: 0,
            availableForUseDate: new DateTime(2026, 4, 15),
            shouldGetLastDay: true);
        newAssetStart.ShouldBe(new DateTime(2026, 4, 15));
    }

    #endregion

    #region PR #72802 — Corrected UOM Seed Conversion Factors

    [Fact]
    public void UomConversion_ReturnsCorrectedJouleToKilojouleAndMeterToEllsUkFactors_PR72802()
    {
        UomConversionService.GetStandardSeedConversionFactor("Joule", "Kilojoule").ShouldBe(0.001m);
        UomConversionService.GetStandardSeedConversionFactor("Meter", "Ells (UK)").ShouldBe(0.874890639m);
        UomConversionService.GetStandardSeedConversionFactor("Unknown", "Unit").ShouldBeNull();
    }

    #endregion
}
