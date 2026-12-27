using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Inventory.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Inventory.DomainServices;

/// <summary>
/// Manages 2-step inter-warehouse transfers via transit warehouse.
/// Per ERPNext pattern: Source → Transit (SendToWarehouse) → Destination (ReceiveAtWarehouse).
/// 
/// This ensures:
/// 1. Stock is properly tracked during transit (not double-counted)
/// 2. Cancel of the first leg reverses transit stock
/// 3. Second leg can only be created from a posted first leg
/// 4. Second leg references the first via OutgoingStockEntryId
/// 
/// Per gotcha #23: Stock Entry transit cancel cascade.
/// Per gotcha #239: SE on_submit releases WO reservation BEFORE SLE creation.
/// Per DO-NOT: "Allow same-warehouse Material Transfer when all inventory dimensions are identical"
/// </summary>
public class TransitTransferService : DomainService
{
    private readonly IRepository<Company, Guid> _companyRepository;
    private readonly IRepository<Warehouse, Guid> _warehouseRepository;
    private readonly IRepository<StockEntry, Guid> _stockEntryRepository;

    public TransitTransferService(
        IRepository<Company, Guid> companyRepository,
        IRepository<Warehouse, Guid> warehouseRepository,
        IRepository<StockEntry, Guid> stockEntryRepository)
    {
        _companyRepository = companyRepository;
        _warehouseRepository = warehouseRepository;
        _stockEntryRepository = stockEntryRepository;
    }

    /// <summary>
    /// Creates the first leg of a transit transfer: Source Warehouse → Transit Warehouse.
    /// Entry type = SendToWarehouse.
    /// The transit warehouse is resolved from Company.DefaultInTransitWarehouseId.
    /// </summary>
    public async Task<StockEntry> CreateSendToWarehouseAsync(
        Guid companyId,
        Guid sourceWarehouseId,
        Guid finalDestinationWarehouseId,
        TransitTransferItem[] items,
        DateTime postingDate,
        string? notes = null,
        Guid? tenantId = null)
    {
        // Resolve transit warehouse from company
        var company = await _companyRepository.GetAsync(companyId);
        var transitWarehouseId = await ResolveTransitWarehouseAsync(companyId);

        if (transitWarehouseId == Guid.Empty)
        {
            throw new BusinessException("MyERP:05037")
                .WithData("companyName", company.Name);
        }

        // Validate source ≠ destination
        if (sourceWarehouseId == finalDestinationWarehouseId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.SameWarehouseTransfer);
        }

        // Create SendToWarehouse stock entry (leg 1: source → transit)
        var entry = new StockEntry(
            Guid.NewGuid(), companyId, StockEntryType.SendToWarehouse, postingDate, tenantId);

        entry.Notes = notes ?? $"Transit transfer to {finalDestinationWarehouseId}";

        foreach (var item in items)
        {
            entry.AddItem(
                itemId: item.ItemId,
                quantity: item.Quantity,
                sourceWarehouseId: sourceWarehouseId,
                targetWarehouseId: transitWarehouseId,
                valuationRate: item.ValuationRate);
        }

        return entry;
    }

    /// <summary>
    /// Creates the second leg of a transit transfer: Transit Warehouse → Destination Warehouse.
    /// Entry type = ReceiveAtWarehouse.
    /// Must reference the outgoing (first-leg) stock entry.
    /// Per ERPNext: second leg can only be created from a posted first leg.
    /// </summary>
    public async Task<StockEntry> CreateReceiveAtWarehouseAsync(
        Guid outgoingStockEntryId,
        Guid destinationWarehouseId,
        DateTime postingDate,
        string? notes = null)
    {
        // Load and validate the outgoing entry
        var outgoing = await _stockEntryRepository.GetAsync(outgoingStockEntryId);

        if (outgoing.EntryType != StockEntryType.SendToWarehouse)
        {
            throw new BusinessException("MyERP:05038")
                .WithData("entryType", outgoing.EntryType.ToString());
        }

        if (outgoing.Status != DocumentStatus.Posted)
        {
            throw new BusinessException("MyERP:05039")
                .WithData("status", outgoing.Status.ToString());
        }

        // Resolve transit warehouse (the target of the outgoing entry)
        var transitWarehouseId = outgoing.Items.FirstOrDefault()?.TargetWarehouseId
            ?? throw new BusinessException("MyERP:05037");

        // Validate destination ≠ transit
        if (destinationWarehouseId == transitWarehouseId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.SameWarehouseTransfer);
        }

        // Create ReceiveAtWarehouse stock entry (leg 2: transit → destination)
        var entry = new StockEntry(
            Guid.NewGuid(), outgoing.CompanyId, StockEntryType.ReceiveAtWarehouse,
            postingDate, outgoing.TenantId);

        entry.Notes = notes ?? $"Received from transit (ref: {outgoing.EntryNumber})";

        // Per ERPNext PR #69814: deduct quantities/batches already received in earlier posted End Transit entries
        var query = await _stockEntryRepository.GetQueryableAsync();
        var earlierReceived = query
            .Where(e => e.ReferenceType == "StockEntry"
                && e.ReferenceId == outgoingStockEntryId
                && e.EntryType == StockEntryType.ReceiveAtWarehouse
                && e.Status == DocumentStatus.Posted)
            .ToList();

        var receivedByDetailId = new Dictionary<Guid, decimal>();
        var receivedByItemAndBatch = new Dictionary<(Guid ItemId, Guid? BatchId), decimal>();
        foreach (var prev in earlierReceived)
        {
            foreach (var prevItem in prev.Items)
            {
                if (prevItem.SourceStockEntryDetailId.HasValue)
                {
                    var detailId = prevItem.SourceStockEntryDetailId.Value;
                    receivedByDetailId[detailId] = receivedByDetailId.GetValueOrDefault(detailId, 0m) + prevItem.StockQty;
                }
                else
                {
                    var key = (prevItem.ItemId, prevItem.BatchId);
                    receivedByItemAndBatch[key] = receivedByItemAndBatch.GetValueOrDefault(key, 0m) + prevItem.StockQty;
                }
            }
        }

        // Copy only remaining items still in transit, preserving BatchId and SourceStockEntryDetailId.
        // Counted in stock UOM: a receipt may use another UOM than the row it receives.
        foreach (var item in outgoing.Items)
        {
            var alreadyReceived = receivedByDetailId.GetValueOrDefault(item.Id, 0m);
            var key = (item.ItemId, item.BatchId);
            if (alreadyReceived < item.StockQty && receivedByItemAndBatch.TryGetValue(key, out var unlinkedReceived) && unlinkedReceived > 0m)
            {
                var deduct = Math.Min(item.StockQty - alreadyReceived, unlinkedReceived);
                alreadyReceived += deduct;
                receivedByItemAndBatch[key] = unlinkedReceived - deduct;
            }

            var remainingStockQty = item.StockQty - alreadyReceived;
            if (remainingStockQty <= 0m)
                continue;

            // Keep the UOM of the row unless what is left does not fit in it, e.g. 1 Unit of a Box of 12
            var factor = item.ConversionFactor > 0m ? item.ConversionFactor : 1m;
            var remainingQty = alreadyReceived == 0m ? item.Quantity : Math.Round(remainingStockQty / factor, 4);
            var keepsUom = Math.Round(remainingQty * factor, 4) == remainingStockQty;

            var added = entry.AddItem(
                itemId: item.ItemId,
                quantity: keepsUom ? remainingQty : remainingStockQty,
                sourceWarehouseId: transitWarehouseId,
                targetWarehouseId: destinationWarehouseId,
                valuationRate: item.ValuationRate,
                batchId: item.BatchId,
                conversionFactor: keepsUom ? factor : 1m,
                stockUom: item.StockUom);
            added.Uom = keepsUom ? item.Uom : item.StockUom;
            added.SourceStockEntryDetailId = item.Id;
        }

        if (entry.Items.Count == 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("outgoingStockEntryId", outgoingStockEntryId)
                .WithData("detail", $"All items from transit transfer {outgoing.EntryNumber ?? outgoing.Id.ToString()} have already been received.");
        }

        // Link back to the outgoing entry for audit trail
        entry.ReferenceType = "StockEntry";
        entry.ReferenceId = outgoingStockEntryId;

        return entry;
    }

    /// <summary>
    /// Validates that a SendToWarehouse entry can be cancelled.
    /// Per gotcha #23: transit cancel requires checking if a ReceiveAtWarehouse entry exists.
    /// If a second leg exists and is Posted, the first leg cannot be cancelled (must cancel second first).
    /// </summary>
    public async Task ValidateTransitCancelAsync(Guid stockEntryId)
    {
        var query = await _stockEntryRepository.GetQueryableAsync();
        var receivingEntry = query.FirstOrDefault(e =>
            e.ReferenceType == "StockEntry"
            && e.ReferenceId == stockEntryId
            && e.EntryType == StockEntryType.ReceiveAtWarehouse
            && e.Status != DocumentStatus.Cancelled);

        if (receivingEntry != null)
        {
            throw new BusinessException("MyERP:05040")
                .WithData("receivingEntryNumber", receivingEntry.EntryNumber ?? receivingEntry.Id.ToString());
        }
    }

    /// <summary>
    /// Gets pending transit transfers (sent but not yet received) for a company.
    /// Useful for dashboard/alerts — shows stock "in transit" that needs action.
    /// </summary>
    public async Task<PendingTransitTransfer[]> GetPendingTransfersAsync(Guid companyId)
    {
        var query = await _stockEntryRepository.GetQueryableAsync();

        // Find all posted SendToWarehouse entries
        var sentEntries = query
            .Where(e => e.CompanyId == companyId
                && e.EntryType == StockEntryType.SendToWarehouse
                && e.Status == DocumentStatus.Posted)
            .ToList();

        if (!sentEntries.Any()) return Array.Empty<PendingTransitTransfer>();

        // Find received entries and sum received quantities per reference
        var sentIds = sentEntries.Select(e => e.Id).ToList();
        var receivedEntries = query
            .Where(e => e.ReferenceType == "StockEntry"
                && sentIds.Contains(e.ReferenceId!.Value)
                && e.EntryType == StockEntryType.ReceiveAtWarehouse
                && e.Status == DocumentStatus.Posted)
            .ToList();

        var receivedQtyMap = receivedEntries
            .GroupBy(e => e.ReferenceId!.Value)
            .ToDictionary(g => g.Key, g => g.Sum(e => e.Items.Sum(i => i.StockQty)));

        // Return transfers not yet fully completed (per_transferred < 100% per ERPNext commit 97db9da10e)
        return sentEntries
            .Where(e =>
            {
                var totalSent = e.Items.Sum(i => i.StockQty);
                var totalReceived = receivedQtyMap.GetValueOrDefault(e.Id, 0m);
                return totalReceived < totalSent;
            })
            .Select(e =>
            {
                var remainingQty = e.Items.Sum(i => i.StockQty) - receivedQtyMap.GetValueOrDefault(e.Id, 0m);
                return new PendingTransitTransfer(
                    e.Id,
                    e.EntryNumber ?? e.Id.ToString(),
                    e.PostingDate,
                    e.Items.FirstOrDefault()?.SourceWarehouseId ?? Guid.Empty,
                    remainingQty,
                    e.Items.Count);
            })
            .ToArray();
    }

    /// <summary>
    /// Resolves the transit warehouse for a company.
    /// Per ERPNext: Company has default_in_transit_warehouse (seeded as "Goods In Transit").
    /// Fallback: searches for warehouse with WarehouseType == Transit.
    /// </summary>
    private async Task<Guid> ResolveTransitWarehouseAsync(Guid companyId)
    {
        var query = await _warehouseRepository.GetQueryableAsync();

        // First: look for a warehouse named "Goods In Transit" for this company
        var transit = query.FirstOrDefault(w =>
            w.CompanyId == companyId
            && w.Name.Contains("In Transit")
            && !w.IsGroup);

        if (transit != null) return transit.Id;

        // Fallback: any non-group warehouse containing "transit" in name
        transit = query.FirstOrDefault(w =>
            w.CompanyId == companyId
            && w.Name.ToLower().Contains("transit")
            && !w.IsGroup);

        return transit?.Id ?? Guid.Empty;
    }
}

/// <summary>Input for transit transfer item creation.</summary>
public record TransitTransferItem(Guid ItemId, decimal Quantity, decimal? ValuationRate = null);

/// <summary>Result record for pending transit transfers dashboard.</summary>
public record PendingTransitTransfer(
    Guid StockEntryId,
    string EntryNumber,
    DateTime PostingDate,
    Guid SourceWarehouseId,
    decimal TotalQuantity,
    int ItemCount);
