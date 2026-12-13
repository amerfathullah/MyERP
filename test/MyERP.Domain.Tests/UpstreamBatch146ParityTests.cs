using System;
using MyERP.HumanResources.DomainServices;
using MyERP.Inventory.DomainServices;
using Shouldly;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch146ParityTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public void StockEntry_AllowZeroValuation_IncludesCustomerProvidedItem_PR71133(
        bool allowZeroValuationRate,
        bool isCustomerProvidedItem,
        bool expected)
    {
        StockEntryManager.ShouldAllowZeroValuationForStockEntryItem(
            allowZeroValuationRate,
            isCustomerProvidedItem).ShouldBe(expected);
    }

    [Fact]
    public void StandaloneReturn_WithAllowZeroValuationAndZeroIncomingRate_PreservesZero_PR71173()
    {
        StockValuationService.ShouldPreserveZeroIncomingRateForStandaloneReturn(
            isReturn: true,
            returnAgainstId: null,
            allowZeroValuationRate: true,
            incomingRate: 0m).ShouldBeTrue();

        StockValuationService.ShouldPreserveZeroIncomingRateForStandaloneReturn(
            isReturn: true,
            returnAgainstId: Guid.Empty,
            allowZeroValuationRate: true,
            incomingRate: 0m).ShouldBeTrue();

        // Non-zero incoming rate or linked return or unchecked flag must not force zero
        StockValuationService.ShouldPreserveZeroIncomingRateForStandaloneReturn(
            isReturn: true,
            returnAgainstId: Guid.NewGuid(),
            allowZeroValuationRate: true,
            incomingRate: 0m).ShouldBeFalse();

        StockValuationService.ShouldPreserveZeroIncomingRateForStandaloneReturn(
            isReturn: true,
            returnAgainstId: null,
            allowZeroValuationRate: false,
            incomingRate: 0m).ShouldBeFalse();

        StockValuationService.ShouldPreserveZeroIncomingRateForStandaloneReturn(
            isReturn: true,
            returnAgainstId: null,
            allowZeroValuationRate: true,
            incomingRate: 25m).ShouldBeFalse();

        StockValuationService.ShouldPreserveZeroIncomingRateForStandaloneReturn(
            isReturn: false,
            returnAgainstId: null,
            allowZeroValuationRate: true,
            incomingRate: 0m).ShouldBeFalse();

        StockValuationService.ResolveMappedReturnAllowZeroValuationRate(true).ShouldBeTrue();
        StockValuationService.ResolveMappedReturnAllowZeroValuationRate(false).ShouldBeFalse();
    }

    [Theory]
    [InlineData("Company Email", "CompanyEmail")]
    [InlineData("Personal Email", "PersonalEmail")]
    [InlineData("User Email", "UserId")]
    [InlineData("User ID", "UserId")]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("Other", null)]
    public void Employee_ResolvePreferredEmailField_MatchesOptionMap_PR70640(
        string? option,
        string? expectedField)
    {
        EmployeeLifecycleManager.ResolvePreferredEmailField(option).ShouldBe(expectedField);
    }

    [Fact]
    public void Employee_ResolvePreferredEmail_AndUserEmailSync_PR70640()
    {
        EmployeeLifecycleManager.ResolvePreferredEmail(
            "Company Email",
            "corp@example.com",
            "me@example.com",
            "user@example.com").ShouldBe("corp@example.com");

        EmployeeLifecycleManager.ResolvePreferredEmail(
            "Personal Email",
            "corp@example.com",
            "me@example.com",
            "user@example.com").ShouldBe("me@example.com");

        EmployeeLifecycleManager.ResolvePreferredEmail(
            "User Email",
            "corp@example.com",
            "me@example.com",
            "user@example.com").ShouldBe("user@example.com");

        EmployeeLifecycleManager.ResolvePreferredEmail(
            "User ID",
            "corp@example.com",
            "me@example.com",
            "user@example.com").ShouldBe("user@example.com");

        EmployeeLifecycleManager.ResolvePreferredEmail(
            null,
            "corp@example.com",
            "me@example.com",
            "user@example.com").ShouldBeNull();

        EmployeeLifecycleManager.ShouldSyncUserEmailToEmployee("User Email", userEmailChanged: true).ShouldBeTrue();
        EmployeeLifecycleManager.ShouldSyncUserEmailToEmployee("User ID", userEmailChanged: true).ShouldBeTrue();
        EmployeeLifecycleManager.ShouldSyncUserEmailToEmployee("User Email", userEmailChanged: false).ShouldBeFalse();
        EmployeeLifecycleManager.ShouldSyncUserEmailToEmployee("Company Email", userEmailChanged: true).ShouldBeFalse();
        EmployeeLifecycleManager.ShouldSyncUserEmailToEmployee("Personal Email", userEmailChanged: true).ShouldBeFalse();
        EmployeeLifecycleManager.ShouldSyncUserEmailToEmployee(null, userEmailChanged: true).ShouldBeFalse();
    }
}
