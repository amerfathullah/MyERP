using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Settings;
using MyERP.Tax.Entities;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;
using Volo.Abp.Settings;

namespace MyERP.Tax.DomainServices;

/// <summary>
/// Centralized tax recalculation service extracted from inline AppService logic.
/// All invoice/order AppService SubmitAsync methods delegate here instead of
/// repeating the same TaxesAndTotalsService.Calculate() pattern.
/// Per ERPNext: server-side authoritative tax calculation on submit.
/// </summary>
public class TransactionTaxRecalculationService : DomainService
{
    private readonly TaxesAndTotalsService _taxService;
    private readonly IRepository<TransactionTaxRow, Guid> _taxRowRepo;
    private readonly ISettingProvider _settingProvider;

    public TransactionTaxRecalculationService(
        TaxesAndTotalsService taxService,
        IRepository<TransactionTaxRow, Guid> taxRowRepo,
        ISettingProvider settingProvider)
    {
        _taxService = taxService;
        _taxRowRepo = taxRowRepo;
        _settingProvider = settingProvider;
    }

    /// <summary>
    /// Recalculates taxes and totals for a document on submit.
    /// Returns the recalculated totals for the caller to apply to the entity.
    /// </summary>
    public async Task<RecalculatedTotals> RecalculateAsync(TaxRecalculationInput input)
    {
        // Fetch applicable tax rows for this document
        var taxRowQuery = await _taxRowRepo.GetQueryableAsync();
        var taxRows = taxRowQuery
            .Where(t => t.ParentType == input.DocumentType && t.ParentId == input.DocumentId)
            .OrderBy(t => t.RowIndex)
            .ToList();

        // Fallback cost center on tax rows if not set (ERPNext PR #49718 / commit b75940bf0e)
        if (input.CostCenterId.HasValue)
        {
            foreach (var taxRow in taxRows)
            {
                if (!taxRow.CostCenterId.HasValue)
                {
                    taxRow.CostCenterId = input.CostCenterId;
                }
            }
        }

        // Tax entered on the item rows has no tax row behind it. The cascade below only knows tax
        // rows, so it would reset that tax to zero.
        if (taxRows.Count == 0 && !input.Items.Any(i => i.MappedAdditionalDiscountAmount > 0))
            return CalculateFromItemRows(input);

        // Build transaction items for the calculator
        var transactionItems = input.Items.Select(i => new TransactionItem
        {
            ItemId = i.ItemId,
            Qty = i.Quantity,
            Rate = i.UnitPrice,
            NetAmount = i.Quantity * i.UnitPrice,
            ConversionFactor = i.ConversionFactor,
            RejectedQty = i.RejectedQty,
            BillsRejectedQuantity = i.BillsRejectedQuantity,
            AllowChargeOnRejectedQty = i.AllowChargeOnRejectedQty,
            MappedAdditionalDiscountAmount = i.MappedAdditionalDiscountAmount,
        }).ToList();

        // Run the tax cascade
        var roundRowWiseTax = await _settingProvider.IsTrueAsync(MyERPSettings.Accounts.RoundRowWiseTax);
        var calcResult = _taxService.Calculate(
            transactionItems,
            taxRows,
            input.ExchangeRate,
            input.DiscountAmount,
            input.IsDiscountOnGrandTotal ? "Grand Total" : "Net Total",
            roundRowWiseTax: roundRowWiseTax);

        if (input.DiscountAmount != 0m && input.IsDiscountOnGrandTotal)
        {
            // The cascade takes a Grand Total discount off the grand total only.
            var (net, tax) = DocumentDiscount.Apply(
                calcResult.NetTotal, calcResult.TotalTax, input.DiscountAmount, DocumentDiscount.OnGrandTotal);
            return ToTotals(net, tax, input.ExchangeRate);
        }

        return new RecalculatedTotals
        {
            NetTotal = calcResult.NetTotal,
            TaxAmount = calcResult.TotalTax,
            GrandTotal = calcResult.GrandTotal,
            BaseNetTotal = calcResult.BaseNetTotal,
            BaseTaxAmount = calcResult.BaseTotalTax,
            BaseGrandTotal = calcResult.BaseGrandTotal,
        };
    }

    /// <summary>Totals for a document whose tax, if any, is entered on the item rows.</summary>
    public static RecalculatedTotals CalculateFromItemRows(TaxRecalculationInput input)
    {
        var applyOn = input.IsDiscountOnGrandTotal ? DocumentDiscount.OnGrandTotal : DocumentDiscount.OnNetTotal;
        var net = input.Items.Sum(i => i.Quantity * i.UnitPrice);
        var tax = input.Items.Sum(i => i.TaxAmount);
        DocumentDiscount.EnsureWithinBase(input.DiscountAmount, DocumentDiscount.BaseAmount(net, tax, applyOn));

        (net, tax) = DocumentDiscount.Apply(net, tax, input.DiscountAmount, applyOn);
        return ToTotals(net, tax, input.ExchangeRate);
    }

    private static RecalculatedTotals ToTotals(decimal net, decimal tax, decimal exchangeRate) => new()
    {
        NetTotal = net,
        TaxAmount = tax,
        GrandTotal = net + tax,
        BaseNetTotal = net * exchangeRate,
        BaseTaxAmount = tax * exchangeRate,
        BaseGrandTotal = (net + tax) * exchangeRate,
    };

    /// <summary>
    /// Quick net total calculation without tax cascade (for documents without tax rows).
    /// </summary>
    public static RecalculatedTotals CalculateNetOnly(
        IReadOnlyList<TaxItemInput> items,
        decimal discountAmount,
        decimal exchangeRate)
    {
        var netTotal = items.Sum(i => i.Quantity * i.UnitPrice);
        var grandTotal = netTotal - discountAmount;

        return new RecalculatedTotals
        {
            NetTotal = netTotal,
            TaxAmount = 0,
            GrandTotal = grandTotal,
            BaseNetTotal = netTotal * exchangeRate,
            BaseTaxAmount = 0,
            BaseGrandTotal = grandTotal * exchangeRate,
        };
    }

    /// <summary>
    /// Builds missing document-level <c>On Net Total</c> 0%-rate tax rows implied by Item Tax Templates
    /// per ERPNext PR #68588 (<c>TransactionBase.add_taxes_from_item_tax_template</c>):
    /// sets <c>Description</c> from the tax account's <c>AccountName</c> so auto-added tax rows never
    /// fail description validation on save/submit.
    /// </summary>
    public static List<AutoAddedItemTaxRow> BuildMissingItemTaxTemplateRows(
        bool addTaxesFromItemTaxTemplate,
        IEnumerable<Guid>? existingTaxAccountIds,
        IEnumerable<(Guid TaxAccountId, string? AccountName)>? itemTaxTemplateHeads)
    {
        var added = new List<AutoAddedItemTaxRow>();
        if (!addTaxesFromItemTaxTemplate || itemTaxTemplateHeads == null)
            return added;

        var seen = new HashSet<Guid>(existingTaxAccountIds ?? Array.Empty<Guid>());
        foreach (var (taxAccountId, accountName) in itemTaxTemplateHeads)
        {
            if (taxAccountId == Guid.Empty || !seen.Add(taxAccountId))
                continue;

            var description = !string.IsNullOrWhiteSpace(accountName)
                ? accountName.Trim()
                : taxAccountId.ToString();

            added.Add(new AutoAddedItemTaxRow(
                TaxAccountId: taxAccountId,
                ChargeType: "On Net Total",
                Rate: 0m,
                Description: description));
        }

        return added;
    }
}

public readonly record struct AutoAddedItemTaxRow(
    Guid TaxAccountId,
    string ChargeType,
    decimal Rate,
    string Description);

// --- Supporting types ---

public class TaxRecalculationInput
{
    public string DocumentType { get; set; } = null!;
    public Guid DocumentId { get; set; }
    public Guid? CostCenterId { get; set; }
    public IReadOnlyList<TaxItemInput> Items { get; set; } = Array.Empty<TaxItemInput>();
    public decimal ExchangeRate { get; set; } = 1;
    public decimal DiscountAmount { get; set; }
    public bool IsDiscountOnGrandTotal { get; set; } = true;
}

public class TaxItemInput
{
    public Guid ItemId { get; set; }
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }

    /// <summary>Tax entered on the row itself. Used only when the document has no tax rows.</summary>
    public decimal TaxAmount { get; set; }
    public decimal ConversionFactor { get; set; } = 1m;
    public decimal RejectedQty { get; set; }
    public bool BillsRejectedQuantity { get; set; }
    public bool AllowChargeOnRejectedQty { get; set; } = true;
    public decimal MappedAdditionalDiscountAmount { get; set; }
}

public class RecalculatedTotals
{
    public decimal NetTotal { get; set; }
    public decimal TaxAmount { get; set; }
    public decimal GrandTotal { get; set; }
    public decimal BaseNetTotal { get; set; }
    public decimal BaseTaxAmount { get; set; }
    public decimal BaseGrandTotal { get; set; }
}
