using System;
using MyERP.Assets.Entities;
using MyERP.Maintenance;
using MyERP.Maintenance.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Assets;

public class AssetShiftAndMaintenanceLogParityTests
{
    [Fact]
    public void AssetShiftFactor_TrimsName_AndRejectsNonPositiveFactor()
    {
        var factor = new AssetShiftFactor(Guid.NewGuid(), "  Double Shift  ", 2.0m);
        factor.ShiftName.ShouldBe("Double Shift");
        factor.Factor.ShouldBe(2.0m);

        factor.SetShiftName("  Triple Shift ");
        factor.SetFactor(3.0m);
        factor.ShiftName.ShouldBe("Triple Shift");
        factor.Factor.ShouldBe(3.0m);

        Should.Throw<BusinessException>(() => new AssetShiftFactor(Guid.NewGuid(), "Zero", 0m))
            .Code.ShouldBe(MyERPDomainErrorCodes.AmountMustBePositive);

        Should.Throw<BusinessException>(() => factor.SetFactor(-1m))
            .Code.ShouldBe(MyERPDomainErrorCodes.AmountMustBePositive);
    }

    [Fact]
    public void AssetMaintenanceLog_Complete_RejectsFutureDateNegativeCostAndDoubleComplete()
    {
        var log = new AssetMaintenanceLog(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            "Belt Inspection",
            DateTime.UtcNow.Date);

        Should.Throw<BusinessException>(() => log.Complete(DateTime.UtcNow.Date.AddDays(1)))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        Should.Throw<BusinessException>(() => log.Complete(DateTime.UtcNow.Date, cost: -10m))
            .Code.ShouldBe(MyERPDomainErrorCodes.AmountMustBePositive);

        log.Complete(DateTime.UtcNow.Date, "Checked tension", cost: 0m);
        log.Status.ShouldBe(AssetMaintenanceStatus.Completed);
        log.Cost.ShouldBe(0m);

        Should.Throw<BusinessException>(() => log.Complete(DateTime.UtcNow.Date))
            .Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);

        log.Cancel();
        log.Status.ShouldBe(AssetMaintenanceStatus.Cancelled);

        Should.Throw<BusinessException>(() => log.Cancel())
            .Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);
    }

    [Fact]
    public void AssetMaintenanceTeam_SetTeamName_TrimsAndRejectsBlank()
    {
        var team = new AssetMaintenanceTeam(Guid.NewGuid(), Guid.NewGuid(), "  Alpha Crew  ");
        team.TeamName.ShouldBe("Alpha Crew");

        team.SetTeamName("  Beta Crew ");
        team.TeamName.ShouldBe("Beta Crew");

        Should.Throw<ArgumentException>(() => team.SetTeamName("   "));
    }
}
