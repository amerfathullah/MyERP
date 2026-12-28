using System;
using MyERP.Purchasing.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Purchasing;

public class SupplierScorecardParityDomainTests
{
    [Fact]
    public void ScorecardPeriod_Submit_RejectsOutOfRangeScores()
    {
        var period = new ScorecardPeriod(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            new DateTime(2026, 1, 1), new DateTime(2026, 1, 31));

        Should.Throw<BusinessException>(() => period.Submit(-1m))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        Should.Throw<BusinessException>(() => period.Submit(101m))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        period.Submit(88.5m);
        period.TotalScore.ShouldBe(88.5m);
        period.IsSubmitted.ShouldBeTrue();
    }

    [Fact]
    public void SupplierScorecard_ClearAndReplaceStandingsAndCriteria_ValidatesCleanly()
    {
        var sc = new SupplierScorecard(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        sc.AddStanding("Poor", 0, 50, preventPos: true);
        sc.AddStanding("Good", 50, 100);
        sc.AddCriterion("Delivery", 100, 100);
        sc.Validate();

        sc.ClearStandings();
        sc.ClearCriteria();
        sc.AddStanding("Critical", 0, 30, preventPos: true, preventRfqs: true);
        sc.AddStanding("Standard", 30, 100);
        sc.AddCriterion("Delivery", 60, 100);
        sc.AddCriterion("Quality", 40, 100);
        sc.Validate();

        sc.Standings.Count.ShouldBe(2);
        sc.Criteria.Count.ShouldBe(2);
    }

    [Fact]
    public void SupplierScorecardVariable_ValidatesParamNameIdentifier()
    {
        Should.Throw<BusinessException>(() =>
            new SupplierScorecardVariable(Guid.NewGuid(), "Bad Param", "123invalid", "get_bad"))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        Should.Throw<BusinessException>(() =>
            new SupplierScorecardVariable(Guid.NewGuid(), "Space Param", "late days", "get_bad"))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        var valid = new SupplierScorecardVariable(Guid.NewGuid(), "Total Days Late", "tot_days_late", "get_total_days_late");
        valid.ParamName.ShouldBe("tot_days_late");
    }
}
