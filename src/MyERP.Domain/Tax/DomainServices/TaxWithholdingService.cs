using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Tax.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Tax.DomainServices;

/// <summary>
/// Tax Withholding Service — calculates and manages withholding tax (TDS/WHT).
/// Per Malaysia: Section 107A withholding on payments to non-resident suppliers.
///
/// Per ERPNext tax-rules-templates.instructions.md:
/// - Dual-threshold logic: single_threshold per invoice + cumulative_threshold per FY
/// - LDC (Lower Deduction Certificate) support with utilization tracking
/// - "Once deducted, always deducted" rule: once TDS applied in an FY,
///   all subsequent invoices for the same party+category must also have TDS
/// - FIFO deque matching for under/over withheld reconciliation
/// - Tax on excess: only tax amount above threshold when flag set
/// - Per-item proportional allocation of TDS across invoice lines
/// </summary>
public class TaxWithholdingService : DomainService
{
    private readonly IRepository<TaxWithholdingEntry, Guid> _entryRepository;
    private readonly IRepository<LowerDeductionCertificate, Guid> _ldcRepository;

    public TaxWithholdingService(
        IRepository<TaxWithholdingEntry, Guid> entryRepository,
        IRepository<LowerDeductionCertificate, Guid> ldcRepository)
    {
        _entryRepository = entryRepository;
        _ldcRepository = ldcRepository;
    }

    /// <summary>
    /// Calculate withholding tax for a purchase transaction.
    ///
    /// Algorithm:
    /// 1. Get cumulative invoiced amount for supplier in fiscal year
    /// 2. Add current invoice amount
    /// 3. Determine if single or cumulative threshold is exceeded
    /// 4. Check "once deducted" rule (any prior settled/over-withheld entry)
    /// 5. Apply LDC if available (reduced rate, capped by utilization)
    /// 6. Calculate taxable amount (full or excess-only based on flag)
    /// 7. Subtract already-deducted TDS from previous invoices
    /// </summary>
    public TaxWithholdingResult CalculateWithholding(
        decimal currentInvoiceNetTotal,
        decimal cumulativeInvoicedInFY,
        decimal standardRate,
        decimal singleThreshold,
        decimal cumulativeThreshold,
        bool taxOnExcessAmount,
        decimal previouslyDeductedTDS,
        LdcDetails? ldc = null)
    {
        var totalAmount = cumulativeInvoicedInFY + currentInvoiceNetTotal;

        // Determine if threshold is crossed.
        // When both single and cumulative thresholds are disabled (<= 0) — including the
        // "once deducted, always deducted" path — every positive invoice crosses threshold.
        var noThresholdConfigured = singleThreshold <= 0 && cumulativeThreshold <= 0;
        var singleExceeded = singleThreshold > 0 && currentInvoiceNetTotal > singleThreshold;
        var cumulativeExceeded = cumulativeThreshold > 0 && totalAmount > cumulativeThreshold;

        if (!noThresholdConfigured && !singleExceeded && !cumulativeExceeded)
        {
            return new TaxWithholdingResult
            {
                ThresholdCrossed = false,
                TaxableAmount = 0,
                WithheldAmount = 0,
                EffectiveRate = 0,
                Status = "Under Withheld",
            };
        }

        if (currentInvoiceNetTotal <= 0)
        {
            return new TaxWithholdingResult
            {
                ThresholdCrossed = false,
                TaxableAmount = 0,
                WithheldAmount = 0,
                EffectiveRate = 0,
                Status = "Under Withheld",
            };
        }

        // Calculate taxable amount
        decimal taxableAmount;
        if (taxOnExcessAmount && cumulativeExceeded)
        {
            // Only tax the excess above the cumulative threshold
            taxableAmount = totalAmount - cumulativeThreshold;
        }
        else
        {
            taxableAmount = currentInvoiceNetTotal;
        }

        // Apply LDC if available
        var effectiveRate = standardRate;
        string? ldcCertificate = null;
        if (ldc != null && ldc.UnutilizedAmount > 0)
        {
            effectiveRate = ldc.LdcRate;
            ldcCertificate = ldc.CertificateNumber;
            // Cap taxable amount by LDC unutilized amount
            taxableAmount = Math.Min(taxableAmount, ldc.UnutilizedAmount);
        }

        // Calculate TDS amount
        var tdsAmount = Math.Round(taxableAmount * effectiveRate / 100m, 2);

        // Subtract already-deducted TDS
        tdsAmount = Math.Max(0, tdsAmount - previouslyDeductedTDS);

        return new TaxWithholdingResult
        {
            ThresholdCrossed = true,
            TaxableAmount = taxableAmount,
            WithheldAmount = tdsAmount,
            EffectiveRate = effectiveRate,
            HasLDC = ldc != null && ldc.UnutilizedAmount > 0,
            LdcCertificate = ldcCertificate,
            Status = tdsAmount > 0 ? "Over Withheld" : "Under Withheld",
        };
    }

    /// <summary>
    /// Check the "once deducted, always deducted" rule.
    /// If ANY historical TaxWithholdingEntry for this (party, category, fiscal year)
    /// has been settled or over-withheld, threshold is considered always crossed.
    /// </summary>
    public async Task<bool> HasHistoricalWithholdingAsync(
        Guid partyId, string? taxCategory, DateTime fiscalYearStart, DateTime fiscalYearEnd)
    {
        var fyStart = fiscalYearStart.Date;
        var fyEndExclusive = fiscalYearEnd.Date == DateTime.MaxValue.Date
            ? DateTime.MaxValue
            : fiscalYearEnd.Date.AddDays(1);
        var query = await _entryRepository.GetQueryableAsync();
        return query.Any(e =>
            e.PartyId == partyId
            && e.TaxCategory == taxCategory
            && e.PostingDate >= fyStart
            && e.PostingDate < fyEndExclusive
            && (e.Status == Core.DocumentStatus.Submitted || e.WithheldAmount > 0));
    }

    /// <summary>
    /// Get cumulative invoiced amount for a supplier in the current fiscal year.
    /// Used for cumulative threshold checking.
    /// </summary>
    public async Task<decimal> GetCumulativeInvoicedAsync(
        Guid partyId, DateTime fiscalYearStart, DateTime fiscalYearEnd)
    {
        var fyStart = fiscalYearStart.Date;
        var fyEndExclusive = fiscalYearEnd.Date == DateTime.MaxValue.Date
            ? DateTime.MaxValue
            : fiscalYearEnd.Date.AddDays(1);
        var query = await _entryRepository.GetQueryableAsync();
        return query
            .Where(e => e.PartyId == partyId
                     && e.PostingDate >= fyStart
                     && e.PostingDate < fyEndExclusive
                     && e.Status != Core.DocumentStatus.Cancelled)
            .Sum(e => e.TaxableAmount);
    }

    /// <summary>
    /// Get previously deducted TDS for a supplier in the current fiscal year.
    /// Subtracted from the calculated TDS to avoid double deduction.
    /// </summary>
    public async Task<decimal> GetPreviouslyDeductedAsync(
        Guid partyId, DateTime fiscalYearStart, DateTime fiscalYearEnd)
    {
        var fyStart = fiscalYearStart.Date;
        var fyEndExclusive = fiscalYearEnd.Date == DateTime.MaxValue.Date
            ? DateTime.MaxValue
            : fiscalYearEnd.Date.AddDays(1);
        var query = await _entryRepository.GetQueryableAsync();
        return query
            .Where(e => e.PartyId == partyId
                     && e.PostingDate >= fyStart
                     && e.PostingDate < fyEndExclusive
                     && e.Status != Core.DocumentStatus.Cancelled
                     && e.WithheldAmount > 0)
            .Sum(e => e.WithheldAmount);
    }

    /// <summary>
    /// Get LDC details for a supplier if a valid certificate exists for the given company,
    /// tax withholding category, and posting date. Returns null if no valid LDC found or if
    /// fully utilized. Mirrors ERPNext's get_ldc_details()/get_valid_ldc_records(): matched by
    /// valid_from &lt;= postingDate &lt;= valid_upto, same company + category + supplier.
    /// Utilization = SUM(TaxableAmount) of non-cancelled TaxWithholdingEntry rows that already
    /// applied this same certificate (entries store the certificate number they used).
    /// </summary>
    public async Task<LdcDetails?> GetLdcDetailsAsync(
        Guid companyId, Guid supplierId, Guid taxWithholdingCategoryId, DateTime postingDate)
    {
        var postingDay = postingDate.Date;
        var nextDay = postingDay == DateTime.MaxValue.Date ? DateTime.MaxValue : postingDay.AddDays(1);
        var ldcQuery = await _ldcRepository.GetQueryableAsync();
        var ldc = ldcQuery.FirstOrDefault(l =>
            l.CompanyId == companyId
            && l.SupplierId == supplierId
            && l.TaxWithholdingCategoryId == taxWithholdingCategoryId
            && l.ValidFrom < nextDay && l.ValidUpto >= postingDay);

        if (ldc == null) return null;

        var entryQuery = await _entryRepository.GetQueryableAsync();
        var utilized = entryQuery
            .Where(e => e.CertificateNumber == ldc.CertificateNumber && e.Status != Core.DocumentStatus.Cancelled)
            .Sum(e => (decimal?)e.TaxableAmount) ?? 0m;

        var unutilizedAmount = ldc.CertificateLimit - utilized;
        if (unutilizedAmount <= 0) return null;

        return new LdcDetails
        {
            CertificateNumber = ldc.CertificateNumber,
            LdcRate = ldc.Rate,
            UnutilizedAmount = unutilizedAmount,
        };
    }

    /// <summary>
    /// Create a TaxWithholdingEntry from a calculation result.
    /// </summary>
    public async Task<TaxWithholdingEntry> CreateEntryAsync(
        Guid companyId, Guid partyId,
        string voucherType, Guid voucherId,
        Guid taxAccountId,
        TaxWithholdingResult result,
        DateTime postingDate,
        string? taxCategory = null,
        Guid? tenantId = null)
    {
        var entry = new TaxWithholdingEntry(
            GuidGenerator.Create(), companyId, partyId,
            voucherType, voucherId, taxAccountId,
            result.EffectiveRate, result.TaxableAmount,
            postingDate, tenantId);

        entry.TaxCategory = taxCategory;

        if (result.HasLDC && result.LdcCertificate != null)
            entry.ApplyLDC(result.EffectiveRate, result.LdcCertificate);

        entry.Submit();
        await _entryRepository.InsertAsync(entry);
        return entry;
    }

    /// <summary>
    /// Cancels all submitted TaxWithholdingEntry records linked to a cancelled source voucher
    /// (e.g., PurchaseInvoice) so cancelled vouchers do not remain in FY cumulative totals,
    /// previously-deducted tax calculations, or LDC utilization tracking.
    /// </summary>
    public virtual async Task CancelEntriesForVoucherAsync(string voucherType, Guid voucherId)
    {
        var entries = await _entryRepository.GetListAsync(
            e => e.VoucherType == voucherType
              && e.VoucherId == voucherId
              && e.Status == Core.DocumentStatus.Submitted);

        if (entries == null || entries.Count == 0)
            return;

        foreach (var entry in entries)
        {
            entry.Cancel();
            await _entryRepository.UpdateAsync(entry, autoSave: true);
        }
    }

    /// <summary>
    /// Distribute TDS proportionally across invoice items.
    /// Per ERPNext: item_proportion = item_net_amount / total_net_amount
    /// Each item gets: item_tds = total_tds × item_proportion
    /// </summary>
    public static Dictionary<Guid, decimal> DistributeTdsAcrossItems(
        decimal totalTds,
        IReadOnlyList<(Guid ItemId, decimal NetAmount)> items)
    {
        var result = new Dictionary<Guid, decimal>();
        var totalNet = items.Sum(i => i.NetAmount);
        if (totalNet == 0) return result;

        decimal allocated = 0;
        for (int i = 0; i < items.Count; i++)
        {
            if (i == items.Count - 1)
            {
                // Last item absorbs rounding difference
                result[items[i].ItemId] = totalTds - allocated;
            }
            else
            {
                var proportion = items[i].NetAmount / totalNet;
                var itemTds = Math.Round(totalTds * proportion, 2);
                result[items[i].ItemId] = itemTds;
                allocated += itemTds;
            }
        }

        return result;
    }

    /// <summary>
    /// Determines whether tax withholding (<c>apply_tds</c>) should default to enabled on a newly created
    /// or mapped Purchase Invoice (e.g. from Purchase Order or Purchase Receipt) per ERPNext PR #68477.
    /// Returns true during initial load/mapping (<paramref name="forValidate"/> = false) whenever the
    /// supplier carries a Tax Withholding Category or Tax Withholding Group so the flag stays ticked on load.
    /// </summary>
    public static bool ShouldApplyTaxWithholdingByDefault(
        string? supplierTaxWithholdingCategory,
        string? supplierTaxWithholdingGroup,
        bool forValidate = false)
    {
        if (forValidate)
            return false;

        return !string.IsNullOrWhiteSpace(supplierTaxWithholdingCategory)
            || !string.IsNullOrWhiteSpace(supplierTaxWithholdingGroup);
    }

    /// <summary>
    /// Reconciles Tax Withholding (TDS) rows on a Debit Note or Credit Note Journal Entry on save
    /// per ERPNext PR #69351 (<c>JournalTaxWithholding.update_tax_rows</c> / <c>_remove_tds_rows</c>):
    /// - When <paramref name="applyTds"/> is false, <paramref name="taxWithholdingCategory"/> is blank,
    ///   <paramref name="voucherType"/> is not Debit Note / Credit Note, or no non-zero TDS amount is due,
    ///   restores any previously withheld TDS row credit back to the party row and removes stale TDS rows.
    /// - When TDS is due, resets existing TDS rows first, applies the current TDS amounts, and deducts
    ///   them from the party row.
    /// </summary>
    public static List<JournalTdsRow> ReconcileJournalTdsRows(
        bool applyTds,
        string? taxWithholdingCategory,
        string voucherType,
        IReadOnlyList<JournalTdsRow> existingRows,
        IReadOnlyDictionary<Guid, decimal>? calculatedTdsByAccount)
    {
        var rows = existingRows.Select(r => r with { }).ToList();
        var partyRow = rows.FirstOrDefault(r => r.IsPartyRow);
        var isEligibleVoucher = string.Equals(voucherType, "Debit Note", StringComparison.OrdinalIgnoreCase)
            || string.Equals(voucherType, "Credit Note", StringComparison.OrdinalIgnoreCase);

        void ResetExistingTds()
        {
            if (partyRow == null) return;
            var priorTdsTotal = rows.Where(r => r.IsTaxWithholdingRow).Sum(r => r.Credit);
            if (priorTdsTotal == 0m) return;
            var idx = rows.IndexOf(partyRow);
            partyRow = partyRow.Credit > 0m
                ? partyRow with { Credit = partyRow.Credit + priorTdsTotal }
                : partyRow with { Debit = partyRow.Debit + priorTdsTotal };
            rows[idx] = partyRow;
        }

        void RemoveAllTdsRows()
        {
            rows.RemoveAll(r => r.IsTaxWithholdingRow);
        }

        if (!applyTds || !isEligibleVoucher || string.IsNullOrWhiteSpace(taxWithholdingCategory))
        {
            if (partyRow != null && rows.Any(r => r.IsTaxWithholdingRow))
            {
                ResetExistingTds();
                RemoveAllTdsRows();
            }
            return rows;
        }

        if (rows.Count(r => r.IsPartyRow) > 1)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Cannot apply TDS against multiple parties in one entry");
        }

        ResetExistingTds();
        RemoveAllTdsRows();

        var dueEntries = (calculatedTdsByAccount ?? new Dictionary<Guid, decimal>())
            .Where(kv => kv.Value != 0m)
            .ToList();

        if (dueEntries.Count == 0 || partyRow == null)
        {
            return rows;
        }

        foreach (var (accountId, taxAmount) in dueEntries)
        {
            rows.Add(new JournalTdsRow(accountId, Debit: 0m, Credit: taxAmount, IsPartyRow: false, IsTaxWithholdingRow: true));
            var idx = rows.IndexOf(partyRow);
            partyRow = partyRow.Credit > 0m
                ? partyRow with { Credit = partyRow.Credit - taxAmount }
                : partyRow with { Debit = partyRow.Debit - taxAmount };
            rows[idx] = partyRow;
        }

        return rows;
    }

    /// <summary>
    /// Refuses cancelling a document that withheld tax for a different taxable document when a submitted
    /// return against that taxable document already reversed the withheld tax for the same category.
    /// Per ERPNext PR #69350 (<c>TaxWithholdingEntry._validate_no_return_reversed_tax</c>).
    /// </summary>
    public static void ValidateNoReturnReversedTaxOnCancel(
        bool isTaxableDifferent,
        decimal withholdingAmount,
        string withholdingDoctype,
        string withholdingName,
        string taxableDoctype,
        string taxableName,
        string? taxWithholdingCategory,
        IEnumerable<(string ReturnDocumentName, string? TaxWithholdingCategory, decimal WithholdingAmount, bool IsSubmitted)>? returnTaxEntries)
    {
        if (!isTaxableDifferent || withholdingAmount == 0m || returnTaxEntries == null)
        {
            return;
        }

        var reversedIn = returnTaxEntries
            .Where(e => e.IsSubmitted
                && e.WithholdingAmount != 0m
                && string.Equals(e.TaxWithholdingCategory, taxWithholdingCategory, StringComparison.OrdinalIgnoreCase))
            .Select(e => e.ReturnDocumentName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (reversedIn.Count == 0)
        {
            return;
        }

        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
            .WithData(
                "detail",
                $"Cannot cancel {withholdingDoctype} {withholdingName} because it withheld tax for {taxableDoctype} {taxableName}, and the return {string.Join(", ", reversedIn)} reversed that tax. Cancel the return first.");
    }

    /// <summary>
    /// Computes the Journal Entry TDS taxable base per ERPNext PR #69352
    /// (<c>JournalTaxWithholding</c>): excludes <c>"Tax"</c> accounts, the party account, and
    /// withholding rows, while keeping <c>"Chargeable"</c> expense accounts (e.g. Freight, Marketing).
    /// </summary>
    public static decimal CalculateJournalTdsBase(
        IEnumerable<(Guid AccountId, string? AccountType, decimal ReverseAmount, decimal PartyAmount, bool IsTaxWithholdingAccount)> rows,
        Guid partyAccountId,
        int precision = 2)
    {
        if (rows == null)
            return 0m;

        var total = rows
            .Where(d => !string.Equals(d.AccountType, "Tax", StringComparison.OrdinalIgnoreCase)
                        && d.AccountId != partyAccountId
                        && !d.IsTaxWithholdingAccount)
            .Sum(d => d.ReverseAmount - d.PartyAmount);

        return Math.Round(total, precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Sums item tax additions for the TDS Gross Total base per ERPNext PR #69353
    /// (<c>TaxWithholdingController</c>): excludes withholding rows AND <c>"Valuation"</c>-category
    /// charges because valuation charges are not billed by the party.
    /// </summary>
    public static decimal CalculateGrossTotalTaxAddition(
        IEnumerable<(decimal TaxAmount, string? TaxCategory, bool IsTaxWithholdingAccount)> taxRows,
        int precision = 2)
    {
        if (taxRows == null)
            return 0m;

        var total = 0m;
        foreach (var row in taxRows)
        {
            if (row.IsTaxWithholdingAccount)
                continue;

            if (string.Equals(row.TaxCategory, "Valuation", StringComparison.OrdinalIgnoreCase))
                continue;

            total = Math.Round(total + row.TaxAmount, precision, MidpointRounding.AwayFromZero);
        }

        return total;
    }

    /// <summary>
    /// Recalculates a Tax Withholding Entry's <c>withholding_amount</c> when <c>taxable_amount</c>
    /// or <c>tax_rate</c> is edited on Payment Entry or invoice forms per ERPNext PR #60438
    /// (<c>erpnext.utils.set_withholding_amount</c>): rounds to 0 decimals when
    /// <paramref name="roundOffTaxAmount"/> is enabled on the Tax Withholding Category, else currency precision.
    /// </summary>
    public static decimal CalculateEditedWithholdingAmount(
        decimal taxableAmount,
        decimal taxRate,
        bool roundOffTaxAmount,
        int currencyPrecision = 2)
    {
        var digits = roundOffTaxAmount ? 0 : Math.Max(0, currencyPrecision);
        return Math.Round(taxableAmount * taxRate / 100m, digits, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Computes the transaction-currency and fixed company-currency (base) tax withholding amounts on
    /// a foreign-currency invoice per ERPNext commit 6b7584b229 (<c>tax_withholding_entry.py</c>):
    /// preserves the exact company-currency <paramref name="withholdingBaseAmount"/> as
    /// <c>FixedBaseTaxAmount</c> instead of recomputing <c>TransactionTaxAmount * ExchangeRate</c>
    /// (which would drift due to rounding when <paramref name="exchangeRate"/> != 1).
    /// </summary>
    public static (decimal TransactionTaxAmount, decimal FixedBaseTaxAmount) ResolveForeignCurrencyWithholdingAmounts(
        decimal withholdingBaseAmount,
        decimal exchangeRate,
        int precision = 2)
    {
        var fixedBase = Math.Round(withholdingBaseAmount, precision, MidpointRounding.AwayFromZero);
        var rate = exchangeRate > 0m ? exchangeRate : 1m;
        var txAmount = rate == 1m
            ? fixedBase
            : Math.Round(fixedBase / rate, precision, MidpointRounding.AwayFromZero);
        return (txAmount, fixedBase);
    }

    /// <summary>
    /// Resolves the conversion rate used when writing tax withholding rows onto a voucher
    /// per ERPNext PR #71695 (<c>PaymentTaxWithholding.get_tax_row_conversion_rate</c>):
    /// Payment Entry <c>Advance Taxes and Charges</c> rows are always booked in company currency (<c>1</c>),
    /// whereas invoice tax rows use the document's exchange rate.
    /// </summary>
    public static decimal ResolveTaxWithholdingRowConversionRate(
        string? documentType,
        decimal documentConversionRate)
    {
        if (!string.IsNullOrWhiteSpace(documentType)
            && documentType.Replace(" ", string.Empty, StringComparison.Ordinal).Trim()
                .Equals("PaymentEntry", StringComparison.OrdinalIgnoreCase))
        {
            return 1m;
        }

        return documentConversionRate > 0m ? documentConversionRate : 1m;
    }

    /// <summary>
    /// Clears existing tax withholding amounts AND any stale <c>FixedBaseTaxAmount</c> on every
    /// tax withholding row (even when <c>TaxAmount</c> is already 0) before recalculating TDS
    /// per ERPNext PR #71702 (<c>tax_withholding_entry.py: _clear_existing_tax_amounts</c>).
    /// </summary>
    public static void ResetWithholdingTaxRows(IEnumerable<WithholdingTaxRowState>? rows)
    {
        if (rows == null)
        {
            return;
        }

        foreach (var row in rows)
        {
            if (row.IsTaxWithholdingAccount)
            {
                row.TaxAmount = 0m;
                row.BaseTaxAmountAfterDiscountAmount = 0m;
                row.FixedBaseTaxAmount = null;
            }
        }
    }
}

public class WithholdingTaxRowState
{
    public bool IsTaxWithholdingAccount { get; set; }
    public decimal TaxAmount { get; set; }
    public decimal BaseTaxAmountAfterDiscountAmount { get; set; }
    public decimal? FixedBaseTaxAmount { get; set; }
}

/// <summary>Lightweight Journal Entry line snapshot for TDS reconciliation (PR #69351).</summary>
public record JournalTdsRow(
    Guid AccountId,
    decimal Debit,
    decimal Credit,
    bool IsPartyRow,
    bool IsTaxWithholdingRow);

/// <summary>Result of a tax withholding calculation.</summary>
public class TaxWithholdingResult
{
    public bool ThresholdCrossed { get; set; }
    public decimal TaxableAmount { get; set; }
    public decimal WithheldAmount { get; set; }
    public decimal EffectiveRate { get; set; }
    public bool HasLDC { get; set; }
    public string? LdcCertificate { get; set; }
    public string Status { get; set; } = "Under Withheld";
}

/// <summary>Lower Deduction Certificate details.</summary>
public class LdcDetails
{
    public string CertificateNumber { get; set; } = null!;
    public decimal LdcRate { get; set; }
    public decimal UnutilizedAmount { get; set; }
}
