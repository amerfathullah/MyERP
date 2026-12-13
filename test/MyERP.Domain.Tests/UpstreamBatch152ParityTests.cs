using System;
using System.Collections.Generic;
using MyERP.Accounting.DomainServices;
using MyERP.Core.DomainServices;
using MyERP.CRM.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch152ParityTests
{
    [Fact]
    public void TransactionDeletionRecord_RejectsAndSkipsExcludedDocTypes_PR70514()
    {
        var protectedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Company", "User" };
        var excludedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Customer", "Item" };

        Should.NotThrow(() =>
            TransactionValidationService.ValidateTransactionDeletionDocTypes(
                new[] { "Sales Invoice", "Purchase Order" }, protectedSet, excludedSet));

        Should.Throw<BusinessException>(() =>
            TransactionValidationService.ValidateTransactionDeletionDocTypes(
                new[] { "Sales Invoice", "Customer" }, protectedSet, excludedSet))
            .Data["detail"]!.ToString()!.ShouldContain("Excluded DocTypes");

        Should.Throw<BusinessException>(() =>
            TransactionValidationService.ValidateTransactionDeletionDocTypes(
                new[] { "Company" }, protectedSet, excludedSet))
            .Data["detail"]!.ToString()!.ShouldContain("protected DocType");

        var (imported, skipped) = TransactionValidationService.FilterTransactionDeletionCsvImport(
            new[] { "Sales Invoice", "Company", "Item", "Journal Entry" },
            protectedSet,
            excludedSet);

        imported.ShouldBe(new[] { "Sales Invoice", "Journal Entry" });
        skipped.ShouldBe(new[] { "Company: Protected DocType", "Item: Excluded DocType" });
    }

    [Fact]
    public void SubscriptionPlan_ValidatesPriceDeterminationMandatoryFields_PR70522()
    {
        Should.Throw<BusinessException>(() =>
            SubscriptionPlan.ValidatePriceDeterminationRequirements("Fixed Rate", null, null));
        Should.Throw<BusinessException>(() =>
            SubscriptionPlan.ValidatePriceDeterminationRequirements("Monthly Rate", null, null));
        Should.NotThrow(() =>
            SubscriptionPlan.ValidatePriceDeterminationRequirements("Fixed Rate", 49.99m, null));

        Should.Throw<BusinessException>(() =>
            SubscriptionPlan.ValidatePriceDeterminationRequirements("Based On Price List", null, null));
        Should.NotThrow(() =>
            SubscriptionPlan.ValidatePriceDeterminationRequirements("Based On Price List", null, Guid.NewGuid()));
    }

    [Fact]
    public void AccountingDimension_DeduplicatesLinkQueryFields_PR70245()
    {
        var fields = AccountingDimensionService.BuildDeduplicatedDimensionQueryFields(
            new[] { "name" },
            new[] { "name", "cost_center_name", "NAME", "company" });

        fields.ShouldBe(new[] { "name", "cost_center_name", "company" });
    }

    [Fact]
    public void Appointment_SelectsDefaultSlotAndIgnoresStaleRequests_PR70570()
    {
        var slots = new[]
        {
            ("09:00", false),
            ("10:00", true),
            ("11:00", true),
        };

        Appointment.ResolveDefaultAvailableTimeSlot(slots, requestId: 2, latestRequestId: 2)
            .ShouldBe("10:00");

        // Stale async response ignored
        Appointment.ResolveDefaultAvailableTimeSlot(slots, requestId: 1, latestRequestId: 2)
            .ShouldBeNull();

        // No available slots
        Appointment.ResolveDefaultAvailableTimeSlot(new[] { ("09:00", false) }, requestId: 2, latestRequestId: 2)
            .ShouldBeNull();
    }
}
