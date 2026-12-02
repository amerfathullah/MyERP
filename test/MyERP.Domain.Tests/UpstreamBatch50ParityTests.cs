using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using MyERP.Core;
using MyERP.Permissions;
using Shouldly;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 50: real PO-to-PR supplier lead time and on-time delivery KPIs
/// (removing hardcoded 7-day / 80% placeholders) and granular authorization on PartyPerformanceAppService.
/// </summary>
public class UpstreamBatch50ParityTests
{
    [Fact]
    public void PartyPerformance_CalculateSupplierDeliveryMetrics_UsesActualPoOrderAndExpectedDates()
    {
        var po1 = Guid.NewGuid();
        var po2 = Guid.NewGuid();
        var po3 = Guid.NewGuid();

        var poDates = new Dictionary<Guid, (DateTime OrderDate, DateTime? ExpectedDate)>
        {
            // Delivered in 3 days, on time (expected +5d)
            [po1] = (new DateTime(2026, 11, 1), new DateTime(2026, 11, 6)),
            // Delivered in 9 days, late (expected +5d)
            [po2] = (new DateTime(2026, 11, 1), new DateTime(2026, 11, 6)),
            // Delivered in 6 days, on time (exact expected date)
            [po3] = (new DateTime(2026, 11, 1), new DateTime(2026, 11, 7)),
        };

        var receipts = new (DateTime, Guid?)[]
        {
            (new DateTime(2026, 11, 4), po1),
            (new DateTime(2026, 11, 10), po2),
            (new DateTime(2026, 11, 7), po3),
            // Unlinked receipt ignored for PO lead time
            (new DateTime(2026, 11, 15), null),
        };

        var (avgLeadTime, onTimePercent) = PartyPerformanceAppService.CalculateSupplierDeliveryMetrics(receipts, poDates);

        // (3 + 9 + 6) / 3 = 6.00 days; 2 of 3 on-time = 67%
        avgLeadTime.ShouldBe(6m);
        onTimePercent.ShouldBe(67);
    }

    [Fact]
    public void PartyPerformance_CalculateSupplierDeliveryMetrics_HandlesEmptyOrUnlinkedReceipts()
    {
        var empty = PartyPerformanceAppService.CalculateSupplierDeliveryMetrics(
            Array.Empty<(DateTime, Guid?)>(),
            new Dictionary<Guid, (DateTime, DateTime?)>());

        empty.AverageLeadTimeDays.ShouldBe(0m);
        empty.OnTimeDeliveryPercent.ShouldBe(100);
    }

    [Fact]
    public void AuthHardening_PartyPerformanceMethodsRequireGranularPolicies()
    {
        AssertMethodPolicy(typeof(PartyPerformanceAppService), nameof(PartyPerformanceAppService.GetCustomerPerformanceAsync), MyERPPermissions.Customers.Default);
        AssertMethodPolicy(typeof(PartyPerformanceAppService), nameof(PartyPerformanceAppService.GetSupplierPerformanceAsync), MyERPPermissions.Suppliers.Default);
        AssertMethodPolicy(typeof(PartyPerformanceAppService), nameof(PartyPerformanceAppService.GetPoFulfillmentReportAsync), MyERPPermissions.PurchaseOrders.Default);
    }

    private static void AssertMethodPolicy(Type serviceType, string methodName, string expectedPolicy)
    {
        var method = serviceType.GetMethod(methodName, BindingFlags.Public | BindingFlags.Instance);
        method.ShouldNotBeNull($"Expected method {serviceType.Name}.{methodName}");

        var policies = method!.GetCustomAttributes<AuthorizeAttribute>(inherit: true)
            .Select(a => a.Policy)
            .ToList();
        policies.ShouldContain(expectedPolicy, $"{serviceType.Name}.{methodName} must require {expectedPolicy}");
    }
}
