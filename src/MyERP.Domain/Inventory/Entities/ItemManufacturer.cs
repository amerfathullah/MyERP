using System;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Inventory.Entities;

public class ItemManufacturer : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    public Guid ItemId { get; set; }
    public Guid ManufacturerId { get; set; }
    public string ManufacturerPartNo { get; private set; } = null!;
    public string? Description { get; set; }
    public bool IsDefault { get; set; }

    protected ItemManufacturer() { }

    public ItemManufacturer(Guid id, Guid companyId, Guid itemId, Guid manufacturerId, string manufacturerPartNo, bool isDefault = false)
        : base(id)
    {
        CompanyId = companyId;
        ItemId = itemId;
        ManufacturerId = manufacturerId;
        SetManufacturerPartNo(manufacturerPartNo);
        IsDefault = isDefault;
    }

    public void SetManufacturerPartNo(string partNo)
    {
        Check.NotNullOrWhiteSpace(partNo, nameof(partNo));
        if (partNo.Length > ItemManufacturerConsts.MaxManufacturerPartNoLength)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", nameof(ManufacturerPartNo))
                .WithData("maxLength", ItemManufacturerConsts.MaxManufacturerPartNoLength);
        }
        ManufacturerPartNo = partNo.Trim();
    }

    /// <summary>
    /// Keeps a buying transaction row's manufacturer part number in step with a changed manufacturer
    /// on save per ERPNext PR #70619 (commit 0370f8f535, <c>BuyingController.set_manufacturer_part_no</c>):
    /// when a saved row changes <paramref name="currentManufacturerId"/> while leaving
    /// <paramref name="currentPartNo"/> unchanged from <paramref name="savedPartNo"/>, and no
    /// <see cref="ItemManufacturer"/> mapping exists for <c>(itemId, currentManufacturerId, currentPartNo)</c>,
    /// fetches the new manufacturer's part number (falling back to <paramref name="currentPartNo"/> if none).
    /// </summary>
    public static string? ResolveBuyingRowPartNoOnSave(
        Guid itemId,
        Guid? currentManufacturerId,
        string? currentPartNo,
        Guid? savedManufacturerId,
        string? savedPartNo,
        Func<Guid, Guid, string?, bool> mappingExists,
        Func<Guid, Guid, string?> getDefaultPartNo)
    {
        if (!savedManufacturerId.HasValue
            || !currentManufacturerId.HasValue
            || currentManufacturerId.Value == Guid.Empty
            || currentManufacturerId == savedManufacturerId)
        {
            return currentPartNo;
        }

        if (!string.Equals(currentPartNo?.Trim(), savedPartNo?.Trim(), StringComparison.Ordinal))
        {
            return currentPartNo;
        }

        if (mappingExists(itemId, currentManufacturerId.Value, currentPartNo))
        {
            return currentPartNo;
        }

        var fetched = getDefaultPartNo(itemId, currentManufacturerId.Value);
        return string.IsNullOrWhiteSpace(fetched) ? currentPartNo : fetched.Trim();
    }
}
