using System;
using MyERP.Accounting.DomainServices;
using MyERP.Sales.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

public class UpstreamBatch257ParityTests
{
    [Fact]
    public void AccountingDimension_BuildsUserScopedReportFilterOptionsDeduplicatingBuiltIns_PR70468()
    {
        // Financial Statements include leading blank option + Cost Center + Project + user-visible custom dimensions
        var fsOptions = AccountingDimensionService.BuildReportDimensionFilterOptions(
            new[] { "Branch", "Project", "Department", "Branch" },
            includeBlankOption: true);
        fsOptions.ShouldBe(new[] { "", "Cost Center", "Project", "Branch", "Department" });

        // Dimension-wise Accounts Balance Report omits leading blank option
        var dimReportOptions = AccountingDimensionService.BuildReportDimensionFilterOptions(
            new[] { "Branch" },
            includeBlankOption: false);
        dimReportOptions.ShouldBe(new[] { "Cost Center", "Project", "Branch" });
    }

    [Fact]
    public void LoyaltyPointService_RequiresDocumentLevelCustomerWritePermission_PR70749()
    {
        var customerId = Guid.NewGuid();

        Should.NotThrow(() =>
            LoyaltyPointService.ValidateCustomerDocumentWritePermissionForLoyaltyProgram(
                customerId, hasDocumentWritePermission: true));

        var ex = Should.Throw<BusinessException>(() =>
            LoyaltyPointService.ValidateCustomerDocumentWritePermissionForLoyaltyProgram(
                customerId, hasDocumentWritePermission: false));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain(customerId.ToString());
    }
}
