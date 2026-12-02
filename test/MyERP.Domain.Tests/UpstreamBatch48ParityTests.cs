using System;
using System.Linq;
using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using MyERP.Accounting;
using MyERP.Inventory;
using MyERP.Permissions;
using MyERP.Sales;
using MyERP.Tax;
using Shouldly;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 48 authorization hardening across financial, tax, inventory reporting,
/// and statement email endpoints (replacing bare [Authorize] with granular MyERPPermissions policies).
/// </summary>
public class UpstreamBatch48ParityTests
{
    [Fact]
    public void AuthHardening_FinancialAndTaxReportServicesRequireAccountsPermission()
    {
        AssertClassPolicy(typeof(StatementOfAccountsAppService), MyERPPermissions.Accounts.Default);
        AssertClassPolicy(typeof(ProfitLossByCostCenterAppService), MyERPPermissions.Accounts.Default);
        AssertClassPolicy(typeof(TaxSummaryReportAppService), MyERPPermissions.Accounts.Default);
        AssertMethodPolicy(typeof(DocumentEmailAppService), nameof(DocumentEmailAppService.SendStatementEmailAsync), MyERPPermissions.Accounts.Default);
    }

    [Fact]
    public void AuthHardening_PartyDashboardAndStockReportServicesRequireGranularPolicies()
    {
        AssertMethodPolicy(typeof(PartyDashboardAppService), nameof(PartyDashboardAppService.GetCustomerDashboardAsync), MyERPPermissions.Customers.Default);
        AssertMethodPolicy(typeof(PartyDashboardAppService), nameof(PartyDashboardAppService.GetSupplierDashboardAsync), MyERPPermissions.Suppliers.Default);

        AssertMethodPolicy(typeof(StockGlComparisonAppService), nameof(StockGlComparisonAppService.GetComparisonAsync), MyERPPermissions.StockEntries.Default);
        AssertMethodPolicy(typeof(StockGlComparisonAppService), nameof(StockGlComparisonAppService.CreateGlRepostingEntriesAsync), MyERPPermissions.StockEntries.Create);
        AssertClassPolicy(typeof(StockValuationSummaryAppService), MyERPPermissions.StockEntries.Default);
    }

    private static void AssertClassPolicy(Type serviceType, string expectedPolicy)
    {
        var policies = serviceType
            .GetCustomAttributes<AuthorizeAttribute>(inherit: true)
            .Select(a => a.Policy)
            .ToList();
        policies.ShouldContain(expectedPolicy, $"{serviceType.Name} must require {expectedPolicy}");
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
