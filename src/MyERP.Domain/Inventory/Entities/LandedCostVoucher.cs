using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Core;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Inventory.Entities;

/// <summary>
/// Landed Cost Voucher — distributes additional costs (freight, customs, insurance)
/// to purchase receipt items to adjust valuation. Supports qty-based, amount-based,
/// or manual distribution.
/// Maps to ERPNext stock/doctype/landed_cost_voucher.
/// </summary>
public class LandedCostVoucher : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    public string? VoucherNumber { get; set; }
    public DateTime PostingDate { get; set; }
    public LandedCostDistributionMethod DistributionMethod { get; set; } = LandedCostDistributionMethod.BasedOnAmount;
    public string? Notes { get; set; }

    public DocumentStatus Status { get; private set; } = DocumentStatus.Draft;

    public decimal TotalCharges => _charges.Sum(c => c.BaseAmount);
    public decimal TotalDistributedAmount => _items.Sum(i => i.ApplicableCharges);

    private readonly List<LandedCostItem> _items = new();
    public IReadOnlyList<LandedCostItem> Items => _items.AsReadOnly();

    private readonly List<LandedCostCharge> _charges = new();
    public IReadOnlyList<LandedCostCharge> Charges => _charges.AsReadOnly();

    protected LandedCostVoucher() { }

    public LandedCostVoucher(Guid id, Guid companyId, DateTime postingDate, Guid? tenantId = null)
        : base(id)
    {
        CompanyId = companyId;
        PostingDate = postingDate;
        TenantId = tenantId;
    }

    /// <summary>Empties a draft so its rows can be entered again.</summary>
    public void ClearRows()
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        _items.Clear();
        _charges.Clear();
    }

    public LandedCostItem AddItem(Guid receiptId, string receiptType, Guid itemId,
        decimal quantity, decimal amount, string? description = null, decimal applicableCharges = 0m)
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        var item = new LandedCostItem(Guid.NewGuid(), Id, receiptId, receiptType,
            itemId, quantity, amount, description)
        {
            ApplicableCharges = applicableCharges,
        };
        _items.Add(item);
        return item;
    }

    public void AddCharge(string description, Guid expenseAccountId, decimal amount,
        Guid? costCenterId = null, Guid? projectId = null, string? currencyCode = null, decimal exchangeRate = 1m)
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        if (amount <= 0)
            throw new ArgumentException("Charge amount must be positive.", nameof(amount));
        if (exchangeRate <= 0)
            throw new ArgumentException("Exchange rate must be positive.", nameof(exchangeRate));

        _charges.Add(new LandedCostCharge(Guid.NewGuid(), Id, description, expenseAccountId, amount)
        {
            CostCenterId = costCenterId,
            ProjectId = projectId,
            CurrencyCode = currencyCode,
            ExchangeRate = exchangeRate,
        });
    }

    /// <summary>
    /// Distributes total charges across receipt items based on the configured method.
    /// </summary>
    public void DistributeCharges()
    {
        if (!_items.Any() || !_charges.Any()) return;

        var totalChargeAmount = TotalCharges;

        switch (DistributionMethod)
        {
            case LandedCostDistributionMethod.BasedOnQuantity:
                var totalQty = Math.Round(_items.Sum(i => i.Quantity), 4);
                if (totalQty == 0)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", "Total Quantity of all items is zero. Set 'Distribute Charges Based On' to Amount.");
                }
                foreach (var item in _items)
                    item.ApplicableCharges = Math.Round(totalChargeAmount * item.Quantity / totalQty, 2);
                break;

            case LandedCostDistributionMethod.BasedOnAmount:
                var totalAmt = Math.Round(_items.Sum(i => i.Amount), 2);
                if (totalAmt == 0)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", "Total Amount of all items is zero. Set 'Distribute Charges Based On' to Qty.");
                }
                foreach (var item in _items)
                    item.ApplicableCharges = Math.Round(totalChargeAmount * item.Amount / totalAmt, 2);
                break;

            case LandedCostDistributionMethod.Manual:
                // Manual: ApplicableCharges already set by user
                return;
        }

        // Error diffusion: absorb rounding remainder only across rows whose basis has the same sign
        // as the basis total (ERPNext PR #61434 / commit 0dbddd4c10)
        var diff = Math.Round(totalChargeAmount - _items.Sum(i => i.ApplicableCharges), 2);
        if (diff != 0 && _items.Any())
        {
            decimal basisSign = DistributionMethod == LandedCostDistributionMethod.BasedOnQuantity
                ? (_items.Sum(i => i.Quantity) < 0 ? -1m : 1m)
                : (_items.Sum(i => i.Amount) < 0 ? -1m : 1m);

            var rowsToAdjust = _items
                .Where(i => (DistributionMethod == LandedCostDistributionMethod.BasedOnQuantity ? i.Quantity : i.Amount) * basisSign > 0)
                .ToList();

            if (rowsToAdjust.Count > 0)
            {
                var step = 0.01m * (diff < 0 ? -1m : 1m);
                var steps = (int)Math.Round(Math.Abs(diff) * 100m);
                for (var i = 0; i < steps; i++)
                {
                    var row = rowsToAdjust[(rowsToAdjust.Count - 1) - (i % rowsToAdjust.Count)];
                    row.ApplicableCharges = Math.Round(row.ApplicableCharges + step, 2);
                }
            }
        }
    }

    /// <summary>
    /// Validates that each item's ApplicableCharges sign matches the expected sign from the total charges
    /// and row basis (ERPNext PR #61434 / commit 0dbddd4c10).
    /// </summary>
    public void ValidateChargesFollowTotalSign()
    {
        if (!_items.Any() || !_charges.Any()) return;

        var totalSign = TotalCharges < 0 ? -1m : 1m;
        var basisTotal = DistributionMethod == LandedCostDistributionMethod.BasedOnQuantity
            ? _items.Sum(i => i.Quantity)
            : _items.Sum(i => i.Amount);
        var basisSign = basisTotal < 0 ? -1m : 1m;

        for (var idx = 0; idx < _items.Count; idx++)
        {
            var item = _items[idx];
            if (item.ApplicableCharges == 0m) continue;

            decimal expectedSign;
            if (DistributionMethod == LandedCostDistributionMethod.Manual)
            {
                expectedSign = totalSign;
            }
            else
            {
                var rowBasis = DistributionMethod == LandedCostDistributionMethod.BasedOnQuantity
                    ? item.Quantity
                    : item.Amount;
                if (rowBasis == 0m)
                {
                    var basisLabel = DistributionMethod == LandedCostDistributionMethod.BasedOnQuantity ? "Quantity" : "Amount";
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Row #{idx + 1}: Cannot allocate landed cost when {basisLabel} is zero.");
                }
                expectedSign = (rowBasis * basisSign > 0) ? totalSign : -totalSign;
            }

            if (item.ApplicableCharges * expectedSign < 0)
            {
                var signLabel = expectedSign < 0 ? "negative" : "positive";
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Row #{idx + 1}: Applicable Charges must be {signLabel} ({item.ApplicableCharges:N2}).");
            }
        }
    }

    public void Submit()
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        if (!_items.Any())
            throw new BusinessException(MyERPDomainErrorCodes.LandedCostHasNoItems);
        if (!_charges.Any())
            throw new BusinessException(MyERPDomainErrorCodes.LandedCostHasNoCharges);

        DistributeCharges();
        ValidateChargesFollowTotalSign();

        // Validate total distributed matches total charges (within tolerance)
        var tolerance = 2.0m / (decimal)Math.Pow(10, 2); // currency precision = 2
        if (Math.Abs(TotalDistributedAmount - TotalCharges) > tolerance)
            throw new BusinessException(MyERPDomainErrorCodes.LandedCostDistributionMismatch);

        Status = DocumentStatus.Submitted;
    }

    public void Cancel()
    {
        if (Status != DocumentStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = DocumentStatus.Cancelled;
    }

    /// <summary>
    /// Filters Subcontracting Receipt rows for a Landed Cost Voucher so landed cost is spread over
    /// Finished Goods only, excluding secondary items (<c>SecondaryItemType</c> or <c>ValuationType</c> set)
    /// per ERPNext commit 42258d5660 (<c>get_pr_items</c> in <c>landed_cost_voucher.py</c>).
    /// </summary>
    public static List<Purchasing.Entities.SubcontractingReceiptItem> FilterEligibleSubcontractingReceiptItems(
        IEnumerable<Purchasing.Entities.SubcontractingReceiptItem>? receiptItems)
    {
        if (receiptItems == null)
        {
            return new List<Purchasing.Entities.SubcontractingReceiptItem>();
        }

        return receiptItems
            .Where(i => string.IsNullOrWhiteSpace(i.SecondaryItemType) && !i.ValuationType.HasValue)
            .ToList();
    }

    /// <summary>
    /// Resolves the distinct Project IDs whose purchase cost must be refreshed when a Landed Cost Voucher
    /// updates claimed landed cost on its vendor Purchase Invoices (including projects on return invoices
    /// against those vendor invoices, and falling back from row project to invoice header project)
    /// per ERPNext commit b2bf715e2d (<c>update_project_purchase_cost</c> in <c>landed_cost_voucher.py</c>).
    /// </summary>
    public static HashSet<Guid> ResolveAffectedProjectIdsForVendorInvoices(
        IReadOnlyCollection<Guid> vendorInvoiceIds,
        IEnumerable<(Guid InvoiceId, Guid? ReturnAgainstInvoiceId, Guid? HeaderProjectId, IEnumerable<Guid?> RowProjectIds)>? allInvoices)
    {
        var projects = new HashSet<Guid>();
        if (vendorInvoiceIds == null || vendorInvoiceIds.Count == 0 || allInvoices == null)
        {
            return projects;
        }

        var vendorSet = vendorInvoiceIds.ToHashSet();
        foreach (var inv in allInvoices)
        {
            var isMatched = vendorSet.Contains(inv.InvoiceId)
                || (inv.ReturnAgainstInvoiceId.HasValue && vendorSet.Contains(inv.ReturnAgainstInvoiceId.Value));
            if (!isMatched)
            {
                continue;
            }

            if (inv.RowProjectIds != null)
            {
                foreach (var rowProj in inv.RowProjectIds)
                {
                    var effective = (rowProj.HasValue && rowProj.Value != Guid.Empty)
                        ? rowProj
                        : ((inv.HeaderProjectId.HasValue && inv.HeaderProjectId.Value != Guid.Empty) ? inv.HeaderProjectId : null);
                    if (effective.HasValue)
                    {
                        projects.Add(effective.Value);
                    }
                }
            }
        }

        return projects;
    }

    /// <summary>
    /// Filters Subcontracting Receipt rows eligible for Landed Cost Voucher allocation per ERPNext PR #67399
    /// (<c>landed_cost_voucher.py: get_pr_items</c>):
    /// spreads landed costs across Finished Good rows only, excluding secondary item rows
    /// (<c>SecondaryItemType</c> or <c>ValuationType</c> set) because secondary items take their share from the finished good.
    /// </summary>
    public static List<T> FilterSubcontractingReceiptItemsForLandedCost<T>(
        IEnumerable<T>? receiptItems,
        Func<T, string?> getSecondaryItemType,
        Func<T, Manufacturing.SecondaryItemValuationType?> getValuationType)
    {
        if (receiptItems == null)
        {
            return new List<T>();
        }

        return receiptItems
            .Where(item => string.IsNullOrWhiteSpace(getSecondaryItemType(item)) && !getValuationType(item).HasValue)
            .ToList();
    }

    private static readonly HashSet<string> SupportedReceiptDocumentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Purchase Receipt",
        "PurchaseReceipt",
        "Purchase Invoice",
        "PurchaseInvoice",
        "Subcontracting Receipt",
        "SubcontractingReceipt",
        "Stock Entry",
        "StockEntry",
    };

    /// <summary>
    /// Validates that <paramref name="receiptDocumentType"/> is a supported Landed Cost receipt type and
    /// that the caller holds read permission on the target receipt document per ERPNext PR #65857
    /// (<c>landed_cost_voucher.py: check_receipt_document_access</c> &amp; <c>get_items_from_purchase_receipts</c>).
    /// </summary>
    public static void ValidateReceiptDocumentAccess(
        string? receiptDocumentType,
        string? receiptDocument,
        bool hasReceiptReadPermission)
    {
        if (string.IsNullOrWhiteSpace(receiptDocumentType)
            || !SupportedReceiptDocumentTypes.Contains(receiptDocumentType.Trim()))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("receiptDocumentType", receiptDocumentType ?? string.Empty)
                .WithData("detail", $"Receipt Document Type {receiptDocumentType} is not supported");
        }

        if (!hasReceiptReadPermission)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("receiptDocumentType", receiptDocumentType.Trim())
                .WithData("receiptDocument", receiptDocument ?? string.Empty)
                .WithData("detail", $"Not permitted to read {receiptDocumentType.Trim()} {receiptDocument}.");
        }
    }

    /// <summary>
    /// Applies Purchase Invoice company user permissions to Landed Cost Voucher vendor invoice search
    /// results per ERPNext PR #65799 (<c>landed_cost_voucher.py: get_vendor_invoices</c>).
    /// </summary>
    public static IReadOnlyList<(Guid InvoiceId, Guid CompanyId, string InvoiceNumber)> FilterVendorInvoicesByUserPermissions(
        IEnumerable<(Guid InvoiceId, Guid CompanyId, string InvoiceNumber)>? vendorInvoices,
        Guid? requestedCompanyId,
        IReadOnlySet<Guid>? allowedCompanyIds)
    {
        if (vendorInvoices == null)
        {
            return Array.Empty<(Guid InvoiceId, Guid CompanyId, string InvoiceNumber)>();
        }

        var query = vendorInvoices;
        if (requestedCompanyId.HasValue)
        {
            query = query.Where(v => v.CompanyId == requestedCompanyId.Value);
        }

        if (allowedCompanyIds != null)
        {
            query = query.Where(v => allowedCompanyIds.Contains(v.CompanyId));
        }

        return query.ToList();
    }

    /// <summary>
    /// Resolves a Landed Cost Voucher vendor-invoice row's claimed amount on save per
    /// ERPNext PR #70602 (commit 15ced6507f, <c>LandedCostVoucher.set_vendor_invoice_amounts</c>):
    /// claims the unclaimed remainder on the Purchase Invoice when the row amount is zero/blank OR
    /// carries a stale amount left over from a changed vendor invoice.
    /// </summary>
    public static decimal ResolveVendorInvoiceAmountOnSave(
        Guid vendorInvoiceId,
        decimal currentAmount,
        Guid? savedVendorInvoiceId,
        decimal? savedAmount,
        Func<Guid, decimal> getUnclaimedAmount)
    {
        if (vendorInvoiceId == Guid.Empty)
        {
            return currentAmount;
        }

        var isStaleFromPreviousInvoice = savedVendorInvoiceId.HasValue
            && savedVendorInvoiceId.Value != vendorInvoiceId
            && savedAmount.HasValue
            && savedAmount.Value == currentAmount;

        if (currentAmount <= 0m || isStaleFromPreviousInvoice)
        {
            return getUnclaimedAmount(vendorInvoiceId);
        }

        return currentAmount;
    }

    /// <summary>
    /// Aggregates submitted Landed Cost Voucher charges and fallback cost center by receipt item row ID
    /// in a single pass per ERPNext PR #69852 (<c>landed_cost_voucher.py: get_landed_cost_by_receipt_row</c>),
    /// avoiding per-row aggregate queries when updating receipt landed cost amounts.
    /// </summary>
    public static Dictionary<Guid, LandedCostReceiptRowSummary> AggregateLandedCostByReceiptRow(
        IEnumerable<LandedCostRowAllocation>? submittedRows)
    {
        var totals = new Dictionary<Guid, LandedCostReceiptRowSummary>();
        if (submittedRows == null)
        {
            return totals;
        }

        foreach (var row in submittedRows)
        {
            if (!row.IsSubmitted)
            {
                continue;
            }

            if (totals.TryGetValue(row.ReceiptItemId, out var existing))
            {
                totals[row.ReceiptItemId] = new LandedCostReceiptRowSummary(
                    existing.ApplicableCharges + row.ApplicableCharges,
                    existing.CostCenterId ?? row.CostCenterId);
            }
            else
            {
                totals[row.ReceiptItemId] = new LandedCostReceiptRowSummary(
                    row.ApplicableCharges,
                    row.CostCenterId);
            }
        }

        return totals;
    }
}

public readonly record struct LandedCostRowAllocation(
    Guid ReceiptItemId,
    decimal ApplicableCharges,
    Guid? CostCenterId = null,
    bool IsSubmitted = true);

public readonly record struct LandedCostReceiptRowSummary(
    decimal ApplicableCharges,
    Guid? CostCenterId);
