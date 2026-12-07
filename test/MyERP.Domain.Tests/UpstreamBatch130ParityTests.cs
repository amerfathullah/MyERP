using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.CRM.Entities;
using MyERP.Projects.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests for Batch 130:
/// 1. ERPNext PR #70526 (10dbda9e45): Timesheet refetches exchange rate on currency change when
///    rate was untouched, updates billing hours when hours change without billing-hours edit,
///    and clears unchanged billing/costing rates when employee changes.
/// 2. ERPNext PR #70604 (2db7fdb671): Opportunity blocks linking disabled Leads on party change
///    and fills blank item UOMs from Item stock UOM; Contract applies template fulfilment and
///    rendered terms on save when ContractTerms is blank.
/// </summary>
public class UpstreamBatch130ParityTests
{
    // ── 1. Timesheet exchange rate, billing hours, and employee rate refetch (PR #70526) ─────

    [Fact]
    public void Timesheet_RefetchesExchangeRateBillingHoursAndEmployeeRatesOnChange_PR70526()
    {
        // Currency changed EUR -> USD with rate left at 4.9 -> refetches USD rate (4.4)
        Timesheet.ResolveExchangeRateOnSave(
            currentCurrency: "USD",
            currentExchangeRate: 4.9m,
            savedCurrency: "EUR",
            savedExchangeRate: 4.9m,
            companyCurrency: "MYR",
            fetchExchangeRate: (from, to) => from == "USD" ? 4.4m : 4.9m).ShouldBe(4.4m);

        // Currency changed EUR -> USD AND user supplied explicit custom rate 4.5 -> preserves 4.5
        Timesheet.ResolveExchangeRateOnSave(
            currentCurrency: "USD",
            currentExchangeRate: 4.5m,
            savedCurrency: "EUR",
            savedExchangeRate: 4.9m,
            companyCurrency: "MYR",
            fetchExchangeRate: (_, _) => 4.4m).ShouldBe(4.5m);

        // Same as company currency -> always 1
        Timesheet.ResolveExchangeRateOnSave("MYR", 4.5m, "USD", 4.5m, "MYR", (_, _) => 99m).ShouldBe(1m);

        // Billing hours follow changed hours when billing hours were untouched
        Timesheet.ResolveBillingHoursOnSave(isBillable: true, currentHours: 6m, currentBillingHours: 4m, savedHours: 4m, savedBillingHours: 4m)
            .ShouldBe(6m);
        // Custom billing hours edited alongside hours are preserved
        Timesheet.ResolveBillingHoursOnSave(isBillable: true, currentHours: 6m, currentBillingHours: 5m, savedHours: 4m, savedBillingHours: 4m)
            .ShouldBe(5m);
        // Non-billable resets to 0
        Timesheet.ResolveBillingHoursOnSave(isBillable: false, currentHours: 6m, currentBillingHours: 4m, savedHours: 4m, savedBillingHours: 4m)
            .ShouldBe(0m);

        // Employee changed: unchanged billing rate clears to 0 while explicitly edited costing rate is kept
        var emp1 = Guid.NewGuid();
        var emp2 = Guid.NewGuid();
        var (br, cr) = Timesheet.ClearUnchangedRatesOnEmployeeChange(emp1, emp2, 100m, 75m, 100m, 60m);
        br.ShouldBe(0m);
        cr.ShouldBe(75m);
    }

    // ── 2. CRM Opportunity disabled-lead guard & stock UOM fill + Contract template (PR #70604) ─

    [Fact]
    public void Opportunity_BlocksDisabledLeadAndFillsMissingItemUoms_PR70604()
    {
        var leadId = Guid.NewGuid();
        Should.Throw<BusinessException>(() =>
            Opportunity.ValidateLeadIsEnabledOnPartyChange(isFromLead: true, leadId: leadId, isLeadDisabled: true, partyChanged: true));

        // Unchanged existing link or enabled lead allowed
        Should.NotThrow(() =>
            Opportunity.ValidateLeadIsEnabledOnPartyChange(isFromLead: true, leadId: leadId, isLeadDisabled: true, partyChanged: false));
        Should.NotThrow(() =>
            Opportunity.ValidateLeadIsEnabledOnPartyChange(isFromLead: true, leadId: leadId, isLeadDisabled: false, partyChanged: true));

        var item1 = Guid.NewGuid();
        var item2 = Guid.NewGuid();
        var opp = new Opportunity(Guid.NewGuid(), Guid.NewGuid(), "OPP-001", "Server Deal");
        opp.AddItem("Server", 2m, 5000m, itemId: item1, uom: null);
        opp.AddItem("Rack", 1m, 1200m, itemId: item2, uom: "Set");

        opp.FillMissingItemUoms(new Dictionary<Guid, string> { [item1] = "Unit", [item2] = "Nos" });

        opp.Items[0].Uom.ShouldBe("Unit");
        opp.Items[1].Uom.ShouldBe("Set"); // explicit UOM preserved
    }

    [Fact]
    public void Contract_ApplyTemplateIfTermsBlank_PopulatesTermsAndChecklistOnlyWhenBlank_PR70604()
    {
        var contract = new Contract(
            Guid.NewGuid(), Guid.NewGuid(), "CTR-001", "Customer", Guid.NewGuid(), new DateTime(2026, 12, 1));

        contract.ApplyTemplateIfTermsBlank(
            templateRequiresFulfilment: true,
            templateRequirements: new[] { "Deliver hardware", "Complete UAT" },
            renderedTemplateTerms: "Standard SLA applies.");

        contract.RequiresFulfilment.ShouldBeTrue();
        contract.ContractTerms.ShouldBe("Standard SLA applies.");
        contract.FulfilmentChecklist.Select(c => c.Requirement).ShouldBe(new[] { "Deliver hardware", "Complete UAT" });

        // Once terms exist, calling ApplyTemplateIfTermsBlank again does NOT overwrite existing terms/checklist
        contract.ApplyTemplateIfTermsBlank(
            templateRequiresFulfilment: false,
            templateRequirements: new[] { "Other requirement" },
            renderedTemplateTerms: "Overwritten terms");

        contract.ContractTerms.ShouldBe("Standard SLA applies.");
        contract.FulfilmentChecklist.Count.ShouldBe(2);
    }
}
