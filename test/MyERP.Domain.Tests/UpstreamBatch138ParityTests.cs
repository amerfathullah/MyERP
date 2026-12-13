using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Assets;
using MyERP.Assets.Entities;
using MyERP.Core.DomainServices;
using MyERP.CRM.Entities;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP;

public class UpstreamBatch138ParityTests
{
    [Fact]
    public void Asset_IsDepreciableStatus_IncludesFullyDepreciatedForOtherFinanceBooks()
    {
        // Per ERPNext PR #70286: asset status tracks only the default finance book, so
        // FullyDepreciated assets remain eligible to post remaining schedules on other finance books.
        Asset.IsDepreciableStatus(AssetStatus.Submitted).ShouldBeTrue();
        Asset.IsDepreciableStatus(AssetStatus.PartiallyDepreciated).ShouldBeTrue();
        Asset.IsDepreciableStatus(AssetStatus.FullyDepreciated).ShouldBeTrue();
        Asset.IsDepreciableStatus(AssetStatus.InMaintenance).ShouldBeTrue();

        Asset.IsDepreciableStatus(AssetStatus.Draft).ShouldBeFalse();
        Asset.IsDepreciableStatus(AssetStatus.Cancelled).ShouldBeFalse();
        Asset.IsDepreciableStatus(AssetStatus.Sold).ShouldBeFalse();
        Asset.IsDepreciableStatus(AssetStatus.Scrapped).ShouldBeFalse();
        Asset.IsDepreciableStatus(AssetStatus.Capitalized).ShouldBeFalse();
        Asset.IsDepreciableStatus(AssetStatus.WorkInProgress).ShouldBeFalse();
    }

    [Fact]
    public async Task StockValuationService_RepostClearsStaleStockEntryOutgoingRate()
    {
        // Per ERPNext PR #71345: outgoing Stock Entry SLEs must clear any stale OutgoingRate on repost
        // and adopt the ledger's recomputed rate instead of keeping a leftover repost rate.
        StockValuationService.ShouldClearStaleStockEntryOutgoingRate("StockEntry", -2m).ShouldBeTrue();
        StockValuationService.ShouldClearStaleStockEntryOutgoingRate("Stock Entry", -2m).ShouldBeTrue();
        StockValuationService.ShouldClearStaleStockEntryOutgoingRate("StockEntry", 2m).ShouldBeFalse();
        StockValuationService.ShouldClearStaleStockEntryOutgoingRate("DeliveryNote", -2m).ShouldBeFalse();

        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var item = new Item(itemId, companyId, "SE-ITEM", "Stock Entry Item", ItemType.Goods)
        {
            ValuationMethod = ValuationMethod.WeightedAverage,
        };

        var t1 = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 12, 2, 9, 0, 0, DateTimeKind.Utc);

        var receiptSle = new StockLedgerEntry(
            Guid.NewGuid(), companyId, itemId, warehouseId, t1,
            quantityChange: 10m, valuationRate: 25m, balanceQuantity: 10m, balanceValue: 250m)
        {
            VoucherType = "PurchaseReceipt",
            IncomingRate = 25m,
        };
        var outgoingSeSle = new StockLedgerEntry(
            Guid.NewGuid(), companyId, itemId, warehouseId, t2,
            quantityChange: -4m, valuationRate: 99m, balanceQuantity: 6m, balanceValue: 150m)
        {
            VoucherType = "StockEntry",
            OutgoingRate = 99m, // stale rate from an older repost
        };

        var ledgerRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        ledgerRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { receiptSle, outgoingSeSle }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetAsync(itemId).Returns(Task.FromResult(item));
        itemRepo.FindAsync(itemId).Returns(Task.FromResult<Item?>(item));
        var settingProvider = Substitute.For<ISettingProvider>();

        var svc = new StockValuationService(ledgerRepo, itemRepo, settingProvider);
        await svc.RevaluateFromDateAsync(itemId, warehouseId, t1);

        outgoingSeSle.ValuationRate.ShouldBe(25m);
        outgoingSeSle.OutgoingRate.ShouldBe(25m);
    }

    [Fact]
    public void Appointment_ValidateCalendarEventLink_AllowsClearOrCreatedAndBlocksManualAssignment()
    {
        // Per ERPNext PR #71616: Calendar Event is set by the appointment and cannot be set by hand,
        // while clearing it, keeping the previous value, or matching the created event is allowed.
        Should.NotThrow(() => Appointment.ValidateCalendarEventLink(null, "EV-001"));
        Should.NotThrow(() => Appointment.ValidateCalendarEventLink("", "EV-001"));
        Should.NotThrow(() => Appointment.ValidateCalendarEventLink("EV-001", "EV-001"));
        Should.NotThrow(() => Appointment.ValidateCalendarEventLink("EV-NEW", null, createdCalendarEvent: "EV-NEW"));

        var ex = Should.Throw<BusinessException>(() =>
            Appointment.ValidateCalendarEventLink("EV-MANUAL", previousCalendarEvent: "EV-001", createdCalendarEvent: null));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("cannot be set by hand");
    }

    [Fact]
    public void PartyValidationService_FilterPartyAdvanceAccounts_EnforcesCurrencyIntersectionAndPartyRootType()
    {
        // Per ERPNext PR #71351: advance account must match party currency or company currency,
        // intersected with the row's primary account currency once set, and match party root/sub-type.
        PartyValidationService.ResolveAllowedPartyAdvanceAccountCurrencies("USD", "MYR", null)
            .ShouldBe(new[] { "MYR", "USD" });
        PartyValidationService.ResolveAllowedPartyAdvanceAccountCurrencies("USD", "MYR", "USD")
            .ShouldBe(new[] { "USD" });
        PartyValidationService.ResolveAllowedPartyAdvanceAccountCurrencies("USD", "MYR", "EUR")
            .ShouldBeEmpty();

        var companyId = Guid.NewGuid();
        var otherCompanyId = Guid.NewGuid();
        var custUsdAdvance = new PartyAdvanceAccountCandidate(
            Guid.NewGuid(), companyId, AccountType.Liability, AccountSubType.AccountsReceivable, false, true, "USD");
        var custMyrAdvance = new PartyAdvanceAccountCandidate(
            Guid.NewGuid(), companyId, AccountType.Liability, AccountSubType.AccountsReceivable, false, true, "MYR");
        var custEurAdvance = new PartyAdvanceAccountCandidate(
            Guid.NewGuid(), companyId, AccountType.Liability, AccountSubType.AccountsReceivable, false, true, "EUR");
        var custGroupAdvance = new PartyAdvanceAccountCandidate(
            Guid.NewGuid(), companyId, AccountType.Liability, AccountSubType.AccountsReceivable, true, true, "USD");
        var custDisabledAdvance = new PartyAdvanceAccountCandidate(
            Guid.NewGuid(), companyId, AccountType.Liability, AccountSubType.AccountsReceivable, false, false, "USD");
        var otherCompanyAdvance = new PartyAdvanceAccountCandidate(
            Guid.NewGuid(), otherCompanyId, AccountType.Liability, AccountSubType.AccountsReceivable, false, true, "USD");
        var supplierUsdAdvance = new PartyAdvanceAccountCandidate(
            Guid.NewGuid(), companyId, AccountType.Asset, AccountSubType.AccountsPayable, false, true, "USD");

        var all = new[]
        {
            custUsdAdvance, custMyrAdvance, custEurAdvance, custGroupAdvance,
            custDisabledAdvance, otherCompanyAdvance, supplierUsdAdvance,
        };

        var custMatches = PartyValidationService.FilterPartyAdvanceAccounts(
            "Customer", companyId, partyCurrency: "USD", companyDefaultCurrency: "MYR", rowAccountCurrency: "USD", all);
        custMatches.Select(a => a.Id).ShouldBe(new[] { custUsdAdvance.Id });

        var supplierMatches = PartyValidationService.FilterPartyAdvanceAccounts(
            "Supplier", companyId, partyCurrency: "USD", companyDefaultCurrency: "MYR", rowAccountCurrency: null, all);
        supplierMatches.Select(a => a.Id).ShouldBe(new[] { supplierUsdAdvance.Id });

        Should.Throw<BusinessException>(() =>
            PartyValidationService.FilterPartyAdvanceAccounts("Employee", companyId, "MYR", "MYR", null, all))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }
}
