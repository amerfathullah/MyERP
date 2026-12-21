using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Manufacturing.DomainServices;
using MyERP.Manufacturing.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests for Batch 265:
/// - PR #71685 (Part 3): Plant Run machine switching guards, held workstation detection (breakdown or
///   capacity-filled draft WIP/On Hold cards), and free alternative machines hint.
/// - PR #71811: Gantt calendar rules — Job Card expected dates read-only when scheduled time logs exist,
///   and same-project movable-status check for cascading waiting Tasks.
/// </summary>
public class UpstreamBatch265ParityTests
{
    [Fact]
    public void PlantRun_WorkstationChange_ShouldRejectAfterStartAndRejectWrongType()
    {
        var alts = new[] { "Mixer-1", "Mixer-2" };

        Should.NotThrow(() => WorkOrderManager.ValidatePlantWorkstationChange("Mixing", hasTimeLogs: false, "Mixer-2", alts));

        var startedEx = Should.Throw<BusinessException>(() =>
            WorkOrderManager.ValidatePlantWorkstationChange("Mixing", hasTimeLogs: true, "Mixer-2", alts));
        (startedEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("can be changed only before it starts");

        var wrongTypeEx = Should.Throw<BusinessException>(() =>
            WorkOrderManager.ValidatePlantWorkstationChange("Mixing", hasTimeLogs: false, "Oven-1", alts));
        (wrongTypeEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("same Workstation Type");
    }

    [Fact]
    public void PlantRun_HeldWorkstationsAndMachineOptions_ShouldDetectBreakdownsCapacityAndHintFreeMachines()
    {
        var selfCard = Guid.NewGuid();
        var otherCard1 = Guid.NewGuid();
        var otherCard2 = Guid.NewGuid();
        var candidates = new[] { "Mixer-1", "Mixer-2", "Mixer-3", "Mixer-4" };

        var held = WorkOrderManager.GetHeldPlantWorkstations(
            candidates,
            brokenWorkstations: new HashSet<string> { "Mixer-1" },
            capacityByWorkstation: new Dictionary<string, int>
            {
                ["Mixer-2"] = 1,
                ["Mixer-3"] = 2,
                ["Mixer-4"] = 1,
            },
            activeCards: new[]
            {
                (selfCard, "Mixer-4", "Work In Progress", true),      // self card excluded
                (otherCard1, "Mixer-2", "On Hold", true),             // fills capacity 1 on Mixer-2
                (otherCard2, "Mixer-3", "Work In Progress", true),    // 1 of 2 on Mixer-3 -> still has capacity
            },
            excludeJobCardId: selfCard);

        held.ShouldContain("Mixer-1");
        held.ShouldContain("Mixer-2");
        held.ShouldNotContain("Mixer-3");
        held.ShouldNotContain("Mixer-4");

        var freeAtNow = new HashSet<string> { "Mixer-1", "Mixer-2", "Mixer-3", "Mixer-4" };
        var (options, hint) = WorkOrderManager.BuildPlantMachineOptionsAndHint(
            currentWorkstation: "Mixer-1",
            alternativeWorkstations: candidates,
            freeWorkstationsAtNow: freeAtNow,
            heldWorkstations: held);

        options.Single(o => o.Workstation == "Mixer-1").IsFree.ShouldBeFalse();
        options.Single(o => o.Workstation == "Mixer-2").IsFree.ShouldBeFalse();
        options.Single(o => o.Workstation == "Mixer-3").IsFree.ShouldBeTrue();
        options.Single(o => o.Workstation == "Mixer-4").IsFree.ShouldBeTrue();

        hint.ShouldBe("Free machines of the same type: Mixer-3, Mixer-4. Select one in Machine and start again.");

        // When no other free machines exist, hint is empty
        var (_, emptyHint) = WorkOrderManager.BuildPlantMachineOptionsAndHint(
            currentWorkstation: "Mixer-3",
            alternativeWorkstations: new[] { "Mixer-1", "Mixer-2", "Mixer-3" },
            freeWorkstationsAtNow: freeAtNow,
            heldWorkstations: held);
        emptyHint.ShouldBeEmpty();
    }

    [Fact]
    public void GanttRules_ShouldLockJobCardScheduledDatesAndMoveSameProjectWaitingTasksOnly()
    {
        JobCard.AreExpectedDatesReadOnly(scheduledTimeLogCount: 0).ShouldBeFalse();
        JobCard.AreExpectedDatesReadOnly(scheduledTimeLogCount: 2).ShouldBeTrue();

        var projA = Guid.NewGuid();
        var projB = Guid.NewGuid();

        JobCard.ShouldGanttMoveWaitingTask("Open", projA, projA).ShouldBeTrue();
        JobCard.ShouldGanttMoveWaitingTask("Working", projA, projA).ShouldBeTrue();
        JobCard.ShouldGanttMoveWaitingTask("Overdue", null, null).ShouldBeTrue();

        // Different project or non-movable status does not cascade
        JobCard.ShouldGanttMoveWaitingTask("Open", projA, projB).ShouldBeFalse();
        JobCard.ShouldGanttMoveWaitingTask("Completed", projA, projA).ShouldBeFalse();
        JobCard.ShouldGanttMoveWaitingTask("Pending Review", projA, projA).ShouldBeFalse();
    }
}
