using System;
using System.Collections.Generic;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Inventory.Entities;

/// <summary>
/// UOM Conversion Factor — defines conversion between units of measure.
/// Two types: global (e.g., 1 Kg = 1000 g) and item-specific (e.g., 1 Box of Item A = 12 Units).
/// </summary>
public class UomConversion : AuditedEntity<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }

    /// <summary>Source UOM (e.g., "Box").</summary>
    public string FromUom { get; set; } = null!;

    /// <summary>Target UOM (e.g., "Unit").</summary>
    public string ToUom { get; set; } = null!;

    /// <summary>Conversion factor: 1 FromUom = ConversionFactor ToUom.</summary>
    public decimal ConversionFactor { get; set; }

    /// <summary>If set, this conversion is specific to this item. If null, it's a global conversion.</summary>
    public Guid? ItemId { get; set; }

    protected UomConversion() { }

    public UomConversion(Guid id, string fromUom, string toUom, decimal conversionFactor, Guid? itemId = null, Guid? tenantId = null)
        : base(id)
    {
        if (conversionFactor <= 0)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Conversion Factor must be greater than zero.");

        FromUom = fromUom;
        ToUom = toUom;
        ConversionFactor = conversionFactor;
        ItemId = itemId;
        TenantId = tenantId;
    }

    /// <summary>Convert a quantity from the source UOM to the target UOM.</summary>
    public decimal Convert(decimal qty) => qty * ConversionFactor;

    /// <summary>Reverse convert (target → source).</summary>
    public decimal ReverseConvert(decimal qty) => ConversionFactor != 0 ? qty / ConversionFactor : 0;

    /// <summary>
    /// Validates the conversion factor is strictly positive per ERPNext PR #60318 (commit 56d058f26c)
    /// and PR #62336 (<c>uom_conversion_factor.py: validate</c>).
    /// </summary>
    public void ValidateConversionFactor()
    {
        if (ConversionFactor <= 0)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Conversion Factor must be greater than zero.");
        }
    }

    /// <summary>
    /// Full UOM conversion factor validation per ERPNext PR #62336 (<c>uom_conversion_factor.py: validate</c>):
    /// rejects non-positive values, identical From/To UOMs, and duplicate pairs in either direction.
    /// </summary>
    public void Validate(IEnumerable<(Guid Id, string FromUom, string ToUom)>? existingConversionsInCategory = null)
    {
        ValidateConversionFactor();

        if (string.Equals(FromUom?.Trim(), ToUom?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "From UOM and To UOM must be different.");
        }

        if (existingConversionsInCategory == null)
            return;

        var from = FromUom?.Trim() ?? string.Empty;
        var to = ToUom?.Trim() ?? string.Empty;
        foreach (var existing in existingConversionsInCategory)
        {
            if (existing.Id == Id)
                continue;

            var exFrom = existing.FromUom?.Trim() ?? string.Empty;
            var exTo = existing.ToUom?.Trim() ?? string.Empty;
            var sameDirection = string.Equals(exFrom, from, StringComparison.OrdinalIgnoreCase)
                && string.Equals(exTo, to, StringComparison.OrdinalIgnoreCase);
            var reverseDirection = string.Equals(exFrom, to, StringComparison.OrdinalIgnoreCase)
                && string.Equals(exTo, from, StringComparison.OrdinalIgnoreCase);

            if (sameDirection || reverseDirection)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "A conversion factor already exists between these UOMs.");
            }
        }
    }
}
