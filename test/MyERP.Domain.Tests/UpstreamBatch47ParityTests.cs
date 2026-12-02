using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using MyERP.Accounting;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Permissions;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for upstream ERPNext PR #70100 (portal order field-level read permissions)
/// and granular authorization guards on AddressAppService and AgingReportAppService.
/// </summary>
public class UpstreamBatch47ParityTests
{
    [Fact]
    public void Pr70100_PortalOrder_AppliesFieldReadPermissionsForDeskUsersAndGuardsCouponSavings()
    {
        var fields = new Dictionary<string, object?>
        {
            ["order_number"] = "SO-0001",
            ["net_total"] = 1000m,
            ["grand_total"] = 1060m,
            ["margin_rate_or_amount"] = 150m,
        };

        // Neither website nor Desk read permission -> blocked
        Should.Throw<BusinessException>(() =>
            TransactionValidationService.ApplyPortalOrderFieldReadPermissions(
                fields, hasWebsitePermission: false, hasDocumentReadPermission: false, readableFields: null));

        // Desk user with read permission only -> restricted fields stripped
        var readable = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "order_number", "grand_total" };
        var deskView = TransactionValidationService.ApplyPortalOrderFieldReadPermissions(
            fields, hasWebsitePermission: false, hasDocumentReadPermission: true, readableFields: readable);
        deskView.Keys.ShouldContain("order_number");
        deskView.Keys.ShouldContain("grand_total");
        deskView.Keys.ShouldNotContain("net_total");
        deskView.Keys.ShouldNotContain("margin_rate_or_amount");

        // Customer with website permission -> full portal view preserved
        var portalView = TransactionValidationService.ApplyPortalOrderFieldReadPermissions(
            fields, hasWebsitePermission: true, hasDocumentReadPermission: false, readableFields: readable);
        portalView.Count.ShouldBe(4);

        // Coupon savings only shown when all item pricing fields are readable (non-null)
        TransactionValidationService.CanDisplayPortalCouponSavings(
            "SAVE10",
            new (decimal?, decimal?, decimal?)[] { (100m, 2m, 10m), (50m, 1m, 5m) }).ShouldBeTrue();
        TransactionValidationService.CanDisplayPortalCouponSavings(
            "SAVE10",
            new (decimal?, decimal?, decimal?)[] { (100m, 2m, 10m), (null, 1m, 5m) }).ShouldBeFalse();
        TransactionValidationService.CanDisplayPortalCouponSavings(
            null,
            new (decimal?, decimal?, decimal?)[] { (100m, 2m, 10m) }).ShouldBeFalse();
    }

    [Fact]
    public void AuthHardening_AddressAndAgingReminderRequireGranularPolicies()
    {
        var addressClassPolicies = typeof(AddressAppService)
            .GetCustomAttributes<AuthorizeAttribute>(inherit: true)
            .Select(a => a.Policy)
            .ToList();
        addressClassPolicies.ShouldContain(MyERPPermissions.Customers.Default);

        AssertPolicy(typeof(AddressAppService), nameof(AddressAppService.CreateAsync), MyERPPermissions.Customers.Create);
        AssertPolicy(typeof(AddressAppService), nameof(AddressAppService.UpdateAsync), MyERPPermissions.Customers.Edit);
        AssertPolicy(typeof(AddressAppService), nameof(AddressAppService.DeleteAsync), MyERPPermissions.Customers.Delete);

        AssertPolicy(typeof(AgingReportAppService), nameof(AgingReportAppService.SendPaymentReminderAsync), MyERPPermissions.Dunnings.Create);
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
