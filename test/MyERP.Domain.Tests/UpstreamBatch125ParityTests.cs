using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Core.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing;
using MyERP.Manufacturing.DomainServices;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests for Batch 125:
/// 1. ERPNext PR #70747 (ca018b2182): RepostItemValuation clears prefetched SLE batch after
///    checkpoint commit, skips cancelled/deleted entries, recovers renamed SLEs, throws on
///    ambiguous key ties, and avoids double-reposting renamed entries already in distinct_sles.
/// 2. ERPNext PR #70788 (e72f5a98d1): MRP parent Work Order ordered alongside its sub-assembly
///    uses single-level BOM (requires the sub-assembly), while another parent row without an
///    ordered sub-assembly explodes the sub-assembly BOM to its raw materials.
/// 3. ERPNext PR #70566 (5db69da82b): Production Plan sub-assemblies fetched before save link
///    via temporary row key so material request planning skips requested sub-assemblies and
///    rebinds to persisted ProductionPlanItem.Id after save.
/// </summary>
public class UpstreamBatch125ParityTests
{
    // ── 1. RepostItemValuation checkpoint prefetch & renamed SLE recovery (PR #70747) ─────────

    [Fact]
    public void RepostCheckpoint_ShouldClearPrefetchedBatchOutsideTests_PR70747()
    {
        RepostItemValuation.ShouldClearPrefetchedBatchAfterCheckpoint(isTestEnvironment: false).ShouldBeTrue();
        RepostItemValuation.ShouldClearPrefetchedBatchAfterCheckpoint(isTestEnvironment: true).ShouldBeFalse();
    }

    [Fact]
    public void ResolveSleToRepost_PopsFromPrefetchThenRecoversRenamedSleAndDeduplicates_PR70747()
    {
        var itemId = Guid.NewGuid();
        var whId = Guid.NewGuid();
        var posting = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        var creation = new DateTime(2026, 12, 1, 9, 0, 1, DateTimeKind.Utc);

        var queued1 = new RepostSleCandidate(Guid.NewGuid(), itemId, whId, posting, creation, false);
        var prefetched = new Dictionary<Guid, RepostSleCandidate> { [queued1.Id] = queued1 };
        var distinctIds = new HashSet<Guid> { queued1.Id };

        // Hit in prefetched batch pops entry without querying natural key
        var resolvedPrefetch = RepostItemValuation.ResolveSleToRepost(
            queued1, prefetched, distinctIds, _ => throw new InvalidOperationException("Should not query DB"));
        resolvedPrefetch.ShouldBe(queued1);
        prefetched.ShouldBeEmpty();

        // After checkpoint clears prefetch, a renamed active SLE is recovered by natural key
        var renamedId = Guid.NewGuid();
        var renamedSle = queued1 with { Id = renamedId };
        var resolvedRenamed = RepostItemValuation.ResolveSleToRepost(
            queued1, prefetched, distinctIds, _ => new[] { renamedSle });
        resolvedRenamed.ShouldBe(renamedSle);

        // If renamed ID is already queued in distinct_sles, skip so it is not reposted twice
        var alreadyQueuedIds = new HashSet<Guid> { queued1.Id, renamedId };
        var skippedDuplicate = RepostItemValuation.ResolveSleToRepost(
            queued1, prefetched, alreadyQueuedIds, _ => new[] { renamedSle });
        skippedDuplicate.ShouldBeNull();

        // Cancelled original row (same ID exists with IsCancelled=true or no active rows) -> skip
        var cancelledRow = queued1 with { IsCancelled = true };
        RepostItemValuation.ResolveSleToRepost(
            queued1, prefetched, distinctIds, _ => new[] { cancelledRow }).ShouldBeNull();

        // Ambiguous tie (multiple rows share same item, warehouse, posting datetime, creation) -> throw
        var tie1 = queued1 with { Id = Guid.NewGuid() };
        var tie2 = queued1 with { Id = Guid.NewGuid() };
        var ex = Should.Throw<BusinessException>(() =>
            RepostItemValuation.ResolveSleToRepost(queued1, prefetched, distinctIds, _ => new[] { tie1, tie2 }));
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Cannot repost renamed Stock Ledger Entry");
    }

    // ── 2. MRP parent Work Order single-level BOM when sub-assembly ordered (PR #70788) ───────

    [Fact]
    public async Task CreateOrdersAsync_OnlyParentOrderedWithSubAssemblySkipsSubAssemblyMaterials_PR70788()
    {
        var companyId = Guid.NewGuid();
        var whId = Guid.NewGuid();
        var parentItemId = Guid.NewGuid();
        var subAssemblyItemId = Guid.NewGuid();
        var rawMaterialItemId = Guid.NewGuid();

        var parentBomId = Guid.NewGuid();
        var subBomId = Guid.NewGuid();

        var subBom = new BillOfMaterials(subBomId, companyId, "BOM-SUB-001", subAssemblyItemId)
        {
            Quantity = 1m,
            IsActive = true,
            IsDefault = true
        };
        subBom.Items.Add(new BomItem(Guid.NewGuid(), subBomId, rawMaterialItemId, "Raw Steel", 3m, 10m));

        var parentBom = new BillOfMaterials(parentBomId, companyId, "BOM-PAR-001", parentItemId)
        {
            Quantity = 1m,
            IsActive = true,
            IsDefault = true
        };
        parentBom.Items.Add(new BomItem(Guid.NewGuid(), parentBomId, subAssemblyItemId, "Sub Frame", 2m, 50m)
        {
            SubBomId = subBomId
        });

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetListAsync(Arg.Any<Expression<Func<Item, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new List<Item>());
        itemRepo.FindAsync(Arg.Any<Guid>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns((Item?)null);

        var bomRepo = Substitute.For<IRepository<BillOfMaterials, Guid>>();
        bomRepo.WithDetailsAsync(Arg.Any<Expression<Func<BillOfMaterials, object>>[]>())
            .Returns(new List<BillOfMaterials> { parentBom, subBom }.AsQueryable());

        var insertedWorkOrders = new List<WorkOrder>();
        var woRepo = Substitute.For<IRepository<WorkOrder, Guid>>();
        woRepo.InsertAsync(Arg.Any<WorkOrder>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var wo = ci.Arg<WorkOrder>();
                insertedWorkOrders.Add(wo);
                return Task.FromResult(wo);
            });

        var numGen = Substitute.For<IDocumentNumberGenerator>();
        var seq = 0;
        numGen.GenerateAsync("WO", companyId).Returns(_ => Task.FromResult($"WO-00{++seq}"));

        var service = new MaterialRequirementsPlanningAppService(
            itemRepo,
            bomRepo,
            Substitute.For<IRepository<MasterProductionSchedule, Guid>>(),
            Substitute.For<IRepository<SalesOrder, Guid>>(),
            woRepo,
            Substitute.For<IRepository<PurchaseOrder, Guid>>(),
            Substitute.For<IRepository<Bin, Guid>>(),
            numGen,
            null!);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        var currentTenant = Substitute.For<ICurrentTenant>();
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(currentTenant);
        service.LazyServiceProvider = lazy;

        var delivery = new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);
        var result = await service.CreateOrdersAsync(new CreateOrdersFromMrpInput
        {
            CompanyId = companyId,
            WarehouseId = whId,
            SelectedRows = new List<MrpOrderRowInputDto>
            {
                // First parent row: its sub-assembly IS ordered below -> single-level BOM (requires Sub Frame)
                new()
                {
                    RowId = "mps-row-1",
                    ItemId = parentItemId,
                    ItemCode = "PARENT",
                    TypeOfMaterial = "Manufacture",
                    BomId = parentBomId,
                    Quantity = 5m,
                    DeliveryDate = delivery
                },
                // Sub-assembly ordered for mps-row-1
                new()
                {
                    RowId = "mps-row-1/sub-1",
                    ParentRowId = "mps-row-1",
                    ItemId = subAssemblyItemId,
                    ItemCode = "SUB",
                    TypeOfMaterial = "Manufacture",
                    BomId = subBomId,
                    Quantity = 10m,
                    DeliveryDate = delivery
                },
                // Second parent row on same date: its sub-assembly is NOT ordered -> multi-level BOM (requires Raw Steel)
                new()
                {
                    RowId = "mps-row-2",
                    ItemId = parentItemId,
                    ItemCode = "PARENT",
                    TypeOfMaterial = "Manufacture",
                    BomId = parentBomId,
                    Quantity = 4m,
                    DeliveryDate = delivery
                }
            }
        });

        result.WorkOrdersCount.ShouldBe(3);
        var parentWos = insertedWorkOrders.Where(w => w.ItemId == parentItemId).ToList();
        parentWos.Count.ShouldBe(2);

        // First parent WO requires sub-assembly directly (5 * 2 = 10), skipping raw steel
        parentWos[0].RequiredItems.Select(i => (i.ItemId, i.RequiredQuantity))
            .ShouldBe(new[] { (subAssemblyItemId, 10m) });

        // Second parent WO explodes sub-assembly BOM into raw steel (4 * 2 * 3 = 24)
        parentWos[1].RequiredItems.Select(i => (i.ItemId, i.RequiredQuantity))
            .ShouldBe(new[] { (rawMaterialItemId, 24m) });
    }

    // ── 3. Production Plan unsaved row temporary-key sub-assembly linking (PR #70566) ─────────

    [Fact]
    public void ProductionPlanSubAssemblies_UnsavedRowLinksViaTemporaryKeyAndRebindsAfterSave_PR70566()
    {
        var boardId = Guid.NewGuid();
        var boardBomId = Guid.NewGuid();
        var wireId = Guid.NewGuid();

        // Unsaved plan item gets a 10-char temporary key
        var tempKey = ProductionPlanMaterialPlanningService.EnsureProductionPlanRowLinkKey(null, null);
        tempKey.Length.ShouldBe(10);
        ProductionPlanMaterialPlanningService.EnsureProductionPlanRowLinkKey(null, tempKey).ShouldBe(tempKey);

        // Sub-assembly marked as Material Request links to the unsaved plan row via tempKey
        var (requestedByKey, plannedByKey) = ProductionPlanMaterialPlanningService.ClassifySubAssembliesByPlanRowKey(new[]
        {
            ((string?)tempKey, boardId, (Guid?)boardBomId, SubAssemblyType.MaterialRequest)
        });

        requestedByKey.ContainsKey(tempKey).ShouldBeTrue();
        plannedByKey.ContainsKey(tempKey).ShouldBeFalse();

        // Evaluating parent BOM subitems using the unsaved row's key skips the requested sub-assembly
        // instead of exploding it down to wire
        var rowKey = ProductionPlanMaterialPlanningService.ResolveProductionPlanRowLinkKey(null, tempKey)!;
        var evaluated = ProductionPlanMaterialPlanningService.EvaluateProductionPlanBomSubitemGroups(
            includeExplodedItems: true,
            includeSubcontractedItems: false,
            bomLines: new[]
            {
                (1, boardId, false, false, false, 1m, "Board", (Guid?)null, (Guid?)boardBomId, (Guid?)boardBomId),
                (2, wireId, false, false, false, 4m, "Wire", (Guid?)null, (Guid?)null, (Guid?)null)
            },
            plannedParentQty: 2m,
            requestedSubAssemblies: requestedByKey.GetValueOrDefault(rowKey),
            plannedSubAssemblies: plannedByKey.GetValueOrDefault(rowKey));

        evaluated.Select(e => e.ItemId).ShouldBe(new[] { wireId });

        // Once the plan is saved and the plan item receives a persisted Guid, rebind resolves to it
        var persistedPlanItemId = Guid.NewGuid();
        var reboundId = ProductionPlanMaterialPlanningService.ResolvePersistedPlanItemIdAfterSave(
            existingPersistedId: null,
            linkKey: tempKey,
            temporaryNameToPersistedId: new Dictionary<string, Guid> { [tempKey] = persistedPlanItemId });

        reboundId.ShouldBe(persistedPlanItemId);
    }
}
