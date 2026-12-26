using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using MyERP.Sales.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Sales.DomainServices;

/// <summary>
/// POS Invoice Consolidation Service.
/// Per ERPNext pos_invoice_merge_log:
/// - Merges individual POS invoices from a shift into a single consolidated Sales Invoice.
/// - Splits invoices by accounting dimensions hash (different CCs/projects → separate SIs).
/// - Ensures selling entries consolidate BEFORE their return entries (serial ownership).
/// - Tax rows forced to charge_type=Actual + dont_recompute=true (no recalculation).
/// - Threshold: ≥10 invoices → background job (timeout 10,000s).
/// </summary>
public class PosConsolidationService : DomainService
{
    private readonly IRepository<SalesInvoice, Guid> _invoiceRepository;

    public PosConsolidationService(IRepository<SalesInvoice, Guid> invoiceRepository)
    {
        _invoiceRepository = invoiceRepository;
    }

    /// <summary>
    /// Consolidates POS invoices from a closing entry into consolidated Sales Invoices.
    /// May produce multiple SIs if invoices have different accounting dimension combinations.
    /// </summary>
    /// <param name="posInvoiceIds">Invoice IDs from the POS Closing Entry.</param>
    /// <param name="companyId">Company for the consolidated invoice.</param>
    /// <param name="customerId">Default customer for consolidated (or per-group customer).</param>
    /// <param name="postingDate">Posting date for consolidated SI.</param>
    /// <returns>List of created consolidated SI IDs.</returns>
    public async Task<List<ConsolidationResult>> ConsolidateAsync(
        IReadOnlyList<Guid> posInvoiceIds,
        Guid companyId,
        Guid customerId,
        DateTime postingDate)
    {
        if (!posInvoiceIds.Any())
            return new List<ConsolidationResult>();

        // Load all POS invoices
        var query = await _invoiceRepository.GetQueryableAsync();
        var posInvoices = query.Where(x => posInvoiceIds.Contains(x.Id)).ToList();

        // Load any external return_against invoices if referenced by return POS invoices (PR #59320)
        var returnAgainstIds = posInvoices
            .Where(x => x.IsReturn && x.ReturnAgainstId.HasValue)
            .Select(x => x.ReturnAgainstId!.Value)
            .Except(posInvoices.Select(x => x.Id))
            .Distinct()
            .ToList();

        var returnAgainstInvoices = new List<SalesInvoice>();
        if (returnAgainstIds.Count > 0)
        {
            returnAgainstInvoices = query.Where(x => returnAgainstIds.Contains(x.Id)).ToList();
        }

        var knownInvoices = posInvoices.Concat(returnAgainstInvoices).ToDictionary(x => x.Id);

        // Group by accounting dimension hash (per gotcha #398)
        var groups = GroupByDimensionHash(posInvoices);

        // Ensure returns come AFTER their selling entries (per gotcha #399)
        var results = new List<ConsolidationResult>();

        foreach (var group in groups)
        {
            var ordered = OrderForConsolidation(group.Value);
            var consolidated = BuildConsolidatedInvoice(ordered, companyId, customerId, postingDate, knownInvoices);
            results.Add(consolidated);
        }

        return results;
    }

    /// <summary>
    /// Groups invoices by SHA-256 hash of their accounting dimensions (cost center + project).
    /// Per gotcha #398: different dimension combinations get separate consolidated SIs.
    /// </summary>
    private Dictionary<string, List<SalesInvoice>> GroupByDimensionHash(List<SalesInvoice> invoices)
    {
        var groups = new Dictionary<string, List<SalesInvoice>>();

        foreach (var invoice in invoices)
        {
            var hash = ComputeDimensionHash(invoice);
            if (!groups.ContainsKey(hash))
                groups[hash] = new List<SalesInvoice>();
            groups[hash].Add(invoice);
        }

        return groups;
    }

    /// <summary>
    /// Computes dimension hash for grouping. Uses CompanyId + CostCenterId + ProjectId.
    /// Different cost centers or projects produce separate consolidated invoices (ERPNext PR #46961 / commit c85edc3346).
    /// Empty/null dimensions produce the same hash → grouped together.
    /// </summary>
    private string ComputeDimensionHash(SalesInvoice invoice)
    {
        var dimensionKey = $"{invoice.CompanyId}|{invoice.CostCenterId}|{invoice.ProjectId}";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(dimensionKey));
        return Convert.ToHexStringLower(bytes)[..16]; // 8-byte prefix sufficient for grouping
    }

    /// <summary>
    /// Orders invoices chronologically so returns stay after earlier sales AND before later sales
    /// that can consume the returned stock (with same-timestamp sales ordered before returns).
    /// Per ERPNext PR #65784 (<c>split_invoices</c>) and gotcha #399.
    /// </summary>
    private List<SalesInvoice> OrderForConsolidation(List<SalesInvoice> invoices)
    {
        return invoices
            .OrderBy(inv => inv.IssueDate)
            .ThenBy(inv => inv.CreationTime)
            .ThenBy(inv => inv.IsReturn ? 1 : 0)
            .ThenBy(inv => inv.InvoiceNumber, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Splits POS invoices into contiguous chronological batches grouped by <c>IsReturn</c>
    /// so returns execute after earlier sales and before later sales that consume returned stock
    /// per ERPNext PR #65784 (<c>split_invoices</c> in <c>pos_invoice_merge_log.py</c>).
    /// </summary>
    public static List<List<SalesInvoice>> SplitChronologicalReturnBatches(IEnumerable<SalesInvoice>? invoices)
    {
        var batches = new List<List<SalesInvoice>>();
        if (invoices == null)
        {
            return batches;
        }

        var ordered = invoices
            .OrderBy(inv => inv.IssueDate)
            .ThenBy(inv => inv.CreationTime)
            .ThenBy(inv => inv.IsReturn ? 1 : 0)
            .ThenBy(inv => inv.InvoiceNumber, StringComparer.Ordinal)
            .ToList();

        List<SalesInvoice>? current = null;
        bool? currentIsReturn = null;
        foreach (var inv in ordered)
        {
            if (current == null || currentIsReturn != inv.IsReturn)
            {
                current = new List<SalesInvoice>();
                batches.Add(current);
                currentIsReturn = inv.IsReturn;
            }

            current.Add(inv);
        }

        return batches;
    }

    /// <summary>
    /// Builds the consolidated invoice result from ordered POS invoices.
    /// Aggregates items by item_code (per gotcha #181: group_similar_items SUM qty+amount).
    /// Per ERPNext PR #59320 / commit 5de2ac1f26: quotes the reversed row's rate on returns
    /// so invoice discount rounding does not cause return rate to exceed original sold rate.
    /// </summary>
    private ConsolidationResult BuildConsolidatedInvoice(
        List<SalesInvoice> orderedInvoices,
        Guid companyId,
        Guid customerId,
        DateTime postingDate,
        IReadOnlyDictionary<Guid, SalesInvoice>? knownInvoices = null)
    {
        var consolidatedItems = new List<ConsolidatedItem>();

        foreach (var invoice in orderedInvoices)
        {
            foreach (var item in invoice.Items)
            {
                var unitPrice = item.UnitPrice;

                // PR #59320: Quote reversed row rate on a return/credit note.
                // Rounding an invoice-level discount can leave a return's net rate a minor unit above the sale's,
                // and validate_returned_items refuses a return priced above its original sold rate.
                if (invoice.IsReturn)
                {
                    SalesInvoice? originalInvoice = null;
                    if (invoice.ReturnAgainstId.HasValue && knownInvoices != null)
                    {
                        knownInvoices.TryGetValue(invoice.ReturnAgainstId.Value, out originalInvoice);
                    }
                    originalInvoice ??= orderedInvoices.FirstOrDefault(x => !x.IsReturn && (invoice.ReturnAgainstId.HasValue ? x.Id == invoice.ReturnAgainstId.Value : x.Items.Any(i => i.ItemId == item.ItemId)));

                    var originalItem = originalInvoice?.Items.FirstOrDefault(i => i.ItemId == item.ItemId);
                    if (originalItem != null && unitPrice > originalItem.UnitPrice)
                    {
                        unitPrice = originalItem.UnitPrice;
                    }
                }

                var existing = consolidatedItems.FirstOrDefault(c => c.ItemId == item.ItemId);
                if (existing != null)
                {
                    // Merge: sum quantities and amounts
                    existing.Quantity += item.Quantity;
                    existing.Amount += item.Quantity * unitPrice;
                }
                else
                {
                    consolidatedItems.Add(new ConsolidatedItem
                    {
                        ItemId = item.ItemId,
                        Description = item.Description,
                        Quantity = item.Quantity,
                        UnitPrice = unitPrice,
                        Amount = item.Quantity * unitPrice
                    });
                }
            }
        }

        // Recalculate weighted average rate for merged items
        foreach (var item in consolidatedItems)
        {
            if (item.Quantity != 0)
                item.UnitPrice = Math.Abs(item.Amount / item.Quantity);
        }

        var grandTotal = orderedInvoices.Sum(i => i.GrandTotal);
        var netTotal = orderedInvoices.Sum(i => i.NetTotal);
        var taxAmount = orderedInvoices.Sum(i => i.TaxAmount);
        var writeOffAmount = orderedInvoices.Sum(i => i.WriteOffAmount);

        var isReturn = orderedInvoices.All(i => i.IsReturn);
        var returnAgainstId = orderedInvoices.FirstOrDefault(i => i.ReturnAgainstId.HasValue)?.ReturnAgainstId;

        var firstInvoice = orderedInvoices.First();
        return new ConsolidationResult
        {
            CompanyId = companyId,
            CustomerId = customerId,
            CurrencyCode = firstInvoice.CurrencyCode,
            ExchangeRate = firstInvoice.ExchangeRate > 0 ? firstInvoice.ExchangeRate : 1m,
            CostCenterId = firstInvoice.CostCenterId,
            ProjectId = firstInvoice.ProjectId,
            PostingDate = postingDate,
            Items = consolidatedItems,
            GrandTotal = grandTotal,
            NetTotal = netTotal,
            TaxAmount = taxAmount,
            WriteOffAmount = writeOffAmount,
            // Per ERPNext PR #70419: per-invoice write-offs are summed above; leaving automatic
            // write-off enabled from the last merged invoice would wipe out all unpaid balances.
            WriteOffOutstandingAmountAutomatically = false,
            SourceInvoiceCount = orderedInvoices.Count,
            SourceInvoiceIds = orderedInvoices.Select(i => i.Id).ToList(),
            IsReturn = isReturn,
            ReturnAgainstId = returnAgainstId
        };
    }

    /// <summary>
    /// Determines whether a POS Profile field should be copied onto a Sales Invoice
    /// per ERPNext PR #71362 (<c>POSService.set_pos_fields</c>):
    /// never overwrites <c>taxes_and_charges</c> from the POS Profile on a consolidated invoice so
    /// taxes carried from the POS Invoice Merge Log are preserved.
    /// </summary>
    public static bool ShouldCopyPosProfileField(
        string? fieldName,
        bool isConsolidated,
        bool forValidate,
        bool hasExistingValue)
    {
        if (string.IsNullOrWhiteSpace(fieldName))
        {
            return false;
        }

        var normalized = fieldName.Trim();
        if (isConsolidated
            && (string.Equals(normalized, "taxes_and_charges", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, "TaxesAndCharges", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, "TaxTemplateId", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return !forValidate || !hasExistingValue;
    }

    /// <summary>
    /// Determines whether <c>TaxService.set_taxes()</c> should auto-populate taxes from the POS Profile
    /// tax template per ERPNext PR #71362 (<c>POSService.set_pos_fields</c>):
    /// skipped on consolidated POS invoices even when their merged tax table is empty.
    /// </summary>
    public static bool ShouldPopulateTaxesFromPosProfile(
        bool isConsolidated,
        string? taxesAndCharges,
        int existingTaxRowCount)
    {
        return !isConsolidated
            && !string.IsNullOrWhiteSpace(taxesAndCharges)
            && existingTaxRowCount <= 0;
    }

    /// <summary>
    /// Verifies that a consolidated Sales Invoice was actually produced by a specific POS merge log
    /// per ERPNext PR #71414 (<c>POSInvoiceMergeLog.is_made_by_this_log</c>):
    /// requires <paramref name="isConsolidated"/> and at least one item/source invoice link matching
    /// <paramref name="mergeLogPosInvoiceIds"/>.
    /// </summary>
    public static bool IsConsolidatedInvoiceMadeByMergeLog(
        bool isConsolidated,
        IEnumerable<Guid>? linkedSourcePosInvoiceIds,
        IReadOnlySet<Guid>? mergeLogPosInvoiceIds)
    {
        if (!isConsolidated || linkedSourcePosInvoiceIds == null || mergeLogPosInvoiceIds == null || mergeLogPosInvoiceIds.Count == 0)
        {
            return false;
        }

        foreach (var sourceId in linkedSourcePosInvoiceIds)
        {
            if (mergeLogPosInvoiceIds.Contains(sourceId))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Resolves whether a consolidated Sales Invoice inherits <c>ignore_permissions</c> from its
    /// POS Invoice Merge Log per ERPNext PR #71414 (<c>POSInvoiceMergeLog.get_new_sales_invoice</c>
    /// and <c>cancel_linked_invoices</c>):
    /// always inherited on creation, and on cancellation only when the invoice is verified via
    /// <see cref="IsConsolidatedInvoiceMadeByMergeLog"/>.
    /// </summary>
    public static bool ShouldInheritMergeLogIgnorePermissions(
        bool mergeLogIgnorePermissions,
        bool isCancel,
        bool isConsolidated = true,
        IEnumerable<Guid>? linkedSourcePosInvoiceIds = null,
        IReadOnlySet<Guid>? mergeLogPosInvoiceIds = null)
    {
        if (!mergeLogIgnorePermissions)
        {
            return false;
        }

        if (!isCancel)
        {
            return true;
        }

        return IsConsolidatedInvoiceMadeByMergeLog(isConsolidated, linkedSourcePosInvoiceIds, mergeLogPosInvoiceIds);
    }

    /// <summary>
    /// Formats a user identifier for human-facing validation messages (preferring email or display name
    /// over opaque user IDs) per ERPNext PR #69639 (<c>get_user_display_id</c>).
    /// </summary>
    public static string FormatUserDisplayId(string? email, string? displayName, string? userId)
    {
        if (!string.IsNullOrWhiteSpace(email))
        {
            return email.Trim();
        }

        if (!string.IsNullOrWhiteSpace(displayName))
        {
            return displayName.Trim();
        }

        return userId?.Trim() ?? string.Empty;
    }

    /// <summary>
    /// Builds the POS Closing Entry cashier-mismatch validation message referencing the closing entry's
    /// configured cashier (<paramref name="closingEntryUserDisplay"/>, NOT the document creator/owner)
    /// per ERPNext PR #69639 (<c>pos_closing_entry.py</c>).
    /// </summary>
    public static string FormatPosClosingCashierMismatchMessage(
        bool isSalesInvoice,
        string? closingEntryUserEmail,
        string? closingEntryUserName,
        string? closingEntryUserId)
    {
        var label = isSalesInvoice ? "Sales Invoice" : "POS Invoice";
        var display = FormatUserDisplayId(closingEntryUserEmail, closingEntryUserName, closingEntryUserId);
        return $"{label} isn't created by user {display}";
    }

    /// <summary>
    /// Filters out blank user rows from POS Profile <c>ApplicableForUsers</c> before default-profile
    /// uniqueness checks per ERPNext PR #69639 (<c>pos_profile.py: validate_default_profile</c>).
    /// </summary>
    public static IReadOnlyList<string> FilterConfiguredPosProfileUserIds(IEnumerable<string?>? userIds)
    {
        if (userIds == null)
        {
            return Array.Empty<string>();
        }

        return userIds
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Select(u => u!.Trim())
            .ToList();
    }

    /// <summary>
    /// Determines whether incoming rate (costing) evaluation applies to a selling voucher per ERPNext PR #62819
    /// (<c>selling_controller.py</c>): includes standalone POS Invoice returns (<c>IsReturn &amp;&amp; ReturnAgainstId == null</c>)
    /// in addition to Delivery Notes and Sales Invoices when stock is updated or it is an internal transfer.
    /// </summary>
    public static bool ShouldEvaluateStandaloneReturnIncomingRate(
        string? doctype,
        bool isReturn,
        Guid? returnAgainstId,
        bool updateStock,
        bool isInternalTransfer)
    {
        var normalized = (doctype ?? string.Empty).Replace(" ", string.Empty, StringComparison.Ordinal).Trim();
        var isStandaloneReturn = isReturn && (!returnAgainstId.HasValue || returnAgainstId.Value == Guid.Empty);

        var isEligibleDoc = normalized.Equals("DeliveryNote", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("SalesInvoice", StringComparison.OrdinalIgnoreCase)
            || (normalized.Equals("POSInvoice", StringComparison.OrdinalIgnoreCase) && isStandaloneReturn);

        if (!isEligibleDoc)
        {
            return false;
        }

        if ((normalized.Equals("SalesInvoice", StringComparison.OrdinalIgnoreCase)
                || normalized.Equals("POSInvoice", StringComparison.OrdinalIgnoreCase))
            && !updateStock
            && !isInternalTransfer)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Formats the actionable missing-valuation-rate guidance hint per ERPNext PR #62819 (<c>stock_ledger.py</c>):
    /// when fallback valuation rates are disabled (e.g. standalone return), instructs the user to enter
    /// Incoming Rate (Costing) on the voucher item table instead of on the Item master.
    /// </summary>
    public static string FormatMissingValuationRateHint(string voucherType, bool allowValuationFallbacks)
    {
        return allowValuationFallbacks
            ? "Mention Valuation Rate in the Item master."
            : $"Enter the Incoming Rate (Costing) in the {voucherType} Item table.";
    }

    /// <summary>
    /// Builds the scoped POS Closing realtime notification payload per ERPNext PR #62724
    /// (<c>pos_closing_entry.py: on_submit</c>): targets only the opening entry's cashier user
    /// with minimal <c>(Channel, TargetUserId, Operation, Creation)</c> data rather than broadcasting the full doc.
    /// </summary>
    public static (string Channel, string? TargetUserId, string Operation, DateTime Creation) BuildPosClosingRealtimeNotice(
        Guid posOpeningEntryId,
        string? cashierUserId,
        DateTime closingCreatedAt)
    {
        return (
            Channel: $"poe_{posOpeningEntryId}",
            TargetUserId: string.IsNullOrWhiteSpace(cashierUserId) ? null : cashierUserId.Trim(),
            Operation: "Closed",
            Creation: closingCreatedAt);
    }

    /// <summary>
    /// Validates POS Profile <c>WriteOffAccount</c> and <c>WriteOffCostCenter</c> settings per ERPNext PR #60591
    /// (<c>pos_profile.py: validate_write_off_settings</c>): both must belong to the profile's company,
    /// neither may be a group, and <c>WriteOffAccount</c> must be a Profit and Loss account (<c>Revenue</c> or <c>Expense</c>).
    /// </summary>
    public static void ValidatePosProfileWriteOffSettings(
        Guid profileCompanyId,
        (Guid AccountId, Guid CompanyId, bool IsGroup, Accounting.AccountType AccountType)? writeOffAccount,
        (Guid CostCenterId, Guid CompanyId, bool IsGroup)? writeOffCostCenter)
    {
        if (writeOffAccount.HasValue)
        {
            var acc = writeOffAccount.Value;
            if (acc.CompanyId != profileCompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("field", "WriteOffAccount")
                    .WithData("detail", "Write Off Account does not belong to the POS Profile Company.");
            }

            if (acc.IsGroup)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("field", "WriteOffAccount")
                    .WithData("detail", "Write Off Account cannot be a group.");
            }

            if (acc.AccountType is not (Accounting.AccountType.Revenue or Accounting.AccountType.Expense))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("field", "WriteOffAccount")
                    .WithData("detail", "Write Off Account must be a Profit and Loss account.");
            }
        }

        if (writeOffCostCenter.HasValue)
        {
            var cc = writeOffCostCenter.Value;
            if (cc.CompanyId != profileCompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("field", "WriteOffCostCenter")
                    .WithData("detail", "Write Off Cost Center does not belong to the POS Profile Company.");
            }

            if (cc.IsGroup)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("field", "WriteOffCostCenter")
                    .WithData("detail", "Write Off Cost Center cannot be a group.");
            }
        }
    }

    /// <summary>
    /// Validates a POS Profile's <c>ChangeAdjustmentAccount</c> per ERPNext PR #71423
    /// (<c>pos_profile.py: validate_accounting_accounts</c>): must belong to the profile's company,
    /// must not be a group account, and must be a Profit and Loss account (Revenue or Expense).
    /// </summary>
    public static void ValidatePosProfileChangeAdjustmentAccount(
        Guid profileCompanyId,
        (Guid AccountId, Guid CompanyId, bool IsGroup, Accounting.AccountType AccountType)? changeAdjustmentAccount)
    {
        if (!changeAdjustmentAccount.HasValue)
        {
            return;
        }

        var acc = changeAdjustmentAccount.Value;
        if (acc.CompanyId != profileCompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("field", "ChangeAdjustmentAccount")
                .WithData("detail", "Change Adjustment Account does not belong to the POS Profile Company.");
        }

        if (acc.IsGroup)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", "ChangeAdjustmentAccount")
                .WithData("detail", "Change Adjustment Account cannot be a group.");
        }

        if (acc.AccountType is not (Accounting.AccountType.Revenue or Accounting.AccountType.Expense))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", "ChangeAdjustmentAccount")
                .WithData("detail", "Change Adjustment Account must be a Profit and Loss account.");
        }
    }

    /// <summary>
    /// Validates that all POS Invoices in a single merge log with a non-zero <c>ChangeAdjustment</c>
    /// post to the same <c>ChangeAdjustmentAccount</c> and returns that single account (or <c>null</c>
    /// if none had a change adjustment) per ERPNext PR #71423
    /// (<c>pos_invoice_merge_log.py: validate_change_adjustment_account / get_change_adjustment_accounts</c>).
    /// </summary>
    public static Guid? ValidateAndResolveChangeAdjustmentAccountForMerge(
        IEnumerable<(decimal ChangeAdjustment, Guid? ChangeAdjustmentAccountId, string? AccountName)>? invoices)
    {
        if (invoices == null)
        {
            return null;
        }

        var distinctAccounts = invoices
            .Where(i => i.ChangeAdjustment != 0m && i.ChangeAdjustmentAccountId.HasValue && i.ChangeAdjustmentAccountId.Value != Guid.Empty)
            .GroupBy(i => i.ChangeAdjustmentAccountId!.Value)
            .Select(g => (AccountId: g.Key, Name: g.Select(x => x.AccountName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? g.Key.ToString()))
            .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (distinctAccounts.Count > 1)
        {
            var names = string.Join(", ", distinctAccounts.Select(a => a.Name));
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("accounts", names)
                .WithData("detail", $"POS Invoices with Change Adjustments posted to different accounts ({names}) cannot be merged together.");
        }

        return distinctAccounts.Count == 1 ? distinctAccounts[0].AccountId : null;
    }

    /// <summary>
    /// Builds the balanced double-entry GL legs for a POS <c>ChangeAdjustment</c> per ERPNext PR #71423
    /// (<c>SalesInvoiceGLComposer.make_change_adjustment_gl_entries</c>):
    /// - Positive adjustment (change kept by store = gain): DR Receivable / CR ChangeAdjustmentAccount.
    /// - Negative adjustment (extra change given = loss): DR ChangeAdjustmentAccount / CR Receivable.
    /// Returns empty when not POS or rounded adjustment is 0. Total Debit always equals Total Credit.
    /// </summary>
    public static IReadOnlyList<PosChangeAdjustmentGlLeg> BuildChangeAdjustmentGlEntries(
        bool isPos,
        decimal changeAdjustment,
        decimal baseChangeAdjustment,
        Guid receivableAccountId,
        Guid changeAdjustmentAccountId,
        int precision = 2)
    {
        var roundedTxn = Math.Round(changeAdjustment, precision, MidpointRounding.AwayFromZero);
        if (!isPos || roundedTxn == 0m)
        {
            return Array.Empty<PosChangeAdjustmentGlLeg>();
        }

        var roundedBase = Math.Round(baseChangeAdjustment, precision, MidpointRounding.AwayFromZero);
        var absBase = Math.Abs(roundedBase);
        var absTxn = Math.Abs(roundedTxn);

        if (roundedBase >= 0m)
        {
            return new[]
            {
                new PosChangeAdjustmentGlLeg(receivableAccountId, Debit: absBase, Credit: 0m, TransactionAmount: absTxn, IsCustomerLeg: true),
                new PosChangeAdjustmentGlLeg(changeAdjustmentAccountId, Debit: 0m, Credit: absBase, TransactionAmount: absTxn, IsCustomerLeg: false),
            };
        }

        return new[]
        {
            new PosChangeAdjustmentGlLeg(receivableAccountId, Debit: 0m, Credit: absBase, TransactionAmount: absTxn, IsCustomerLeg: true),
            new PosChangeAdjustmentGlLeg(changeAdjustmentAccountId, Debit: absBase, Credit: 0m, TransactionAmount: absTxn, IsCustomerLeg: false),
        };
    }

    /// <summary>
    /// Computes POS return <c>PaidAmount</c> and per-payment-row change deductions excluding BOTH
    /// <paramref name="sourceChangeAmount"/> (change handed back) AND <paramref name="sourceChangeAdjustment"/>
    /// (change kept by the store) so neither is refunded on return per ERPNext PR #71423
    /// (<c>sales_and_purchase_return.py: make_return_doc / get_change_by_payment_row</c>).
    /// Takes change off the preferred change payment row first, spilling any remainder onto other rows.
    /// </summary>
    public static (decimal ReturnPaidAmount, Dictionary<int, decimal> ChangeDeductionByRowIdx)
        CalculatePosReturnRefundExcludingChangeAdjustment(
            decimal sourcePaidAmount,
            decimal sourceChangeAmount,
            decimal sourceChangeAdjustment,
            IReadOnlyList<(int RowIdx, decimal Amount, bool IsChangeRow)> paymentRows,
            int precision = 2)
    {
        var returnPaidAmount = Math.Round(
            sourceChangeAmount + sourceChangeAdjustment - sourcePaidAmount,
            precision,
            MidpointRounding.AwayFromZero);

        var changeLeft = Math.Round(
            sourceChangeAmount + sourceChangeAdjustment,
            precision,
            MidpointRounding.AwayFromZero);

        var orderedRows = (paymentRows ?? Array.Empty<(int RowIdx, decimal Amount, bool IsChangeRow)>())
            .OrderByDescending(r => r.IsChangeRow)
            .ThenBy(r => r.RowIdx)
            .ToList();

        var changeByRow = new Dictionary<int, decimal>();
        foreach (var row in orderedRows)
        {
            var deducted = Math.Min(changeLeft, row.Amount);
            changeByRow[row.RowIdx] = Math.Round(deducted, precision, MidpointRounding.AwayFromZero);
            changeLeft = Math.Round(changeLeft - deducted, precision, MidpointRounding.AwayFromZero);
        }

        return (returnPaidAmount, changeByRow);
    }

    /// <summary>
    /// Validates Customer Group membership for all POS Invoices in a Customer-Group-based merge log
    /// per ERPNext PR #62493 (<c>pos_invoice_merge_log.py: validate_customer_group</c>):
    /// requires <paramref name="customerGroup"/> to be set and rejects any POS Invoice whose customer
    /// does not belong to <paramref name="customerGroup"/> or its descendant groups.
    /// </summary>
    public static void ValidateCustomerGroupForMerge(
        string? customerGroup,
        IReadOnlySet<string> allowedCustomerGroups,
        IEnumerable<(int RowIdx, string PosInvoiceNumber, string CustomerName, string? CustomerGroup)> rows)
    {
        if (string.IsNullOrWhiteSpace(customerGroup))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Customer Group is mandatory to merge invoices based on Customer Group.");
        }

        if (rows == null)
        {
            return;
        }

        foreach (var row in rows)
        {
            var isMember = !string.IsNullOrWhiteSpace(row.CustomerGroup)
                && allowedCustomerGroups != null
                && allowedCustomerGroups.Contains(row.CustomerGroup);
            if (!isMember)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("rowIdx", row.RowIdx)
                    .WithData("customer", row.CustomerName)
                    .WithData("posInvoice", row.PosInvoiceNumber)
                    .WithData("customerGroup", customerGroup)
                    .WithData("detail",
                        $"Row #{row.RowIdx}: Customer {row.CustomerName} of POS Invoice {row.PosInvoiceNumber} is not in Customer Group {customerGroup}.");
            }
        }
    }

    /// <summary>
    /// Sums rounding, change, and write-off amounts from source POS Invoices onto a consolidated
    /// Sales Invoice and enables <c>KeepChangeAmount</c> per ERPNext PR #62493
    /// (<c>pos_invoice_merge_log.py: set_summed_amounts</c>).
    /// </summary>
    public static ConsolidatedPosSummedAmounts SumConsolidatedPosInvoiceAmounts(
        IEnumerable<ConsolidatedPosSourceAmounts>? sourceInvoices,
        int precision = 2)
    {
        var list = sourceInvoices?.ToList() ?? new List<ConsolidatedPosSourceAmounts>();
        return new ConsolidatedPosSummedAmounts(
            RoundingAdjustment: Math.Round(list.Sum(x => x.RoundingAdjustment), precision, MidpointRounding.AwayFromZero),
            BaseRoundingAdjustment: Math.Round(list.Sum(x => x.BaseRoundingAdjustment), precision, MidpointRounding.AwayFromZero),
            RoundedTotal: Math.Round(list.Sum(x => x.RoundedTotal), precision, MidpointRounding.AwayFromZero),
            BaseRoundedTotal: Math.Round(list.Sum(x => x.BaseRoundedTotal), precision, MidpointRounding.AwayFromZero),
            ChangeAmount: Math.Round(list.Sum(x => x.ChangeAmount), precision, MidpointRounding.AwayFromZero),
            BaseChangeAmount: Math.Round(list.Sum(x => x.BaseChangeAmount), precision, MidpointRounding.AwayFromZero),
            WriteOffAmount: Math.Round(list.Sum(x => x.WriteOffAmount), precision, MidpointRounding.AwayFromZero),
            BaseWriteOffAmount: Math.Round(list.Sum(x => x.BaseWriteOffAmount), precision, MidpointRounding.AwayFromZero),
            KeepChangeAmount: true);
    }
}

public sealed record ConsolidatedPosSourceAmounts(
    decimal RoundingAdjustment,
    decimal BaseRoundingAdjustment,
    decimal RoundedTotal,
    decimal BaseRoundedTotal,
    decimal ChangeAmount,
    decimal BaseChangeAmount,
    decimal WriteOffAmount,
    decimal BaseWriteOffAmount);

public sealed record ConsolidatedPosSummedAmounts(
    decimal RoundingAdjustment,
    decimal BaseRoundingAdjustment,
    decimal RoundedTotal,
    decimal BaseRoundedTotal,
    decimal ChangeAmount,
    decimal BaseChangeAmount,
    decimal WriteOffAmount,
    decimal BaseWriteOffAmount,
    bool KeepChangeAmount);

public readonly record struct PosChangeAdjustmentGlLeg(
    Guid AccountId,
    decimal Debit,
    decimal Credit,
    decimal TransactionAmount,
    bool IsCustomerLeg);

/// <summary>
/// Result of POS invoice consolidation — ready to be persisted as a SalesInvoice.
/// </summary>
public class ConsolidationResult
{
    public Guid CompanyId { get; set; }
    public Guid CustomerId { get; set; }
    public string CurrencyCode { get; set; } = "MYR";
    public decimal ExchangeRate { get; set; } = 1m;
    public Guid? CostCenterId { get; set; }
    public Guid? ProjectId { get; set; }
    public DateTime PostingDate { get; set; }
    public decimal GrandTotal { get; set; }
    public decimal NetTotal { get; set; }
    public decimal TaxAmount { get; set; }
    public decimal WriteOffAmount { get; set; }
    /// <summary>Always false on consolidated POS invoices per ERPNext PR #70419.</summary>
    public bool WriteOffOutstandingAmountAutomatically { get; set; }
    public int SourceInvoiceCount { get; set; }
    public List<Guid> SourceInvoiceIds { get; set; } = new();
    public List<ConsolidatedItem> Items { get; set; } = new();
    public bool IsReturn { get; set; }
    public Guid? ReturnAgainstId { get; set; }
}

public class ConsolidatedItem
{
    public Guid ItemId { get; set; }
    public string Description { get; set; } = string.Empty;
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal Amount { get; set; }
}
