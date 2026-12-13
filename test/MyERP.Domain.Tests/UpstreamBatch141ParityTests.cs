using System;
using System.Collections.Generic;
using MyERP.Assets.Entities;
using MyERP.CRM.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

public class UpstreamBatch141ParityTests
{
    [Fact]
    public void Asset_LinkManualDepreciationJournalEntry_MatchesByDateAndLinksOnlyFirstRow()
    {
        // Per ERPNext PR #70282: compare schedule_date by calendar date (ignoring time-of-day)
        // and stop after linking the first matching row so duplicate rows on the same date stay unlinked.
        var companyId = Guid.NewGuid();
        var asset = new Asset(Guid.NewGuid(), companyId, "AST-001", "Lathe", new DateTime(2026, 1, 1), 1000m);
        var row1 = new DepreciationScheduleEntry(
            Guid.NewGuid(), asset.Id, new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc), 100.004m, 100.004m);
        var row2 = new DepreciationScheduleEntry(
            Guid.NewGuid(), asset.Id, new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc), 100.000m, 200.004m);
        asset.DepreciationSchedule.Add(row1);
        asset.DepreciationSchedule.Add(row2);

        var jeId = Guid.NewGuid();
        // Posting date includes time-of-day, still matches calendar date 2026-12-31
        var linked = asset.LinkManualDepreciationJournalEntry(
            new DateTime(2026, 12, 31, 14, 30, 0, DateTimeKind.Utc), debitAmount: 100m, journalEntryId: jeId);

        linked.ShouldBe(row1);
        row1.JournalEntryId.ShouldBe(jeId);
        row1.IsBooked.ShouldBeTrue();
        row2.JournalEntryId.ShouldBeNull();
        row2.IsBooked.ShouldBeFalse();
    }

    [Fact]
    public void StockEntry_ShouldSkipStockExpensePairGl_SkipsOpeningEntries()
    {
        // Per ERPNext PR #71367: opening stock was not bought in this period and adds no expense to stock.
        StockEntry.ShouldSkipStockExpensePairGl(documentIsOpening: true, itemIsOpening: false).ShouldBeTrue();
        StockEntry.ShouldSkipStockExpensePairGl(documentIsOpening: false, itemIsOpening: true).ShouldBeTrue();
        StockEntry.ShouldSkipStockExpensePairGl(documentIsOpening: false, itemIsOpening: false).ShouldBeFalse();

        var openingSe = new StockEntry(Guid.NewGuid(), Guid.NewGuid(), StockEntryType.MaterialReceipt, DateTime.UtcNow)
        {
            IsOpening = true,
        };
        openingSe.ShouldSkipExpensePairGl().ShouldBeTrue();

        var regularSe = new StockEntry(Guid.NewGuid(), Guid.NewGuid(), StockEntryType.MaterialReceipt, DateTime.UtcNow)
        {
            IsOpening = false,
        };
        regularSe.ShouldSkipExpensePairGl().ShouldBeFalse();
        regularSe.ShouldSkipExpensePairGl(itemIsOpening: true).ShouldBeTrue();
    }

    [Fact]
    public void BomCreator_ValidateSemiFinishedGoodsAreUsed_RejectsUnusedIntermediateStageOutputs()
    {
        // Per ERPNext PR #71349: every non-final operation stage's semi-finished good must be consumed
        // by a later operation's material or stage input when produces_item_at_each_operation is enabled.
        var op1Id = Guid.NewGuid();
        var op2Id = Guid.NewGuid();
        var sfg1Id = Guid.NewGuid();
        var fgId = Guid.NewGuid();
        var stages = new[]
        {
            new BomCreatorOperationStage("Mixing", sfg1Id, "SFG-MIX"),
            new BomCreatorOperationStage("Packing", fgId, "FG-PACK"),
        };

        // Unused SFG-MIX -> throws
        var ex = Should.Throw<BusinessException>(() =>
            BomCreator.ValidateSemiFinishedGoodsAreUsed(
                producesItemAtEachOperation: true,
                operations: stages,
                materials: Array.Empty<(Guid, Guid?)>()));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("SFG-MIX");

        // Consumed as operation material -> passes
        Should.NotThrow(() =>
            BomCreator.ValidateSemiFinishedGoodsAreUsed(
                producesItemAtEachOperation: true,
                operations: stages,
                materials: new[] { (ItemId: sfg1Id, OperationId: (Guid?)op2Id) }));

        // Consumed as formula stage input -> passes
        Should.NotThrow(() =>
            BomCreator.ValidateSemiFinishedGoodsAreUsed(
                producesItemAtEachOperation: true,
                operations: stages,
                materials: new[] { (ItemId: Guid.NewGuid(), OperationId: (Guid?)op1Id) },
                stageInputItemIds: new[] { sfg1Id }));

        // Disabled flag -> skipped
        Should.NotThrow(() =>
            BomCreator.ValidateSemiFinishedGoodsAreUsed(
                producesItemAtEachOperation: false,
                operations: stages,
                materials: Array.Empty<(Guid, Guid?)>()));
    }

    [Fact]
    public void Appointment_RescheduleAndAutoAssign_UsePersistedAssignedAgents()
    {
        // Per ERPNext PR #70168: Desk saves omit _assign, so reschedule busy check and auto-assign
        // must evaluate persisted assigned agents instead of form payload.
        var agentA = Guid.NewGuid();
        var agentB = Guid.NewGuid();
        var busySet = new HashSet<Guid> { agentA };

        Appointment.ShouldReassignOnReschedule(true, new[] { agentA }, busySet).ShouldBeTrue();
        Appointment.ShouldReassignOnReschedule(false, new[] { agentA }, busySet).ShouldBeFalse();
        Appointment.ShouldReassignOnReschedule(true, new[] { agentB }, busySet).ShouldBeFalse();
        Appointment.ShouldReassignOnReschedule(true, Array.Empty<Guid>(), busySet).ShouldBeFalse();

        // Already assigned in DB -> do not auto-assign another agent
        Appointment.ResolveAutoAssignCandidate(new[] { agentA }, freeAgentUserId: agentB).ShouldBeNull();
        // No persisted agents -> auto-assign free agent
        Appointment.ResolveAutoAssignCandidate(Array.Empty<Guid>(), freeAgentUserId: agentB).ShouldBe(agentB);
    }
}
