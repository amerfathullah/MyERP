using System;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Purchasing.Entities;

/// <summary>
/// Subcontracting BOM — maps a finished good to the subcontractor's service item, so
/// Subcontracting Order/Receipt creation can auto-populate the service line from the
/// finished good being ordered. Maps to ERPNext subcontracting/doctype/subcontracting_bom.
/// </summary>
public class SubcontractingBom : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }

    public bool IsActive { get; set; } = true;

    public Guid FinishedGoodId { get; set; }
    public decimal FinishedGoodQty { get; set; } = 1;
    public Guid FinishedGoodBomId { get; set; }
    public string? FinishedGoodUom { get; set; }

    public Guid ServiceItemId { get; set; }
    public decimal ServiceItemQty { get; set; } = 1;
    public string? ServiceItemUom { get; set; }

    /// <summary>service_item_qty / finished_good_qty — recomputed via <see cref="SetConversionFactor"/>.</summary>
    public decimal ConversionFactor { get; private set; } = 1;

    protected SubcontractingBom() { }

    public SubcontractingBom(Guid id, Guid finishedGoodId, decimal finishedGoodQty, Guid finishedGoodBomId,
        Guid serviceItemId, decimal serviceItemQty, Guid? tenantId = null) : base(id)
    {
        FinishedGoodId = Check.NotDefaultOrNull<Guid>(finishedGoodId, nameof(finishedGoodId));
        FinishedGoodQty = finishedGoodQty;
        FinishedGoodBomId = Check.NotDefaultOrNull<Guid>(finishedGoodBomId, nameof(finishedGoodBomId));
        ServiceItemId = Check.NotDefaultOrNull<Guid>(serviceItemId, nameof(serviceItemId));
        ServiceItemQty = serviceItemQty;
        TenantId = tenantId;
        SetConversionFactor();
    }

    public void Update(Guid finishedGoodId, decimal finishedGoodQty, Guid finishedGoodBomId, Guid serviceItemId, decimal serviceItemQty, bool isActive)
    {
        FinishedGoodId = finishedGoodId;
        FinishedGoodQty = finishedGoodQty;
        FinishedGoodBomId = finishedGoodBomId;
        ServiceItemId = serviceItemId;
        ServiceItemQty = serviceItemQty;
        IsActive = isActive;
        SetConversionFactor();
    }

    /// <summary>Per ERPNext set_conversion_factor(): conversion_factor = service_item_qty / finished_good_qty.</summary>
    private void SetConversionFactor()
    {
        if (FinishedGoodQty <= 0)
            throw new BusinessException(MyERPDomainErrorCodes.SubcontractingBomInvalidQty);
        ConversionFactor = ServiceItemQty / FinishedGoodQty;
    }

    /// <summary>
    /// Keeps an order row's service quantity and finished-good quantity in step with this Subcontracting BOM's
    /// ratio on save per ERPNext PR #70583 (commit 7b32df879a, <c>sync_service_and_finished_good_qty</c>):
    /// - Defaults an empty row UOM to <see cref="ServiceItemUom"/> when service qty was omitted.
    /// - Only syncs when the row's UOM matches <see cref="ServiceItemUom"/> (or both are empty).
    /// - Whichever of service qty or finished-good qty changed since the last save drives the other;
    ///   when BOTH changed in the same save, both values are preserved as sent.
    /// </summary>
    public (decimal ServiceQty, decimal FinishedGoodQty, string? Uom) SyncOrderRowQuantities(
        Guid rowServiceItemId,
        Guid rowFinishedGoodId,
        decimal? rowServiceQty,
        decimal rowFinishedGoodQty,
        string? rowUom,
        SubcontractingOrderRowQtySnapshot? savedRow = null,
        int precision = 4)
    {
        var effectiveUom = rowUom;
        var qtySent = rowServiceQty.HasValue;
        var qty = Math.Round(rowServiceQty ?? 0m, precision, MidpointRounding.AwayFromZero);
        var fgQty = Math.Round(rowFinishedGoodQty, precision, MidpointRounding.AwayFromZero);

        if (rowServiceItemId != ServiceItemId || rowFinishedGoodId != FinishedGoodId)
        {
            return (qty, fgQty, effectiveUom);
        }

        if (string.IsNullOrWhiteSpace(effectiveUom) && !qtySent)
        {
            effectiveUom = ServiceItemUom;
        }

        var uomsMatch = string.IsNullOrWhiteSpace(ServiceItemUom)
            ? string.IsNullOrWhiteSpace(effectiveUom)
            : string.Equals(effectiveUom?.Trim(), ServiceItemUom.Trim(), StringComparison.OrdinalIgnoreCase);

        if (!uomsMatch || FinishedGoodQty <= 0m || ServiceItemQty <= 0m)
        {
            return (qty, fgQty, effectiveUom);
        }

        bool qtyChanged;
        bool fgChanged;
        if (savedRow.HasValue)
        {
            var prevQty = Math.Round(savedRow.Value.ServiceQty, precision, MidpointRounding.AwayFromZero);
            var prevFgQty = Math.Round(savedRow.Value.FinishedGoodQty, precision, MidpointRounding.AwayFromZero);
            qtyChanged = qty != prevQty;
            fgChanged = fgQty != prevFgQty || (savedRow.Value.FinishedGoodId != rowFinishedGoodId && !qtyChanged);
        }
        else
        {
            qtyChanged = qtySent;
            fgChanged = fgQty != 0m;
        }

        if (fgChanged && !qtyChanged)
        {
            qty = Math.Round(fgQty * ServiceItemQty / FinishedGoodQty, precision, MidpointRounding.AwayFromZero);
        }
        else if (qtyChanged && !fgChanged)
        {
            fgQty = Math.Round(qty * FinishedGoodQty / ServiceItemQty, precision, MidpointRounding.AwayFromZero);
        }

        return (qty, fgQty, effectiveUom);
    }

    /// <summary>
    /// Resolves the effective BOM for a subcontracted finished-good item per ERPNext PR #63163
    /// (<c>sales_order/services/subcontracting.py</c> &amp; <c>child_item_update.py</c>):
    /// accepts an active Subcontracting BOM first, then the variant item's own default BOM,
    /// and finally falls back to the template item's default BOM for variant finished goods.
    /// </summary>
    public static Guid? ResolveSubcontractedFgBom(
        Guid? activeSubcontractingBomId,
        Guid? variantDefaultBomId,
        Guid? templateDefaultBomId)
    {
        if (activeSubcontractingBomId.HasValue && activeSubcontractingBomId.Value != Guid.Empty)
            return activeSubcontractingBomId.Value;

        if (variantDefaultBomId.HasValue && variantDefaultBomId.Value != Guid.Empty)
            return variantDefaultBomId.Value;

        if (templateDefaultBomId.HasValue && templateDefaultBomId.Value != Guid.Empty)
            return templateDefaultBomId.Value;

        return null;
    }
}

public readonly record struct SubcontractingOrderRowQtySnapshot(
    Guid FinishedGoodId,
    decimal ServiceQty,
    decimal FinishedGoodQty);
