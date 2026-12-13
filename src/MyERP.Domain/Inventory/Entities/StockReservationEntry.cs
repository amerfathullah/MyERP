using System;
using System.Collections.Generic;
using MyERP.Core;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Inventory.Entities;

/// <summary>
/// Stock Reservation Entry — reserves stock for a Sales Order item to prevent overselling.
/// Amendment is entirely blocked (must cancel and recreate).
/// Mutual exclusion: cannot enable reservation with allow_negative_stock.
/// Maps to ERPNext stock/doctype/stock_reservation_entry.
/// </summary>
public class StockReservationEntry : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    public Guid ItemId { get; set; }
    public Guid WarehouseId { get; set; }

    /// <summary>Source document (typically Sales Order).</summary>
    public string VoucherType { get; set; } = null!;
    public Guid VoucherId { get; set; }

    /// <summary>Specific row in the voucher.</summary>
    public Guid? VoucherDetailId { get; set; }

    /// <summary>Source voucher when transferred (e.g. Production Plan → Work Order, per ERPNext commit 0bc3cfe29d).</summary>
    public string? FromVoucherType { get; set; }
    public Guid? FromVoucherId { get; set; }
    public Guid? FromVoucherDetailId { get; set; }

    /// <summary>Total demand qty from the voucher line (may exceed reserved qty when partial reservation).</summary>
    public decimal VoucherQty { get; set; }

    /// <summary>Original reserved qty (may be less than VoucherQty when insufficient stock).</summary>
    public decimal ReservedQty { get; set; }

    /// <summary>Qty already delivered against this reservation.</summary>
    public decimal DeliveredQty { get; set; }

    /// <summary>Qty already transferred (e.g., Material Transfer for Manufacture).</summary>
    public decimal TransferredQty { get; set; }

    /// <summary>Qty already consumed (e.g., Material Consumption for Manufacture).</summary>
    public decimal ConsumedQty { get; set; }

    /// <summary>Total fulfilled quantity (delivered + consumed + transferred).</summary>
    public decimal UsedQty => DeliveredQty + ConsumedQty + TransferredQty;

    /// <summary>Remaining available: ReservedQty minus all fulfilled quantities.</summary>
    public decimal AvailableQty => Math.Max(0, ReservedQty - DeliveredQty - TransferredQty - ConsumedQty);

    /// <summary>
    /// Whether Serial &amp; Batch Reservation child entries may still be edited after submit.
    /// Per ERPNext PR #68930 (<c>stock_reservation_entry.js</c> &amp; <c>stock_reservation_entry.py</c>):
    /// blocked once any quantity is delivered, consumed, or transferred (rounded at stock precision),
    /// or when the reservation originated from a Pick List.
    /// </summary>
    public bool CanUpdateSerialAndBatchEntries(int precision = 4)
    {
        var isFromPickList = string.Equals(FromVoucherType, "Pick List", StringComparison.OrdinalIgnoreCase)
            || string.Equals(FromVoucherType, "PickList", StringComparison.OrdinalIgnoreCase);
        if (isFromPickList)
            return false;

        return Math.Round(UsedQty, precision, MidpointRounding.AwayFromZero) <= 0m;
    }

    /// <summary>
    /// Validates whether changes to Serial &amp; Batch Reservation entries are allowed on this reservation.
    /// Per ERPNext PR #68930 (<c>stock_reservation_entry.py: validate_update_after_submit</c>).
    /// </summary>
    public void ValidateCanUpdateSerialAndBatchEntries(bool serialBatchEntriesChanged, int precision = 4)
    {
        if (!serialBatchEntriesChanged)
            return;

        var isFromPickList = string.Equals(FromVoucherType, "Pick List", StringComparison.OrdinalIgnoreCase)
            || string.Equals(FromVoucherType, "PickList", StringComparison.OrdinalIgnoreCase);
        if (isFromPickList)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Serial and Batch Reservation cannot be updated as the Stock Reservation Entry was created from a Pick List.");
        }

        if (Math.Round(UsedQty, precision, MidpointRounding.AwayFromZero) > 0m)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Serial and Batch Reservation cannot be updated as the Stock Reservation Entry has already been delivered, consumed or transferred.");
        }
    }

    /// <summary>Batch (if batch-tracked item).</summary>
    public Guid? BatchId { get; set; }

    /// <summary>Serial and Batch Bundle (new system).</summary>
    public Guid? SerialAndBatchBundleId { get; set; }

    public DocumentStatus Status { get; private set; } = DocumentStatus.Draft;

    protected StockReservationEntry() { }

    public StockReservationEntry(Guid id, Guid companyId, Guid itemId, Guid warehouseId,
        string voucherType, Guid voucherId, decimal reservedQty, decimal voucherQty = 0, Guid? tenantId = null)
        : base(id)
    {
        CompanyId = companyId;
        ItemId = itemId;
        WarehouseId = warehouseId;
        VoucherType = voucherType;
        VoucherId = voucherId;
        ReservedQty = reservedQty;
        VoucherQty = voucherQty > 0 ? voucherQty : reservedQty;
        TenantId = tenantId;

        if (reservedQty <= 0)
            throw new ArgumentException("Reserved qty must be positive.", nameof(reservedQty));
    }

    public void Submit()
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = DocumentStatus.Submitted;
    }

    /// <summary>Record delivery against this reservation.</summary>
    public void RecordDelivery(decimal qty)
    {
        if (qty <= 0) throw new ArgumentException("Qty must be positive.", nameof(qty));
        if (DeliveredQty + qty > ReservedQty)
            throw new BusinessException(MyERPDomainErrorCodes.InsufficientStock)
                .WithData("available", AvailableQty)
                .WithData("requested", qty);
        DeliveredQty += qty;
    }

    /// <summary>
    /// Reverts a recorded delivery when a delivery document (DN or update_stock SI) is cancelled.
    /// Per ERPNext commit 7ecfa6b356: update_serial_batch_delivered_qty with is_cancelled=True.
    /// </summary>
    public void RevertDelivery(decimal qty)
    {
        if (qty <= 0) throw new ArgumentException("Qty must be positive.", nameof(qty));
        DeliveredQty = Math.Max(0, DeliveredQty - qty);
    }

    public void Cancel()
    {
        if (Status != DocumentStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = DocumentStatus.Cancelled;
    }

    /// <summary>
    /// Computes fulfillment status for a Stock Reservation Entry using rounded quantities.
    /// Per ERPNext PR #66972 (commit d463939a21): round reserved and voucher quantities to
    /// stock precision before comparing so summed batch float/decimal noise does not falsely
    /// classify a fully reserved entry as "Partially Reserved".
    /// </summary>
    public string GetReservationStatus(int precision = 4)
    {
        if (Status == DocumentStatus.Draft)
            return "Draft";
        if (Status == DocumentStatus.Cancelled)
            return "Cancelled";

        var roundedReserved = Math.Round(ReservedQty, precision, MidpointRounding.AwayFromZero);
        var roundedVoucher = Math.Round(VoucherQty, precision, MidpointRounding.AwayFromZero);
        var roundedDelivered = Math.Round(DeliveredQty, precision, MidpointRounding.AwayFromZero);
        var roundedConsumed = Math.Round(ConsumedQty, precision, MidpointRounding.AwayFromZero);

        if (roundedDelivered >= roundedReserved)
            return "Delivered";
        if (roundedDelivered > 0m)
            return "Partially Delivered";
        if (roundedConsumed > 0m)
            return "Partially Used";
        if (roundedReserved >= roundedVoucher)
            return "Reserved";

        return "Partially Reserved";
    }

    /// <summary>
    /// Returns true when a reservation's <c>FromVoucherType</c> limits its voucher quantity to the
    /// source row itself (<c>Stock Entry</c> or <c>Production Plan</c>) per ERPNext PR #71071.
    /// </summary>
    public static bool IsSourceRowLimitedFromVoucherType(string? fromVoucherType)
    {
        if (string.IsNullOrWhiteSpace(fromVoucherType))
            return false;

        var normalized = fromVoucherType.Replace(" ", string.Empty, StringComparison.Ordinal).Trim();
        return normalized.Equals("StockEntry", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("ProductionPlan", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Computes remaining pending stock qty of a Sales Order row available for reservation
    /// per ERPNext PR #71071 (<c>get_sales_order_row_pending_qty</c>): converts <paramref name="deliveredQty"/>
    /// by <paramref name="conversionFactor"/> before subtracting from <paramref name="stockQty"/>.
    /// </summary>
    public static decimal ComputeSalesOrderRowPendingQty(
        decimal stockQty,
        decimal deliveredQty,
        decimal conversionFactor,
        decimal otherReservedQty,
        int precision = 4)
    {
        var factor = conversionFactor > 0m ? conversionFactor : 1m;
        return Math.Round(stockQty - (deliveredQty * factor) - otherReservedQty, precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Computes maximum allowed reservation quantity per ERPNext PR #71071
    /// (<c>StockReservationEntry.validate_qty_to_be_reserved</c>):
    /// for Sales Order reservations sourced from <c>Stock Entry</c> or <c>Production Plan</c>, does NOT
    /// deduct SO deliveries from the source row's <paramref name="voucherQty"/> and instead caps by
    /// <paramref name="salesOrderRowPendingQty"/>.
    /// </summary>
    public static decimal ComputeAllowedReservationQty(
        decimal availableQty,
        decimal voucherQty,
        decimal voucherDeliveredQty,
        decimal totalReservedQty,
        bool isSalesOrder,
        string? fromVoucherType,
        decimal? salesOrderRowPendingQty = null,
        int precision = 4)
    {
        var isSourceRowLimited = isSalesOrder && IsSourceRowLimitedFromVoucherType(fromVoucherType);
        var effectiveDelivered = isSourceRowLimited ? 0m : voucherDeliveredQty;
        var allowed = Math.Min(availableQty, voucherQty - effectiveDelivered - totalReservedQty);
        if (isSourceRowLimited && salesOrderRowPendingQty.HasValue)
        {
            allowed = Math.Min(allowed, salesOrderRowPendingQty.Value);
        }

        return Math.Round(allowed, precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Splits Serial and Batch Bundle entries sequentially across multiple Stock Reservation Entries
    /// per ERPNext PR #71071 (<c>StockReservation.set_serial_batch</c>), tracking already-picked qty
    /// per bundle entry so consecutive SREs consume remaining quantities without double-picking.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<(Guid EntryId, string? SerialNo, Guid? BatchId, decimal AllocatedQty)>>
        AllocateBundleEntriesAcrossReservations(
            IReadOnlyList<(Guid EntryId, string? SerialNo, Guid? BatchId, decimal Qty)> bundleEntries,
            IReadOnlyList<decimal> requestedReservationQtys,
            int precision = 4)
    {
        var result = new List<IReadOnlyList<(Guid, string?, Guid?, decimal)>>();
        if (bundleEntries == null || requestedReservationQtys == null)
            return result;

        var pickedByEntry = new Dictionary<Guid, decimal>();
        foreach (var requested in requestedReservationQtys)
        {
            var allocated = new List<(Guid, string?, Guid?, decimal)>();
            var remaining = requested;

            foreach (var entry in bundleEntries)
            {
                if (remaining <= 0m)
                    break;

                var alreadyPicked = pickedByEntry.GetValueOrDefault(entry.EntryId, 0m);
                var available = Math.Abs(entry.Qty) - alreadyPicked;
                var take = Math.Round(Math.Min(available, remaining), precision, MidpointRounding.AwayFromZero);
                if (take <= 0m)
                    continue;

                pickedByEntry[entry.EntryId] = alreadyPicked + take;
                remaining = Math.Round(remaining - take, precision, MidpointRounding.AwayFromZero);
                allocated.Add((entry.EntryId, entry.SerialNo, entry.BatchId, take));
            }

            result.Add(allocated);
        }

        return result;
    }
}
