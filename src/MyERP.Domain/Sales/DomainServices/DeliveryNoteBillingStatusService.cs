using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Sales.Entities;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Sales.DomainServices;

/// <summary>
/// Computes and synchronizes settled return quantities on Return Delivery Notes
/// per ERPNext PR #60607 (erpnext/stock/doctype/delivery_note/services/billing_status.py).
///
/// When a Delivery Note return is deducted on the original Delivery Note's invoice (or the entire
/// unbilled Delivery Note is returned), no separate Credit Note is due — those return rows are
/// marked settled so the Return Delivery Note moves to Completed (100% PerBilled).
/// Over-billing directly against a linked Sales Order reduces settleable return qty, shared
/// chronologically across sibling Delivery Notes.
/// </summary>
public class DeliveryNoteBillingStatusService : DomainService
{
    private readonly IRepository<DeliveryNote, Guid> _dnRepository;
    private readonly IRepository<SalesInvoice, Guid> _siRepository;

    public DeliveryNoteBillingStatusService(
        IRepository<DeliveryNote, Guid> dnRepository,
        IRepository<SalesInvoice, Guid> siRepository)
    {
        _dnRepository = dnRepository;
        _siRepository = siRepository;
    }

    private static bool IsSubmittedOrPosted(DocumentStatus status) =>
        status is DocumentStatus.Submitted or DocumentStatus.Posted;

    /// <summary>
    /// Computes settled return quantities across one or more sibling original Delivery Notes in a single
    /// database pass per ERPNext PR #71904 (<c>billing_status.py: get_settled_return_qty</c>),
    /// avoiding repeated Delivery Note and Sales Invoice reloads across sibling deliveries.
    /// </summary>
    public async Task<Dictionary<Guid, decimal>> GetSettledReturnQtyBatchAsync(IEnumerable<Guid> originalDeliveryNoteIds)
    {
        var origIdSet = originalDeliveryNoteIds?
            .Where(id => id != Guid.Empty)
            .ToHashSet() ?? new HashSet<Guid>();
        if (origIdSet.Count == 0)
        {
            return new Dictionary<Guid, decimal>();
        }

        var dnQuery = (await _dnRepository.WithDetailsAsync()).ToList();
        var originalDns = dnQuery
            .Where(d => origIdSet.Contains(d.Id) && !d.IsReturn && IsSubmittedOrPosted(d.Status))
            .ToList();
        if (originalDns.Count == 0)
        {
            return new Dictionary<Guid, decimal>();
        }

        var validOrigIds = originalDns.Select(d => d.Id).ToHashSet();
        var returnDnsByOrigId = dnQuery
            .Where(d => d.IsReturn
                && d.ReturnAgainstId.HasValue
                && validOrigIds.Contains(d.ReturnAgainstId.Value)
                && IsSubmittedOrPosted(d.Status))
            .GroupBy(d => d.ReturnAgainstId!.Value)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(d => d.PostingDate).ThenBy(d => d.CreationTime).ThenBy(d => d.Id).ToList());

        if (returnDnsByOrigId.Count == 0)
        {
            return new Dictionary<Guid, decimal>();
        }

        var siQuery = (await _siRepository.WithDetailsAsync()).ToList();
        var allSoItemIds = originalDns
            .SelectMany(d => d.Items)
            .Where(i => i.SalesOrderItemId.HasValue)
            .Select(i => i.SalesOrderItemId!.Value)
            .ToHashSet();

        var overbilledByOrigItemId = ComputeOverbilledQtyOfDeliveryRows(allSoItemIds, dnQuery, siQuery);
        var settledByReturnItemId = new Dictionary<Guid, decimal>();

        foreach (var originalDn in originalDns)
        {
            if (!returnDnsByOrigId.TryGetValue(originalDn.Id, out var returnDns) || returnDns.Count == 0)
            {
                continue;
            }

            ComputeSettledForOriginalDeliveryNote(originalDn, returnDns, overbilledByOrigItemId, settledByReturnItemId);
        }

        return settledByReturnItemId;
    }

    /// <summary>
    /// Computes the settled return quantity (in each return row's transaction UOM)
    /// for all submitted Return Delivery Notes referencing <paramref name="originalDeliveryNoteId"/>.
    /// </summary>
    public Task<Dictionary<Guid, decimal>> GetSettledReturnQtyAsync(Guid originalDeliveryNoteId)
    {
        return GetSettledReturnQtyBatchAsync(new[] { originalDeliveryNoteId });
    }

    private static void ComputeSettledForOriginalDeliveryNote(
        DeliveryNote originalDn,
        List<DeliveryNote> returnDns,
        Dictionary<Guid, decimal> overbilledByOrigItemId,
        Dictionary<Guid, decimal> settledByReturnItemId)
    {
        var origById = originalDn.Items.ToDictionary(i => i.Id);
        var mappedReturnRows = new List<(DeliveryNoteItem ReturnItem, DeliveryNoteItem OrigItem, decimal ToOrigFactor, decimal OrigQty)>();
        var totalReturnedByOrigId = new Dictionary<Guid, decimal>();

        foreach (var retDn in returnDns)
        {
            foreach (var retItem in retDn.Items)
            {
                var origItem = MatchOriginalItem(originalDn, retItem, origById);
                if (origItem == null)
                {
                    continue;
                }

                var retFactor = retItem.ConversionFactor > 0 ? retItem.ConversionFactor : 1m;
                var origFactor = origItem.ConversionFactor > 0 ? origItem.ConversionFactor : 1m;
                var toOrigFactor = retFactor / origFactor;
                var qtyInOrigUom = Math.Abs(retItem.Quantity) * toOrigFactor;

                mappedReturnRows.Add((retItem, origItem, toOrigFactor, qtyInOrigUom));
                totalReturnedByOrigId[origItem.Id] = totalReturnedByOrigId.GetValueOrDefault(origItem.Id, 0m) + qtyInOrigUom;
            }
        }

        if (mappedReturnRows.Count == 0)
        {
            return;
        }

        var remainingSettleableByOrigId = new Dictionary<Guid, decimal>();
        foreach (var (origId, rawReturned) in totalReturnedByOrigId)
        {
            var origItem = origById[origId];
            var returned = Math.Round(rawReturned, 4, MidpointRounding.AwayFromZero);
            var netInvoiced = Math.Round(Math.Abs(origItem.BilledQty), 4, MidpointRounding.AwayFromZero);
            var uninvoiced = Math.Round(Math.Abs(origItem.Quantity) - netInvoiced, 4, MidpointRounding.AwayFromZero);

            // Until net qty is fully invoiced, subsequent invoices still deduct the returns.
            var fullyInvoiced = returned >= uninvoiced;
            var settleable = fullyInvoiced ? Math.Max(Math.Min(returned, uninvoiced), 0m) : 0m;
            var overbilled = overbilledByOrigItemId.GetValueOrDefault(origId, 0m);
            remainingSettleableByOrigId[origId] = Math.Max(Math.Round(settleable - overbilled, 4, MidpointRounding.AwayFromZero), 0m);
        }

        foreach (var (retItem, origItem, toOrigFactor, qtyInOrigUom) in mappedReturnRows)
        {
            var available = remainingSettleableByOrigId.GetValueOrDefault(origItem.Id, 0m);
            var settledInOrig = Math.Min(qtyInOrigUom, available);
            remainingSettleableByOrigId[origItem.Id] = Math.Max(0m, available - settledInOrig);
            var settledInReturnUom = toOrigFactor > 0
                ? Math.Round(settledInOrig / toOrigFactor, 4, MidpointRounding.AwayFromZero)
                : 0m;
            settledByReturnItemId[retItem.Id] = settledInReturnUom;
        }
    }

    /// <summary>
    /// Recalculates and persists <see cref="DeliveryNoteItem.SettledQty"/> on all submitted Return
    /// Delivery Notes referencing <paramref name="originalDeliveryNoteId"/>.
    /// </summary>
    public async Task RecalculateSettledReturnsAsync(Guid originalDeliveryNoteId)
    {
        var settledMap = await GetSettledReturnQtyAsync(originalDeliveryNoteId);
        var returnDns = (await _dnRepository.WithDetailsAsync())
            .Where(d => d.IsReturn
                && d.ReturnAgainstId == originalDeliveryNoteId
                && (d.Status == DocumentStatus.Submitted || d.Status == DocumentStatus.Posted))
            .ToList();

        foreach (var retDn in returnDns)
        {
            var changed = false;
            foreach (var item in retDn.Items)
            {
                var targetSettled = settledMap.GetValueOrDefault(item.Id, 0m);
                if (item.SettledQty != targetSettled)
                {
                    item.SettledQty = targetSettled;
                    changed = true;
                }
            }

            if (changed)
            {
                retDn.UpdateBillingStatus();
                await _dnRepository.UpdateAsync(retDn, autoSave: true);
            }
        }
    }

    /// <summary>
    /// Re-evaluates settled return status for all Delivery Notes whose rows reference any of
    /// <paramref name="salesOrderItemIds"/> in a single batched settlement pass per ERPNext PR #71904.
    /// </summary>
    public async Task RecalculateSettledReturnsForSalesOrderItemsAsync(IEnumerable<Guid> salesOrderItemIds)
    {
        var soItemIdSet = salesOrderItemIds.Where(id => id != Guid.Empty).ToHashSet();
        if (soItemIdSet.Count == 0)
        {
            return;
        }

        var allDns = (await _dnRepository.WithDetailsAsync()).ToList();
        var affectedOrigDnIds = allDns
            .Where(d => !d.IsReturn
                && IsSubmittedOrPosted(d.Status)
                && d.Items.Any(i => i.SalesOrderItemId.HasValue && soItemIdSet.Contains(i.SalesOrderItemId.Value)))
            .Select(d => d.Id)
            .Distinct()
            .ToHashSet();

        if (affectedOrigDnIds.Count == 0)
        {
            return;
        }

        var settledMap = await GetSettledReturnQtyBatchAsync(affectedOrigDnIds);
        var returnDns = allDns
            .Where(d => d.IsReturn
                && d.ReturnAgainstId.HasValue
                && affectedOrigDnIds.Contains(d.ReturnAgainstId.Value)
                && IsSubmittedOrPosted(d.Status))
            .ToList();

        foreach (var retDn in returnDns)
        {
            var changed = false;
            foreach (var item in retDn.Items)
            {
                var targetSettled = settledMap.GetValueOrDefault(item.Id, 0m);
                if (item.SettledQty != targetSettled)
                {
                    item.SettledQty = targetSettled;
                    changed = true;
                }
            }

            if (changed)
            {
                retDn.UpdateBillingStatus();
                await _dnRepository.UpdateAsync(retDn, autoSave: true);
            }
        }
    }

    private static DeliveryNoteItem? MatchOriginalItem(
        DeliveryNote originalDn,
        DeliveryNoteItem returnItem,
        IReadOnlyDictionary<Guid, DeliveryNoteItem> origById)
    {
        if (returnItem.OriginalDeliveryNoteItemId.HasValue
            && origById.TryGetValue(returnItem.OriginalDeliveryNoteItemId.Value, out var direct))
        {
            return direct;
        }

        return originalDn.Items.FirstOrDefault(i =>
            (returnItem.SalesOrderItemId.HasValue && i.SalesOrderItemId == returnItem.SalesOrderItemId)
            || (!returnItem.SalesOrderItemId.HasValue && i.ItemId == returnItem.ItemId));
    }

    private static Dictionary<Guid, decimal> ComputeOverbilledQtyOfDeliveryRows(
        HashSet<Guid> soItemIds,
        List<DeliveryNote> allDns,
        List<SalesInvoice> allSis)
    {
        if (soItemIds.Count == 0)
        {
            return new Dictionary<Guid, decimal>();
        }

        var submittedNonReturnNonStockSiItems = allSis
            .Where(si => IsSubmittedOrPosted(si.Status) && !si.IsReturn && !si.UpdateStock)
            .SelectMany(si => si.Items)
            .Where(i => i.SalesOrderItemId.HasValue && soItemIds.Contains(i.SalesOrderItemId.Value))
            .ToList();

        var submittedDnItemsForSo = allDns
            .Where(d => IsSubmittedOrPosted(d.Status))
            .SelectMany(d => d.Items.Select(item => new { Dn = d, Item = item }))
            .Where(x => x.Item.SalesOrderItemId.HasValue && soItemIds.Contains(x.Item.SalesOrderItemId.Value))
            .ToList();

        var soOverbilledRemaining = new Dictionary<Guid, decimal>();
        foreach (var soItemId in soItemIds)
        {
            var billedStockQty = submittedNonReturnNonStockSiItems
                .Where(i => i.SalesOrderItemId == soItemId)
                .Sum(i => i.StockQty);

            var billedAgainstSoDirectlyStockQty = submittedNonReturnNonStockSiItems
                .Where(i => i.SalesOrderItemId == soItemId && !i.DeliveryNoteItemId.HasValue)
                .Sum(i => i.StockQty);

            // Signed StockQty sums positive deliveries and negative returns to yield net delivered stock.
            var netDeliveredStockQty = submittedDnItemsForSo
                .Where(x => x.Item.SalesOrderItemId == soItemId)
                .Sum(x => x.Item.StockQty);

            var overbilled = Math.Round(billedStockQty - netDeliveredStockQty, 4, MidpointRounding.AwayFromZero);
            soOverbilledRemaining[soItemId] = Math.Max(Math.Min(overbilled, billedAgainstSoDirectlyStockQty), 0m);
        }

        if (!soOverbilledRemaining.Values.Any(v => v > 0m))
        {
            return new Dictionary<Guid, decimal>();
        }

        var deliveryRows = allDns
            .Where(d => !d.IsReturn && IsSubmittedOrPosted(d.Status))
            .OrderBy(d => d.PostingDate)
            .ThenBy(d => d.CreationTime)
            .ThenBy(d => d.Id)
            .SelectMany(d => d.Items.OrderBy(i => i.Idx).Select(item => new { Dn = d, Item = item }))
            .Where(x => x.Item.SalesOrderItemId.HasValue && soItemIds.Contains(x.Item.SalesOrderItemId.Value))
            .ToList();

        var overbilledInOrigUom = new Dictionary<Guid, decimal>();
        foreach (var row in deliveryRows)
        {
            var soItemId = row.Item.SalesOrderItemId!.Value;
            var factor = row.Item.ConversionFactor > 0 ? row.Item.ConversionFactor : 1m;
            var returnedStock = Math.Abs(row.Item.ReturnedQty) * factor;
            var uninvoicedStock = (Math.Abs(row.Item.Quantity) - Math.Abs(row.Item.BilledQty)) * factor;
            var uninvoicedReturned = Math.Max(Math.Min(returnedStock, uninvoicedStock), 0m);

            var share = Math.Min(uninvoicedReturned, soOverbilledRemaining.GetValueOrDefault(soItemId, 0m));
            soOverbilledRemaining[soItemId] = Math.Max(0m, soOverbilledRemaining.GetValueOrDefault(soItemId, 0m) - share);
            overbilledInOrigUom[row.Item.Id] = Math.Round(share / factor, 4, MidpointRounding.AwayFromZero);
        }

        return overbilledInOrigUom;
    }

    /// <summary>
    /// Computes settled return quantities across Return Delivery Note rows in FIFO order when a Sales Invoice
    /// made either directly from the Delivery Note OR from its linked Sales Order deducts returned quantities,
    /// batching direct-invoice quantity lookups across all delivery rows
    /// per ERPNext commits d8f23e2c4f and 90702b5888 (<c>billing_status.py</c>).
    /// </summary>
    public static Dictionary<Guid, decimal> CalculateSettledReturnQtyFromDirectAndSalesOrderInvoices(
        IEnumerable<(Guid OrigDnItemId, decimal OrigQty, decimal DirectInvoicedQtyInOrigUom, decimal ConversionFactor, decimal SoOverbilledShareInOrigUom)> originalDeliveryRows,
        IEnumerable<(Guid ReturnDnItemId, Guid OrigDnItemId, decimal ReturnQty, decimal ConversionFactor)> chronologicalReturnRows)
    {
        var result = new Dictionary<Guid, decimal>();
        if (originalDeliveryRows == null || chronologicalReturnRows == null)
        {
            return result;
        }

        var origById = originalDeliveryRows.ToDictionary(r => r.OrigDnItemId);
        var returnList = chronologicalReturnRows.ToList();
        var totalReturnedInOrigUom = new Dictionary<Guid, decimal>();

        foreach (var ret in returnList)
        {
            if (!origById.TryGetValue(ret.OrigDnItemId, out var orig))
            {
                continue;
            }

            var retFactor = ret.ConversionFactor > 0m ? ret.ConversionFactor : 1m;
            var origFactor = orig.ConversionFactor > 0m ? orig.ConversionFactor : 1m;
            var toOrigFactor = retFactor / origFactor;
            var qtyInOrig = Math.Abs(ret.ReturnQty) * toOrigFactor;
            totalReturnedInOrigUom[ret.OrigDnItemId] = totalReturnedInOrigUom.GetValueOrDefault(ret.OrigDnItemId, 0m) + qtyInOrig;
        }

        var remainingSettleableByOrig = new Dictionary<Guid, decimal>();
        foreach (var (origId, rawReturned) in totalReturnedInOrigUom)
        {
            var orig = origById[origId];
            var returned = Math.Round(rawReturned, 4, MidpointRounding.AwayFromZero);
            var netInvoiced = Math.Round(Math.Abs(orig.DirectInvoicedQtyInOrigUom), 4, MidpointRounding.AwayFromZero);
            var uninvoiced = Math.Round(Math.Abs(orig.OrigQty) - netInvoiced, 4, MidpointRounding.AwayFromZero);

            // Both direct DN invoicing and SO invoicing (after deducting returned qty) leave uninvoiced <= returned
            var fullyInvoiced = returned >= uninvoiced;
            var settleable = fullyInvoiced ? Math.Max(Math.Min(returned, uninvoiced), 0m) : 0m;
            var afterOverbilled = Math.Max(Math.Round(settleable - Math.Max(orig.SoOverbilledShareInOrigUom, 0m), 4, MidpointRounding.AwayFromZero), 0m);
            remainingSettleableByOrig[origId] = afterOverbilled;
        }

        foreach (var ret in returnList)
        {
            if (!origById.TryGetValue(ret.OrigDnItemId, out var orig))
            {
                continue;
            }

            var retFactor = ret.ConversionFactor > 0m ? ret.ConversionFactor : 1m;
            var origFactor = orig.ConversionFactor > 0m ? orig.ConversionFactor : 1m;
            var toOrigFactor = retFactor / origFactor;
            var qtyInOrig = Math.Abs(ret.ReturnQty) * toOrigFactor;

            var avail = remainingSettleableByOrig.GetValueOrDefault(ret.OrigDnItemId, 0m);
            var settledOrig = Math.Min(qtyInOrig, avail);
            remainingSettleableByOrig[ret.OrigDnItemId] = Math.Max(0m, avail - settledOrig);
            result[ret.ReturnDnItemId] = toOrigFactor > 0m
                ? Math.Round(settledOrig / toOrigFactor, 4, MidpointRounding.AwayFromZero)
                : 0m;
        }

        return result;
    }

    /// <summary>
    /// Builds the per-row invoiced quantity map for a Delivery Note per ERPNext PR #71904
    /// (<c>StockController.get_invoiced_qty_map</c>):
    /// - Billing against a Sales Order (<paramref name="salesOrderInvoicedQtyBySoItemId"/>) applies ONLY to
    ///   delivery rows (<paramref name="isReturn"/> == <c>false</c>), never to return rows.
    /// - Rows delivered directly against a Sales Invoice (<see cref="DeliveryNoteBillingRow.SalesInvoiceItemId"/>)
    ///   are invoiced in full.
    /// - For Return Delivery Notes, settled return quantities from a shared sibling batch map are looked up
    ///   strictly by this return's own row IDs.
    /// </summary>
    public static Dictionary<Guid, decimal> BuildDeliveryNoteInvoicedQtyMap(
        bool isReturn,
        IEnumerable<DeliveryNoteBillingRow>? rows,
        IReadOnlyDictionary<Guid, decimal>? directInvoicedQtyByRowId = null,
        IReadOnlyDictionary<Guid, decimal>? salesOrderInvoicedQtyBySoItemId = null,
        IReadOnlyDictionary<Guid, decimal>? settledReturnQtyByRowId = null)
    {
        var map = new Dictionary<Guid, decimal>();
        if (rows == null)
        {
            return map;
        }

        foreach (var row in rows)
        {
            var qty = directInvoicedQtyByRowId != null && directInvoicedQtyByRowId.TryGetValue(row.RowId, out var direct)
                ? direct
                : 0m;

            // PR #71904: Billing against the Sales Order goes to delivery rows, never to return rows.
            if (!isReturn
                && row.SalesOrderItemId.HasValue
                && salesOrderInvoicedQtyBySoItemId != null
                && salesOrderInvoicedQtyBySoItemId.TryGetValue(row.SalesOrderItemId.Value, out var soInvoiced))
            {
                qty += soInvoiced;
            }

            if (row.SalesInvoiceItemId.HasValue)
            {
                qty = row.Quantity;
            }

            // PR #71904: Shared settledReturnQty map may include sibling deliveries; look up only our own rows.
            if (isReturn
                && settledReturnQtyByRowId != null
                && settledReturnQtyByRowId.TryGetValue(row.RowId, out var settled))
            {
                qty -= settled;
            }

            if (qty != 0m)
            {
                map[row.RowId] = qty;
            }
        }

        return map;
    }

    /// <summary>
    /// Determines whether persisting a parent document's billing percentage and status can be skipped
    /// per ERPNext PR #71907 (<c>StatusUpdater._update_percent_field</c>):
    /// when <paramref name="updateModified"/> is <c>false</c> and neither <c>PerBilled</c> nor <c>Status</c>
    /// changed, skip the write to avoid redundant document reloads and row locks.
    /// </summary>
    public static bool ShouldSkipBillingStatusWrite(
        bool updateModified,
        decimal previousPerBilled,
        string? previousStatus,
        decimal newPerBilled,
        string? newStatus)
    {
        return !updateModified
            && previousPerBilled == newPerBilled
            && string.Equals(previousStatus, newStatus, StringComparison.Ordinal);
    }

    /// <summary>
    /// Converts a Delivery Note row's returned quantity stored in stock UOM into the row's transaction UOM
    /// per ERPNext PR #70292 (<c>billing_status.py: get_returned_qty_in_row_uom</c>).
    /// </summary>
    public static decimal GetReturnedQtyInRowUom(
        decimal returnedQtyInStockUom,
        decimal conversionFactor,
        int precision = 4)
    {
        var factor = conversionFactor > 0m ? conversionFactor : 1m;
        return Math.Round(returnedQtyInStockUom / factor, precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Computes the Delivery Note billing completion percentage (0-100) matching ERPNext
    /// <c>StockController.get_delivery_note_billing_percentage</c> per PR #70291 and PR #70292:
    /// - Excludes closed rows unless every row is closed (fallback to all rows).
    /// - Converts stock-UOM returned quantities to each row's UOM via <see cref="GetReturnedQtyInRowUom"/>
    ///   when <see cref="DeliveryNoteBillingRow.ReturnedQtyIsStockUom"/> is true.
    /// - For a zero-amount Delivery Note (all rows have zero amount), bills purely by qty
    ///   (rate = 1, amount = qty, billed_amt = 0), counting rows delivered against a Sales Invoice
    ///   (<see cref="DeliveryNoteBillingRow.SalesInvoiceItemId"/> set) as invoiced in full.
    /// - Preserves original amount basis once 100% returned.
    /// - Takes <c>max(amountBilled, qtyBilled)</c> per row, capped at net row amount.
    /// </summary>
    public static decimal CalculateDeliveryNoteBillingPercentage(
        IEnumerable<DeliveryNoteBillingRow>? rows,
        IReadOnlyDictionary<Guid, decimal>? invoicedQtyMap = null,
        bool isReturn = false,
        IReadOnlyDictionary<Guid, decimal>? settledReturnQtyMap = null,
        int qtyPrecision = 4)
    {
        var allRows = rows?.ToList();
        if (allRows == null || allRows.Count == 0)
        {
            return 0m;
        }

        var openRows = allRows.Where(r => !r.IsClosed).ToList();
        var activeRows = openRows.Count > 0 ? openRows : allRows;

        var normalized = activeRows.Select(r =>
        {
            var returnedInRowUom = r.ReturnedQtyIsStockUom
                ? GetReturnedQtyInRowUom(r.ReturnedQty, r.ConversionFactor, qtyPrecision)
                : r.ReturnedQty;
            return (
                Row: r,
                ReturnedQty: Math.Abs(returnedInRowUom),
                Qty: Math.Abs(r.Quantity),
                Rate: r.Rate,
                Amount: Math.Abs(r.Amount),
                BilledAmt: Math.Abs(r.BilledAmount)
            );
        }).ToList();

        // PR #70291: A zero-amount Delivery Note has no amount to bill against, so bill it by qty.
        var isZeroAmount = !normalized.Any(x => x.Amount != 0m);
        if (isZeroAmount)
        {
            normalized = normalized
                .Select(x => (x.Row, x.ReturnedQty, x.Qty, Rate: 1m, Amount: x.Qty, BilledAmt: 0m))
                .ToList();
        }

        var effectiveInvoicedQty = new Dictionary<Guid, decimal>();
        if (invoicedQtyMap != null)
        {
            foreach (var kv in invoicedQtyMap)
            {
                effectiveInvoicedQty[kv.Key] = kv.Value;
            }
        }

        // PR #70291: A row delivered against a Sales Invoice (si_detail) is invoiced in full.
        foreach (var item in normalized)
        {
            if (item.Row.SalesInvoiceItemId.HasValue && !effectiveInvoicedQty.ContainsKey(item.Row.RowId))
            {
                effectiveInvoicedQty[item.Row.RowId] = item.Qty;
            }
        }

        // Per ERPNext PR #71904: settledReturnQtyMap can hold return rows of sibling deliveries when
        // fetched once in a batch; look up ONLY this Delivery Note's own item rows.
        if (isReturn && settledReturnQtyMap != null)
        {
            foreach (var item in normalized)
            {
                if (settledReturnQtyMap.TryGetValue(item.Row.RowId, out var settled))
                {
                    effectiveInvoicedQty[item.Row.RowId] = effectiveInvoicedQty.GetValueOrDefault(item.Row.RowId, 0m) + Math.Abs(settled);
                }
            }
        }

        var totalAmount = normalized.Sum(x => x.Amount);
        var totalReturned = normalized.Sum(x => x.ReturnedQty * x.Rate);
        // Preserve original amount basis once the entire Delivery Note is returned.
        var totalBasis = Math.Round(totalAmount - totalReturned, 4, MidpointRounding.AwayFromZero) > 0m
            ? totalAmount - totalReturned
            : totalAmount;

        if (totalBasis <= 0m)
        {
            return 0m;
        }

        var useNetBasis = Math.Round(totalAmount - totalReturned, 4, MidpointRounding.AwayFromZero) > 0m;
        decimal totalBilled = 0m;
        foreach (var item in normalized)
        {
            var netQty = useNetBasis ? Math.Max(0m, item.Qty - item.ReturnedQty) : item.Qty;
            var netAmount = useNetBasis ? Math.Max(0m, item.Amount - (item.ReturnedQty * item.Rate)) : item.Amount;

            var amountBilled = Math.Min(item.BilledAmt, netAmount);
            var invoicedQty = effectiveInvoicedQty.GetValueOrDefault(item.Row.RowId, 0m);
            var qtyBilled = netQty > 0m ? netAmount * Math.Min(invoicedQty / netQty, 1m) : 0m;

            totalBilled += Math.Max(amountBilled, qtyBilled);
        }

        return Math.Min(100m, Math.Round((totalBilled / totalBasis) * 100m, 2, MidpointRounding.AwayFromZero));
    }

    /// <summary>
    /// Distributes direct Sales Order billing amount across linked Delivery Note rows in FIFO order
    /// per ERPNext PR #70293 (<c>billing_status.py: update_billed_amount_based_on_so</c>):
    /// - Never carries a negative Sales Order billing balance (e.g. after a credit note) onto later Delivery Notes.
    /// - Rounds each Delivery Note row's resulting <c>billed_amt</c> to <paramref name="precision"/>.
    /// </summary>
    public static Dictionary<Guid, decimal> DistributeSalesOrderBillingAmountAcrossDeliveryNotes(
        decimal billedDirectlyAgainstSalesOrderAmount,
        IEnumerable<SalesOrderLinkedDeliveryRow>? chronologicalDeliveryRows,
        int precision = 2)
    {
        var result = new Dictionary<Guid, decimal>();
        if (chronologicalDeliveryRows == null)
        {
            return result;
        }

        var remainingSoBilled = billedDirectlyAgainstSalesOrderAmount;
        foreach (var row in chronologicalDeliveryRows)
        {
            decimal billedAmtAgainstDn;
            if (row.SalesInvoiceItemId.HasValue)
            {
                billedAmtAgainstDn = row.Amount;
                remainingSoBilled -= billedAmtAgainstDn;
            }
            else
            {
                billedAmtAgainstDn = row.DirectBilledAmountAgainstDn;
            }

            // PR #70293: only a strictly positive SO balance distributes to later DNs;
            // a negative balance after a credit note must not reduce later DNs.
            if (remainingSoBilled > 0m && billedAmtAgainstDn < row.Amount)
            {
                var pendingToBill = row.Amount - billedAmtAgainstDn;
                if (pendingToBill <= remainingSoBilled)
                {
                    billedAmtAgainstDn += pendingToBill;
                    remainingSoBilled -= pendingToBill;
                }
                else
                {
                    billedAmtAgainstDn += remainingSoBilled;
                    remainingSoBilled = 0m;
                }
            }

            result[row.DeliveryNoteItemId] = Math.Round(billedAmtAgainstDn, precision, MidpointRounding.AwayFromZero);
        }

        return result;
    }

    /// <summary>
    /// Distributes Sales Order invoiced quantity across linked Delivery Note rows in FIFO order
    /// per ERPNext PR #70292 and PR #70293 (<c>billing_status.py: get_invoiced_qty_based_on_so</c>):
    /// - Converts stock-UOM returned qty to row UOM via <see cref="GetReturnedQtyInRowUom"/> when
    ///   <see cref="SalesOrderLinkedDeliveryRow.ReturnedQtyIsStockUom"/> is true so net capacity is in row UOM.
    /// - Never distributes a negative Sales Order invoiced qty balance onto later Delivery Notes.
    /// </summary>
    public static Dictionary<Guid, decimal> CalculateInvoicedQtyBasedOnSalesOrder(
        decimal invoicedQtyDirectlyAgainstSalesOrder,
        IEnumerable<SalesOrderLinkedDeliveryRow>? chronologicalDeliveryRows,
        int qtyPrecision = 4)
    {
        var result = new Dictionary<Guid, decimal>();
        if (chronologicalDeliveryRows == null)
        {
            return result;
        }

        var remainingSoQty = invoicedQtyDirectlyAgainstSalesOrder;
        foreach (var row in chronologicalDeliveryRows)
        {
            var returnedInRowUom = row.ReturnedQtyIsStockUom
                ? GetReturnedQtyInRowUom(row.ReturnedQty, row.ConversionFactor, qtyPrecision)
                : row.ReturnedQty;
            var netQty = Math.Max(0m, row.Quantity - Math.Abs(returnedInRowUom));

            decimal billedQtyAgainstDn;
            if (row.SalesInvoiceItemId.HasValue)
            {
                billedQtyAgainstDn = netQty;
                remainingSoQty -= billedQtyAgainstDn;
            }
            else
            {
                billedQtyAgainstDn = row.DirectInvoicedQtyAgainstDn;
            }

            // PR #70293: only a strictly positive SO qty balance distributes to later DNs.
            if (remainingSoQty > 0m && billedQtyAgainstDn < netQty)
            {
                var pendingToBill = netQty - billedQtyAgainstDn;
                if (pendingToBill <= remainingSoQty)
                {
                    billedQtyAgainstDn += pendingToBill;
                    remainingSoQty -= pendingToBill;
                }
                else
                {
                    billedQtyAgainstDn += remainingSoQty;
                    remainingSoQty = 0m;
                }
            }

            result[row.DeliveryNoteItemId] = Math.Round(billedQtyAgainstDn, qtyPrecision, MidpointRounding.AwayFromZero);
        }

        return result;
    }

    /// <summary>
    /// Unions the two indexable <c>get_earlier_credits</c> query branches (credit notes linked directly to
    /// original Delivery Note rows UNION credit notes on returns against the parent Delivery Notes)
    /// and deduplicates overlapping rows per ERPNext PR #72016
    /// (<c>delivery_note/services/billing_status.py: get_earlier_credits</c>).
    /// </summary>
    public static IReadOnlyList<EarlierDeliveryCreditRow> UnionEarlierCreditBranches(
        IEnumerable<EarlierDeliveryCreditRow>? linkedToOriginalRows,
        IEnumerable<EarlierDeliveryCreditRow>? againstDeliveries)
    {
        var seen = new HashSet<(Guid ReturnDnItemId, Guid ReturnAgainstDnId, Guid? OrigDnItemId, Guid ItemId)>();
        var result = new List<EarlierDeliveryCreditRow>();

        void AddBranch(IEnumerable<EarlierDeliveryCreditRow>? branch)
        {
            if (branch == null) return;
            foreach (var row in branch)
            {
                var key = (row.ReturnDnItemId, row.ReturnAgainstDnId, row.OrigDnItemId, row.ItemId);
                if (seen.Add(key))
                {
                    result.Add(row);
                }
            }
        }

        AddBranch(linkedToOriginalRows);
        AddBranch(againstDeliveries);
        return result;
    }
}

public readonly record struct EarlierDeliveryCreditRow(
    Guid ReturnDnItemId,
    Guid ReturnAgainstDnId,
    Guid? OrigDnItemId,
    Guid ItemId,
    decimal StockQty);

/// <summary>
/// Tracks remaining direct Sales Order billing amount distributed across delivered rows in report
/// as-on calculations per ERPNext PR #70293 (<c>order_billing_as_on.py: OrderBillingPool</c>).
/// Never allows a negative pool balance (after a credit note) to subtract from later delivery rows.
/// </summary>
public sealed class OrderBillingPool
{
    public decimal RemainingAmount { get; private set; }

    public OrderBillingPool(decimal initialAmount)
    {
        RemainingAmount = initialAmount;
    }

    public decimal Consume(decimal rowAmount, decimal alreadyBilledAgainstRow, bool isInvoicedRow = false)
    {
        if (isInvoicedRow)
        {
            RemainingAmount -= rowAmount;
            return rowAmount;
        }

        // PR #70293: guard <= 0 instead of == 0 so a negative pool never reduces later rows.
        if (RemainingAmount <= 0m || alreadyBilledAgainstRow >= rowAmount)
        {
            return 0m;
        }

        var share = Math.Min(rowAmount - alreadyBilledAgainstRow, RemainingAmount);
        RemainingAmount -= share;
        return share;
    }
}

public sealed record DeliveryNoteBillingRow(
    Guid RowId,
    decimal Quantity,
    decimal ReturnedQty,
    decimal ConversionFactor,
    decimal Rate,
    decimal Amount,
    decimal BilledAmount,
    bool IsClosed = false,
    Guid? SalesInvoiceItemId = null,
    bool ReturnedQtyIsStockUom = true,
    Guid? SalesOrderItemId = null);

public sealed record SalesOrderLinkedDeliveryRow(
    Guid DeliveryNoteItemId,
    decimal Quantity,
    decimal ReturnedQty,
    decimal ConversionFactor,
    decimal Amount,
    decimal DirectBilledAmountAgainstDn = 0m,
    decimal DirectInvoicedQtyAgainstDn = 0m,
    Guid? SalesInvoiceItemId = null,
    bool ReturnedQtyIsStockUom = true);
