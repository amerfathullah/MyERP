using System;
using System.Collections.Generic;
using MyERP.Projects.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Projects;

public class ProjectsSupportParityDomainTests
{
    [Fact]
    public void ProjectTemplate_SetTasks_DetectsMultiHopCircularDependency_AndRejectsNegativeValues()
    {
        var template = new ProjectTemplate(Guid.NewGuid(), "ERP Rollout");
        var kA = Guid.NewGuid();
        var kB = Guid.NewGuid();
        var kC = Guid.NewGuid();

        var cycleEx = Should.Throw<BusinessException>(() => template.SetTasks(new[]
        {
            (kA, "Design", 1m, 8m, false, new List<Guid> { kC }),
            (kB, "Build", 1m, 16m, false, new List<Guid> { kA }),
            (kC, "Test", 1m, 8m, false, new List<Guid> { kB }),
        }));
        cycleEx.Code.ShouldBe(MyERPDomainErrorCodes.CircularDependencyDetected);

        var negEx = Should.Throw<BusinessException>(() => template.SetTasks(new[]
        {
            (kA, "Design", -1m, 8m, false, new List<Guid>()),
        }));
        negEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Acyclic DAG succeeds
        template.SetTasks(new[]
        {
            (kA, "Design", 1m, 8m, false, new List<Guid>()),
            (kB, "Build", 2m, 16m, false, new List<Guid> { kA }),
            (kC, "Go-Live", 1m, 4m, true, new List<Guid> { kB }),
        });
        template.Tasks.Count.ShouldBe(3);
    }

    [Fact]
    public void ActivityCost_RejectsNegativeRates()
    {
        var ex1 = Should.Throw<BusinessException>(() =>
            new ActivityCost(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), -10m, 50m));
        ex1.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        var cost = new ActivityCost(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 120m, 60m);
        var ex2 = Should.Throw<BusinessException>(() => cost.SetRates(120m, -1m));
        ex2.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }

    [Fact]
    public void ProjectUpdate_EnforcesPercentCompleteRange()
    {
        var exLow = Should.Throw<BusinessException>(() =>
            new ProjectUpdate(Guid.NewGuid(), Guid.NewGuid(), DateTime.UtcNow.Date, -5m));
        exLow.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        var exHigh = Should.Throw<BusinessException>(() =>
            new ProjectUpdate(Guid.NewGuid(), Guid.NewGuid(), DateTime.UtcNow.Date, 105m));
        exHigh.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        var update = new ProjectUpdate(Guid.NewGuid(), Guid.NewGuid(), DateTime.UtcNow.Date, 50m);
        update.SetPercentComplete(100m);
        update.PercentComplete.ShouldBe(100m);
    }
}
