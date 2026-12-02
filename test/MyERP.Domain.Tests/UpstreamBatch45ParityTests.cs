using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using MyERP.Accounting;
using MyERP.Core;
using MyERP.CRM;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Permissions;
using MyERP.Purchasing;
using MyERP.Sales;
using Shouldly;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for upstream ERPNext PRs #68297, #70265, #70316, #70346, #70355,
/// plus authorization guards on Account, Supplier, and Customer custom endpoints.
/// </summary>
public class UpstreamBatch45ParityTests
{
    // -------------------------------------------------------------------------
    // PR #70316 & PR #70355: Chunked serial number regex batches in SLE & dimension checks
    // -------------------------------------------------------------------------

    [Fact]
    public void Pr70316_Pr70355_SerialNoRegexBatches_StayUnderByteBudgetAndEscapeSpecialChars()
    {
        // Generate 600 serial numbers (each ~22 bytes) -> ~13.8 KB total, must split into 2 batches under 10 KB each
        var serials = Enumerable.Range(1, 600).Select(i => $"SN-2026.{i:D6}+[X]").ToList();

        var slePatterns = SerialBatchBundleValidationService.BuildLegacySerialNoRegexPatterns(
            serials,
            SerialBatchBundleValidationService.LegacySleSerialNoPatternTemplate);
        slePatterns.Count.ShouldBeGreaterThan(1);
        slePatterns.All(p => Encoding.UTF8.GetByteCount(p) < 12_000).ShouldBeTrue();
        slePatterns[0].ShouldStartWith(@"\n(");
        slePatterns[0].ShouldContain(@"SN-2026\.000001\+\[X]");

        var dimPatterns = SerialBatchBundleValidationService.BuildLegacySerialNoRegexPatterns(
            serials,
            SerialBatchBundleValidationService.LegacyInventoryDimensionSerialNoPatternTemplate);
        dimPatterns.Count.ShouldBe(slePatterns.Count);
        dimPatterns[0].ShouldStartWith(@"[\n,][[:space:]]*(");
        dimPatterns[0].ShouldEndWith(@")[[:space:]]*[\n,]");

        // Blank entries ignored cleanly
        SerialBatchBundleValidationService.GetSerialNoRegexBatches(new[] { "", "  ", null }).ShouldBeEmpty();
    }

    // -------------------------------------------------------------------------
    // PR #70346: Deduplicate inward bundle batch numbers & skip query for Moving Average
    // -------------------------------------------------------------------------

    [Fact]
    public void Pr70346_InwardBundleBatchQuery_DeduplicatesAndSkipsNonFifoLifoMethods()
    {
        var entries = new[] { "B-001", "b-001", "B-002", "", null, " B-001 " };

        var fifoBatches = SerialBatchBundleValidationService.GetNonBatchwiseValuationCandidateBatchNumbers(
            entries, ValuationMethod.FIFO);
        fifoBatches.ShouldBe(new[] { "B-001", "B-002" });

        var lifoBatches = SerialBatchBundleValidationService.GetNonBatchwiseValuationCandidateBatchNumbers(
            entries, ValuationMethod.LIFO);
        lifoBatches.ShouldBe(new[] { "B-001", "B-002" });

        // Weighted Average does not need FIFO/LIFO queue batch lookup
        var avgBatches = SerialBatchBundleValidationService.GetNonBatchwiseValuationCandidateBatchNumbers(
            entries, ValuationMethod.WeightedAverage);
        avgBatches.ShouldBeEmpty();
    }

    // -------------------------------------------------------------------------
    // PR #70265: Load company contact on Shipment without Identity.Users read permission
    // -------------------------------------------------------------------------

    [Fact]
    public void Pr70265_ShipmentCompanyContact_ResolvesFromCurrentUserWithCompanyFallback()
    {
        var userContact = ShipmentAppService.BuildCompanyContact(
            currentUserName: "Aisyah",
            currentUserSurName: "Rahman",
            currentUserUserName: "aisyah",
            currentUserEmail: "aisyah@acme.my",
            currentUserPhone: "+60123456789",
            companyContactFallback: "Acme Sdn Bhd",
            companyEmailFallback: "ops@acme.my",
            companyPhoneFallback: "+60311112222");

        userContact.FullName.ShouldBe("Aisyah Rahman");
        userContact.Email.ShouldBe("aisyah@acme.my");
        userContact.Phone.ShouldBe("+60123456789");

        // Falls back to company contact details when user profile fields are blank
        var companyFallback = ShipmentAppService.BuildCompanyContact(
            currentUserName: null,
            currentUserSurName: null,
            currentUserUserName: "warehouse_user",
            currentUserEmail: null,
            currentUserPhone: null,
            companyContactFallback: "Acme Dispatch",
            companyEmailFallback: "dispatch@acme.my",
            companyPhoneFallback: "+60399998888");

        companyFallback.FullName.ShouldBe("Acme Dispatch");
        companyFallback.Email.ShouldBe("dispatch@acme.my");
        companyFallback.Phone.ShouldBe("+60399998888");
    }

    // -------------------------------------------------------------------------
    // PR #68297: Resolve user email addresses instead of sending mail to raw user IDs
    // -------------------------------------------------------------------------

    [Fact]
    public void Pr68297_EmailDigest_ResolvesUserIdsToEmailsAndSkipsNonEmailIds()
    {
        var userMap = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["user-101"] = "finance@acme.my",
            ["user-no-email"] = null,
        };

        var resolved = EmailDigestAppService.ResolveRecipientEmails(
            new[] { "user-101", "FINANCE@ACME.MY", "user-no-email", "raw_username_only", "cfo@acme.my", "" },
            userMap);

        resolved.ShouldBe(new[] { "finance@acme.my", "cfo@acme.my" });
    }

    // -------------------------------------------------------------------------
    // Auth hardening: Account, Supplier, Customer custom endpoints require policies
    // -------------------------------------------------------------------------

    [Fact]
    public void AuthHardening_CoreMasterDataCustomEndpointsRequireAuthorizePolicies()
    {
        AssertPolicy(typeof(AccountAppService), nameof(AccountAppService.GetTreeAsync), MyERPPermissions.Accounts.Default);
        AssertPolicy(typeof(AccountAppService), nameof(AccountAppService.MergeAccountAsync), MyERPPermissions.Accounts.Edit);

        AssertPolicy(typeof(SupplierAppService), nameof(SupplierAppService.GetSupplierOverviewAsync), MyERPPermissions.Suppliers.Default);
        AssertPolicy(typeof(SupplierAppService), nameof(SupplierAppService.GetSupplierTransactionsAsync), MyERPPermissions.Suppliers.Default);
        AssertPolicy(typeof(SupplierAppService), nameof(SupplierAppService.GetSupplierCompanyIdsAsync), MyERPPermissions.Suppliers.Default);

        AssertPolicy(typeof(CustomerAppService), nameof(CustomerAppService.GetCustomerOverviewAsync), MyERPPermissions.Customers.Default);
        AssertPolicy(typeof(CustomerAppService), nameof(CustomerAppService.GetCustomerTransactionsAsync), MyERPPermissions.Customers.Default);
        AssertPolicy(typeof(CustomerAppService), nameof(CustomerAppService.GetCustomerCompaniesAsync), MyERPPermissions.Customers.Default);
    }

    private static void AssertPolicy(Type serviceType, string methodName, string expectedPolicy)
    {
        var method = serviceType.GetMethod(methodName, BindingFlags.Public | BindingFlags.Instance);
        method.ShouldNotBeNull($"Expected method {serviceType.Name}.{methodName}");

        var policies = method!.GetCustomAttributes<AuthorizeAttribute>(inherit: true)
            .Select(a => a.Policy)
            .ToList();
        policies.ShouldContain(expectedPolicy, $"{serviceType.Name}.{methodName} must require {expectedPolicy}");
    }
}
