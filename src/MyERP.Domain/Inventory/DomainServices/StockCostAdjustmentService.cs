using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Inventory.Entities;
using MyERP.Sales.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Inventory.DomainServices;

/// <summary>Value to add to (or, when negative, take off) one stock-in ledger entry.</summary>
public sealed record StockCostAdjustment(StockLedgerEntry Entry, decimal ValueChange);

/// <summary>How much the value moved by one ledger entry changed after a cost adjustment.</summary>
public sealed record StockValueChange(StockLedgerEntry Entry, decimal ValueChange);

/// <summary>
/// Changes what received stock cost after the fact and carries the difference through everything that
/// happened to that stock since. Maps to ERPNext's landed cost repost: the receipt's own ledger entry
/// gets the new rate, the warehouse is replayed from the receipt's date, and vouchers that moved the
/// stock on (transfers, manufacturing, customer returns) pass the difference to where it went.
/// </summary>
public class StockCostAdjustmentService : DomainService
{
    private const int RatePrecision = 6;
    private const int MaxReplays = 2000;

    private readonly IRepository<StockLedgerEntry, Guid> _ledgerRepository;
    private readonly StockValuationService _valuationService;
    private readonly BinService _binService;

    public StockCostAdjustmentService(
        IRepository<StockLedgerEntry, Guid> ledgerRepository,
        StockValuationService valuationService,
        BinService binService)
    {
        _ledgerRepository = ledgerRepository;
        _valuationService = valuationService;
        _binService = binService;
    }

    /// <summary>
    /// Applies the adjustments, replays every warehouse they reach, and brings Bin and the cost stored
    /// on delivery documents in line. Returns every ledger entry whose moved value changed; posting
    /// those changes to the General Ledger is the caller's job.
    /// </summary>
    public async Task<IReadOnlyList<StockValueChange>> ApplyAsync(IReadOnlyCollection<StockCostAdjustment> adjustments)
    {
        var run = new Run();
        foreach (var group in adjustments.Where(a => a.ValueChange != 0m).GroupBy(a => a.Entry.Id))
        {
            var entry = group.First().Entry;
            entry.ViaLandedCostVoucher = true;
            await AddCostAsync(run, entry, group.Sum(a => a.ValueChange) / entry.QuantityChange);
        }

        return await SettleAsync(run);
    }

    /// <summary>Takes value-only entries off the ledger and carries their absence through later movements.</summary>
    public async Task<IReadOnlyList<StockValueChange>> RetireEntriesAsync(IReadOnlyCollection<StockLedgerEntry> entries)
    {
        foreach (var entry in entries) entry.IsCancelled = true;
        await _ledgerRepository.UpdateManyAsync(entries, autoSave: true);

        var run = new Run();
        foreach (var entry in entries)
        {
            run.Enqueue(entry);
            run.Touched[(entry.ItemId, entry.WarehouseId)] = entry.TenantId;
        }

        return await SettleAsync(run);
    }

    private async Task<IReadOnlyList<StockValueChange>> SettleAsync(Run run)
    {
        var replays = 0;
        while (run.Pending.Count > 0)
        {
            if (++replays > MaxReplays)
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Stock revaluation did not settle. Check the ledger of the items on this voucher for circular transfers.");

            var ((itemId, warehouseId), fromDate) = run.Pending.OrderBy(p => p.Value).First();
            run.Pending.Remove((itemId, warehouseId));

            await RememberValuesAsync(run, itemId, warehouseId, fromDate);
            await _valuationService.RevaluateFromDateAsync(itemId, warehouseId, fromDate);
            await PassOnAsync(run, itemId, warehouseId);
        }

        foreach (var ((itemId, warehouseId), tenantId) in run.Touched)
        {
            await SyncBinAsync(itemId, warehouseId, tenantId);
        }

        var changes = run.Entries.Values
            .Select(e => new StockValueChange(e, Math.Round(e.StockValueDifference - run.Original[e.Id], 2)))
            .Where(c => c.ValueChange != 0m)
            .ToList();

        await UpdateDeliveryCostsAsync(changes);
        return changes;
    }

    private async Task SyncBinAsync(Guid itemId, Guid warehouseId, Guid? tenantId)
    {
        var balance = await _valuationService.GetCurrentBalanceAsync(itemId, warehouseId);
        await _binService.SetBalanceAsync(itemId, warehouseId, balance.Quantity, balance.Value, tenantId);
    }

    private async Task AddCostAsync(Run run, StockLedgerEntry entry, decimal ratePerUnit)
    {
        // Taken before the entry changes: the comparison at the end is against what was on the books.
        var from = run.Enqueue(entry);
        await RememberValuesAsync(run, entry.ItemId, entry.WarehouseId, from);

        var rate = Math.Max(0m, Math.Round(entry.ReceivedRate + Math.Round(ratePerUnit, RatePrecision), RatePrecision));
        entry.IncomingRate = rate;
        entry.ValuationRate = rate;
        // A rate of zero has to read as "cost nothing", not as "rate unknown, derive it".
        if (rate == 0m) entry.StockValueDifference = 0m;
        await _ledgerRepository.UpdateAsync(entry, autoSave: true);
    }

    private async Task RememberValuesAsync(Run run, Guid itemId, Guid warehouseId, DateTime fromDate)
    {
        var query = await _ledgerRepository.GetQueryableAsync();
        var entries = query
            .Where(e => e.ItemId == itemId && e.WarehouseId == warehouseId && !e.IsCancelled
                && (e.PostingDateTime >= fromDate || e.PostingDate >= fromDate))
            .OrderBy(e => e.PostingDateTime).ThenBy(e => e.CreationTime)
            .ToList();
        var balance = entries.Count == 0 || entries.All(e => run.Entries.ContainsKey(e.Id))
            ? 0m
            : query.Where(e => e.ItemId == itemId && e.WarehouseId == warehouseId && !e.IsCancelled
                    && e.PostingDateTime < fromDate && e.PostingDate < fromDate)
                .OrderByDescending(e => e.PostingDateTime).ThenByDescending(e => e.CreationTime)
                .Select(e => e.BalanceValue).FirstOrDefault();
        foreach (var entry in entries)
        {
            // Entries without a stored difference are either old or moved no value (free goods); the
            // running balance tells which.
            run.Remember(entry, entry.StockValueDifference != 0m ? entry.StockValueDifference : entry.BalanceValue - balance);
            balance = entry.BalanceValue;
            run.Touched[(itemId, warehouseId)] = entry.TenantId;
        }
    }

    /// <summary>
    /// Hands the changed cost of goods that left this warehouse to wherever the same voucher put them.
    /// </summary>
    private async Task PassOnAsync(Run run, Guid itemId, Guid warehouseId)
    {
        var outward = run.Entries.Values
            .Where(e => e.ItemId == itemId && e.WarehouseId == warehouseId && e.QuantityChange < 0m && e.VoucherId.HasValue)
            .Select(e => (Entry: e, Cost: run.PassedOn[e.Id] - e.StockValueDifference))
            .Where(x => x.Cost != 0m)
            .ToList();
        foreach (var (entry, _) in outward) run.PassedOn[entry.Id] = entry.StockValueDifference;

        foreach (var voucher in outward.GroupBy(x => (x.Entry.VoucherType, VoucherId: x.Entry.VoucherId!.Value)))
        {
            var query = await _ledgerRepository.GetQueryableAsync();
            var inward = query
                .Where(e => e.VoucherId == voucher.Key.VoucherId && e.VoucherType == voucher.Key.VoucherType
                    && e.QuantityChange > 0m && !e.IsCancelled)
                .ToList();
            var isStockEntry = voucher.Key.VoucherType == "StockEntry";

            foreach (var (left, cost) in voucher)
            {
                var arrivedLater = inward.Where(e => IsAfter(e, left)).ToList();

                // The other leg of a transfer row: the replay itself reads what left the source.
                var transferLegs = arrivedLater
                    .Where(e => isStockEntry && e.ItemId == itemId && left.VoucherDetailNo.HasValue
                        && e.VoucherDetailNo == left.VoucherDetailNo)
                    .ToList();
                if (transferLegs.Count > 0)
                {
                    foreach (var leg in transferLegs) run.Enqueue(leg);
                    continue;
                }

                // Same item back in under the same voucher: an internal transfer, or a cancelled delivery.
                var receivers = arrivedLater.Where(e => e.ItemId == itemId).ToList();
                if (receivers.Count > 0)
                {
                    if (left.VoucherDetailNo.HasValue && receivers.Any(e => e.VoucherDetailNo == left.VoucherDetailNo))
                        receivers = receivers.Where(e => e.VoucherDetailNo == left.VoucherDetailNo).ToList();
                    var qty = receivers.Sum(e => e.QuantityChange);
                    foreach (var receiver in receivers) await AddCostAsync(run, receiver, cost / qty);
                    continue;
                }

                await PassToProducedItemsAsync(run, left, cost, arrivedLater);
                await PassToCustomerReturnsAsync(run, left, cost);
            }
        }
    }

    /// <summary>Consumed material raises what the goods made from it cost, by their share of the value.</summary>
    private async Task PassToProducedItemsAsync(Run run, StockLedgerEntry consumed, decimal cost, List<StockLedgerEntry> arrived)
    {
        var produced = arrived.Where(e => e.LedgerValue > 0m).ToList();
        if (produced.Count == 0) return;

        if (consumed.VoucherType == "StockEntry")
        {
            var stockEntry = await LazyServiceProvider
                .LazyGetRequiredService<IRepository<StockEntry, Guid>>().FindAsync(consumed.VoucherId!.Value);
            if (stockEntry?.EntryType is not (StockEntryType.Manufacture or StockEntryType.Repack or StockEntryType.Disassemble))
                return;

            // Per ERPNext PR #73022: exclude manually-rated outputs AND own-cost secondary rows
            // (Manual / ValuationRate) so raw material cost reposts do not overwrite secondary row values.
            var fixedRows = stockEntry.Items
                .Where(i => i.SetBasicRateManually || StockEntryManager.IsCostedOutOfFinishedItem(i))
                .Select(i => i.Id)
                .ToHashSet();
            produced = produced.Where(e => !e.VoucherDetailNo.HasValue || !fixedRows.Contains(e.VoucherDetailNo.Value)).ToList();
        }
        else if (consumed.VoucherType != "SubcontractingReceipt")
        {
            return;
        }

        var total = produced.Sum(e => e.LedgerValue);
        if (total <= 0m) return;
        foreach (var (entry, share) in produced.Select(e => (e, e.LedgerValue / total)).ToList())
            await AddCostAsync(run, entry, cost * share / entry.QuantityChange);
    }

    /// <summary>A customer return comes back at what the original delivery cost.</summary>
    private async Task PassToCustomerReturnsAsync(Run run, StockLedgerEntry delivered, decimal cost)
    {
        var returnIds = delivered.VoucherType switch
        {
            "DeliveryNote" => (await Repository<DeliveryNote>().GetQueryableAsync())
                .Where(d => d.ReturnAgainstId == delivered.VoucherId && d.Status != DocumentStatus.Draft && d.Status != DocumentStatus.Cancelled)
                .Select(d => d.Id).ToList(),
            "SalesInvoice" => (await Repository<SalesInvoice>().GetQueryableAsync())
                .Where(i => i.ReturnAgainstId == delivered.VoucherId && i.Status != DocumentStatus.Draft && i.Status != DocumentStatus.Cancelled)
                .Select(i => i.Id).ToList(),
            _ => new List<Guid>(),
        };
        if (returnIds.Count == 0) return;

        var query = await _ledgerRepository.GetQueryableAsync();
        var sameVoucher = query
            .Where(e => e.VoucherId == delivered.VoucherId && e.VoucherType == delivered.VoucherType
                && e.ItemId == delivered.ItemId && e.QuantityChange < 0m && !e.IsCancelled)
            .Sum(e => e.QuantityChange);
        var returned = query
            .Where(e => e.VoucherId.HasValue && returnIds.Contains(e.VoucherId.Value) && e.VoucherType == delivered.VoucherType
                && e.ItemId == delivered.ItemId && e.QuantityChange > 0m && !e.IsCancelled)
            .ToList();
        // Returns do not say which of the delivery's entries they undo, so each carries the average.
        foreach (var entry in returned.Where(e => IsAfter(e, delivered)))
            await AddCostAsync(run, entry, cost / -sameVoucher);
    }

    /// <summary>
    /// Deliveries keep the cost they shipped at; a later return or cancellation brings the goods back
    /// at that rate, and gross profit reads it.
    /// </summary>
    private async Task UpdateDeliveryCostsAsync(IReadOnlyList<StockValueChange> changes)
    {
        foreach (var voucher in changes
            .Where(c => c.Entry.VoucherId.HasValue && c.Entry.VoucherType is "DeliveryNote" or "SalesInvoice")
            .GroupBy(c => (c.Entry.VoucherType, VoucherId: c.Entry.VoucherId!.Value)))
        {
            if (voucher.Key.VoucherType == "DeliveryNote")
            {
                var note = await Repository<DeliveryNote>().FindAsync(voucher.Key.VoucherId);
                if (note == null) continue;
                var shipped = ShippedCostByItem(voucher, note.IsReturn);
                foreach (var row in note.Items)
                {
                    var qty = note.Items.Where(i => i.ItemId == row.ItemId).Sum(i => Math.Abs(i.StockQty));
                    if (qty > 0m && shipped.TryGetValue(row.ItemId, out var cost))
                        row.ValuationRate = Math.Max(0m, row.ValuationRate + cost / qty);
                }

                note.StockCostTotal += note.IsReturn ? -shipped.Values.Sum() : shipped.Values.Sum();
                await Repository<DeliveryNote>().UpdateAsync(note);
            }
            else
            {
                var invoice = await Repository<SalesInvoice>().FindAsync(voucher.Key.VoucherId);
                if (invoice == null) continue;
                var shipped = ShippedCostByItem(voucher, invoice.IsReturn);
                foreach (var row in invoice.Items)
                {
                    var qty = invoice.Items.Where(i => i.ItemId == row.ItemId).Sum(i => Math.Abs(i.StockQty));
                    if (qty > 0m && shipped.TryGetValue(row.ItemId, out var cost))
                        row.ValuationRate = Math.Max(0m, row.ValuationRate + cost / qty);
                }

                await Repository<SalesInvoice>().UpdateAsync(invoice);
            }
        }
    }

    /// <summary>The document's own movement only; entries in the other direction undo it on cancellation.</summary>
    private static Dictionary<Guid, decimal> ShippedCostByItem(IEnumerable<StockValueChange> changes, bool isReturn) =>
        changes.Where(c => c.Entry.QuantityChange > 0m == isReturn)
            .GroupBy(c => c.Entry.ItemId)
            .ToDictionary(g => g.Key, g => g.Sum(c => isReturn ? c.ValueChange : -c.ValueChange));

    private IRepository<TEntity, Guid> Repository<TEntity>() where TEntity : class, Volo.Abp.Domain.Entities.IEntity<Guid> =>
        LazyServiceProvider.LazyGetRequiredService<IRepository<TEntity, Guid>>();

    private static bool IsAfter(StockLedgerEntry entry, StockLedgerEntry other) =>
        entry.PostingDateTime > other.PostingDateTime
        || (entry.PostingDateTime == other.PostingDateTime && entry.CreationTime >= other.CreationTime);

    private sealed class Run
    {
        public Dictionary<Guid, StockLedgerEntry> Entries { get; } = new();
        public Dictionary<Guid, decimal> Original { get; } = new();
        public Dictionary<Guid, decimal> PassedOn { get; } = new();
        public Dictionary<(Guid ItemId, Guid WarehouseId), DateTime> Pending { get; } = new();
        public Dictionary<(Guid ItemId, Guid WarehouseId), Guid?> Touched { get; } = new();

        public void Remember(StockLedgerEntry entry, decimal value)
        {
            Entries[entry.Id] = entry;
            if (Original.TryAdd(entry.Id, value)) PassedOn[entry.Id] = value;
        }

        /// <summary>Schedules a replay of the entry's warehouse and returns the date it starts from.</summary>
        public DateTime Enqueue(StockLedgerEntry entry)
        {
            var key = (entry.ItemId, entry.WarehouseId);
            var from = entry.PostingDate < entry.PostingDateTime ? entry.PostingDate : entry.PostingDateTime;
            if (!Pending.TryGetValue(key, out var queued) || from < queued) Pending[key] = from;
            return from;
        }
    }
}
