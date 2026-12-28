using System;
using MyERP.Manufacturing.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Manufacturing;

public class OperationRoutingWorkstationTypeParityTests
{
    [Fact]
    public void Operation_DefaultsBlankDescriptionToName_AndRejectsSelfOrDuplicateSubOperations()
    {
        var opId = Guid.NewGuid();
        var childA = Guid.NewGuid();
        var childB = Guid.NewGuid();
        var op = new Operation(opId, "  Laser Cutting  ");

        op.Name.ShouldBe("Laser Cutting");
        op.Description.ShouldBe("Laser Cutting");

        op.SetDescription("   ");
        op.Description.ShouldBe("Laser Cutting");

        op.SetSubOperations(new[]
        {
            (childA, 15m, (string?)"Setup"),
            (childB, 30m, (string?)"Cut"),
        });
        op.TotalOperationTime.ShouldBe(45m);

        var selfEx = Should.Throw<BusinessException>(() =>
            op.SetSubOperations(new[] { (opId, 10m, (string?)null) }));
        selfEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        var dupEx = Should.Throw<BusinessException>(() =>
            op.SetSubOperations(new[]
            {
                (childA, 10m, (string?)null),
                (childA, 20m, (string?)null),
            }));
        dupEx.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);

        var negEx = Should.Throw<BusinessException>(() =>
            op.SetSubOperations(new[] { (childA, -5m, (string?)null) }));
        negEx.Code.ShouldBe(MyERPDomainErrorCodes.AmountMustBePositive);
    }

    [Fact]
    public void Routing_AutoAssignsZeroSequenceId_AndValidatesMonotonicAndNonNegativeInputs()
    {
        var routing = new Routing(Guid.NewGuid(), "  PCB Assembly  ");
        routing.Name.ShouldBe("PCB Assembly");

        var op1 = Guid.NewGuid();
        var op2 = Guid.NewGuid();
        var op3 = Guid.NewGuid();

        routing.AddOperation(op1, 0, 15m);
        routing.AddOperation(op2, 10, 30m);
        routing.AddOperation(op3, 0, 20m);

        routing.Operations[0].SequenceId.ShouldBe(1);
        routing.Operations[1].SequenceId.ShouldBe(10);
        routing.Operations[2].SequenceId.ShouldBe(11);

        routing.ReplaceOperations(new[]
        {
            (op1, 5, 12m, (Guid?)null, (string?)null, true, (decimal?)0.5m),
            (op2, 0, 18m, (Guid?)null, (string?)null, false, (decimal?)null),
        });
        routing.Operations[0].SequenceId.ShouldBe(5);
        routing.Operations[1].SequenceId.ShouldBe(6);

        Should.Throw<BusinessException>(() => routing.AddOperation(Guid.Empty, 10, 5m))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        Should.Throw<BusinessException>(() => routing.AddOperation(op1, 10, -1m))
            .Code.ShouldBe(MyERPDomainErrorCodes.AmountMustBePositive);

        Should.Throw<BusinessException>(() => routing.AddOperation(op1, 10, 5m, weightPerPiece: -0.1m))
            .Code.ShouldBe(MyERPDomainErrorCodes.AmountMustBePositive);
    }

    [Fact]
    public void WorkstationType_AndWorkstation_EnforceCaseInsensitiveUniqueComponentsAndCostMapEquality()
    {
        var wt = new WorkstationType(Guid.NewGuid(), "  CNC Mill  ");
        wt.Name.ShouldBe("CNC Mill");

        wt.ReplaceCosts(new[]
        {
            (" Electricity ", 25m),
            ("Labor", 75m),
        });
        wt.HourRate.ShouldBe(100m);

        Should.Throw<BusinessException>(() => wt.ReplaceCosts(new[]
        {
            ("Electricity", 25m),
            ("electricity", 10m),
        }));

        Should.Throw<BusinessException>(() => wt.ReplaceCosts(new[]
        {
            ("Labor", -1m),
        })).Code.ShouldBe(MyERPDomainErrorCodes.AmountMustBePositive);

        var ws = new Workstation(Guid.NewGuid(), Guid.NewGuid(), "CNC-01");
        ws.ReplaceCosts(new[]
        {
            ("electricity", 25m),
            ("LABOR", 75m),
        });
        ws.HourRate.ShouldBe(100m);

        Should.Throw<BusinessException>(() => ws.ReplaceCosts(new[]
        {
            ("Labor", 50m),
            ("labor", 20m),
        }));

        var wtMap = WorkstationType.BuildCostMap(new[] { ("Electricity", 25m), ("Labor", 75m) });
        var wsMap = WorkstationType.BuildCostMap(new[] { ("electricity", 25m), ("LABOR", 75m) });
        WorkstationType.CostMapsEqual(wtMap, wsMap).ShouldBeTrue();

        var customMap = WorkstationType.BuildCostMap(new[] { ("Electricity", 30m), ("Labor", 75m) });
        WorkstationType.CostMapsEqual(wtMap, customMap).ShouldBeFalse();
    }

    [Fact]
    public void DowntimeEntry_SetStopReason_TrimsAndRejectsWhitespace()
    {
        var start = new DateTime(2026, 6, 1, 8, 0, 0, DateTimeKind.Utc);
        var entry = new DowntimeEntry(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            start, start.AddMinutes(45), "  Machine malfunction  ");

        entry.StopReason.ShouldBe("Machine malfunction");
        entry.DowntimeMinutes.ShouldBe(45m);

        entry.SetStopReason("  Electricity down ");
        entry.StopReason.ShouldBe("Electricity down");

        Should.Throw<ArgumentException>(() => entry.SetStopReason("   "));
    }
}
