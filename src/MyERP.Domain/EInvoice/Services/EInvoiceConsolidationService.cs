using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Sales.Entities;
using MyERP.Core.DomainServices;
using MyERP.EInvoice.Entities;
using MyERP.Sales;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;
using Volo.Abp.Guids;

namespace MyERP.EInvoice.Services;

/// <summary>
/// Service to consolidate multiple B2C Sales Invoices into a single e-Invoice for LHDN submission.
/// Migrated from myinvois consolidate_invoice.py
/// Excludes items with amount > 10,000 (creates separate invoices).
/// </summary>
public class EInvoiceConsolidationService : DomainService
{
    private readonly IRepository<SalesInvoice, Guid> _salesInvoiceRepository;
    private readonly IRepository<EInvoiceConsolidation, Guid> _consolidationRepository;
    private readonly IRepository<Customer, Guid> _customerRepository;
    private readonly IGuidGenerator _guidGenerator;
    private readonly IDocumentNumberGenerator _numberGenerator;

    public EInvoiceConsolidationService(
        IRepository<SalesInvoice, Guid> salesInvoiceRepository,
        IRepository<EInvoiceConsolidation, Guid> consolidationRepository,
        IRepository<Customer, Guid> customerRepository,
        IGuidGenerator guidGenerator,
        IDocumentNumberGenerator numberGenerator)
    {
        _salesInvoiceRepository = salesInvoiceRepository;
        _consolidationRepository = consolidationRepository;
        _customerRepository = customerRepository;
        _guidGenerator = guidGenerator;
        _numberGenerator = numberGenerator;
    }

    /// <summary>
    /// Consolidates a list of SalesInvoices. Returns the ID of the new consolidated invoice.
    /// Excluded items (>10,000) are placed into new separate invoices (returned in the list).
    /// </summary>
    public async Task<List<Guid>> ConsolidateInvoicesAsync(List<Guid> invoiceIds, Guid companyId, Guid? tenantId = null)
    {
        var distinctIds = invoiceIds?
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToList() ?? new List<Guid>();

        if (distinctIds.Count < 2)
            throw new BusinessException(MyERPDomainErrorCodes.EInvoiceConsolidationAtLeastTwoInvoices, "Please select at least two Sales Invoices to merge.");

        var invoices = (await _salesInvoiceRepository.WithDetailsAsync(i => i.Items))
            .Where(i => distinctIds.Contains(i.Id) && i.CompanyId == companyId)
            .ToList();

        if (invoices.Count == 0)
            throw new BusinessException(MyERPDomainErrorCodes.EInvoiceConsolidationNoValidInvoices, "No valid Sales Invoices found.");

        if (invoices.Count < 2)
            throw new BusinessException(MyERPDomainErrorCodes.EInvoiceConsolidationAtLeastTwoInvoices, "At least two valid Sales Invoices belonging to the selected company are required for consolidation.");

        // Per LHDN MyInvois consolidation rules (consolidate_invoice.py):
        // reject Cancelled, already-consolidated parent/child invoices, Return/Credit/Debit Notes,
        // already-submitted LHDN invoices, and mixed currencies.
        var cancelled = invoices.Where(i => i.Status == Core.DocumentStatus.Cancelled).ToList();
        if (cancelled.Count > 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cannot consolidate cancelled invoices: {string.Join(", ", cancelled.Select(i => i.InvoiceNumber))}");
        }

        var rejected = invoices.Where(i => i.Status == Core.DocumentStatus.Rejected).ToList();
        if (rejected.Count > 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cannot consolidate rejected invoices: {string.Join(", ", rejected.Select(i => i.InvoiceNumber))}");
        }

        var alreadyConsolidatedInvoices = invoices
            .Where(i => i.IsConsolidated || i.IsEInvoiceOnly || i.ConsolidatedSalesInvoiceId.HasValue)
            .ToList();
        if (alreadyConsolidatedInvoices.Count > 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.EInvoiceConsolidationAlreadyConsolidated,
                $"Some invoices are already consolidated: {string.Join(", ", alreadyConsolidatedInvoices.Select(i => i.InvoiceNumber))}");
        }

        var emptyItemInvoices = invoices.Where(i => i.Items.Count == 0).ToList();
        if (emptyItemInvoices.Count > 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cannot consolidate invoices with no line items: {string.Join(", ", emptyItemInvoices.Select(i => i.InvoiceNumber))}");
        }

        var alreadySubmitted = invoices
            .Where(i => i.EInvoiceStatus is EInvoiceStatus.Pending or EInvoiceStatus.Valid)
            .ToList();
        if (alreadySubmitted.Count > 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cannot consolidate invoices already submitted to LHDN: {string.Join(", ", alreadySubmitted.Select(i => i.InvoiceNumber))}");
        }

        var returnsOrNotes = invoices.Where(i => i.IsReturn || i.IsDebitNote).ToList();
        if (returnsOrNotes.Count > 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cannot consolidate Credit/Debit Note invoices into a standard consolidated e-Invoice: {string.Join(", ", returnsOrNotes.Select(i => i.InvoiceNumber))}");
        }

        var distinctCurrencies = invoices
            .Select(i => string.IsNullOrWhiteSpace(i.CurrencyCode) ? "MYR" : i.CurrencyCode.Trim().ToUpperInvariant())
            .Distinct()
            .ToList();
        if (distinctCurrencies.Count > 1)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cannot consolidate invoices with mixed currencies ({string.Join(", ", distinctCurrencies)}).");
        }

        // B2C consolidation only — reject any invoice whose buyer has a real registered TIN.
        // LHDN requires B2B invoices to carry the actual buyer TIN on their own individual
        // e-Invoice; merging one into an anonymous consolidated document would lose that TIN
        // entirely. Checked here too (not just at the candidate-list level) since this method
        // is the one that actually performs the merge and shouldn't trust its caller.
        var customerIds = invoices.Select(i => i.CustomerId).Distinct().ToList();
        var customerTins = (await _customerRepository.GetQueryableAsync())
            .Where(c => customerIds.Contains(c.Id))
            .ToDictionary(c => c.Id, c => c.Tin);
        var b2bInvoices = invoices
            .Where(i => IsRealB2BTin(i.BuyerTin)
                     || (customerTins.TryGetValue(i.CustomerId, out var tin) && IsRealB2BTin(tin)))
            .ToList();
        if (b2bInvoices.Count > 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.EInvoiceConsolidationB2BNotAllowed, "Cannot consolidate B2B invoices — invoices with a registered buyer TIN must be submitted individually.")
                .WithData("invoiceNumbers", string.Join(", ", b2bInvoices.Select(i => i.InvoiceNumber)));
        }

        // Check if any already consolidated under an active (non-cancelled) consolidated parent
        var existingConsolidations = await _consolidationRepository.GetListAsync(c => distinctIds.Contains(c.OriginalInvoiceId));
        if (existingConsolidations is { Count: > 0 })
        {
            var parentIds = existingConsolidations.Select(c => c.ConsolidatedInvoiceId).Distinct().ToList();
            var parents = (await _salesInvoiceRepository.GetQueryableAsync())
                .Where(p => parentIds.Contains(p.Id))
                .ToDictionary(p => p.Id);
            var activeConsolidations = existingConsolidations
                .Where(c => !parents.TryGetValue(c.ConsolidatedInvoiceId, out var parent)
                    || (parent.Status != Core.DocumentStatus.Cancelled
                        && parent.EInvoiceStatus != EInvoiceStatus.Cancelled))
                .ToList();
            if (activeConsolidations.Count > 0)
            {
                var alreadyMergedIds = activeConsolidations.Select(c => c.OriginalInvoiceId).Distinct().ToList();
                throw new BusinessException(MyERPDomainErrorCodes.EInvoiceConsolidationAlreadyConsolidated, $"Some invoices are already consolidated: {string.Join(", ", alreadyMergedIds)}");
            }
        }

        var createdInvoiceIds = new List<Guid>();
        var baseInvoice = invoices.First();
        var earliestIssueDate = invoices.Min(i => i.IssueDate);
        var latestDueDate = invoices.Max(i => i.DueDate ?? i.IssueDate);

        // Create the consolidated invoice
        var consolidatedInvoice = new SalesInvoice(
            _guidGenerator.Create(),
            baseInvoice.CompanyId,
            baseInvoice.CustomerId, // Should be General Public customer ideally
            await _numberGenerator.GenerateAsync("SalesInvoice", companyId, earliestIssueDate),
            earliestIssueDate,
            tenantId
        )
        {
            DueDate = latestDueDate,
            CurrencyCode = baseInvoice.CurrencyCode,
            ExchangeRate = baseInvoice.ExchangeRate > 0 ? baseInvoice.ExchangeRate : 1m,
            Notes = $"Merged from {invoices.Count} invoices",
            BuyerTin = EInvoiceConsts.ConsolidatedBuyerTin,
            IsConsolidated = true,
            IsSubmitToLhdn = true,
            EInvoiceDocType = EInvoiceDocumentType.Invoice,
            EInvoiceStatus = EInvoiceStatus.NotSubmitted
        };

        var singleInvoicesToCreate = new List<(SalesInvoice singleInvoice, Guid originalInvoiceId)>();
        var invoicesIncludedInConsolidated = new HashSet<Guid>();
        var consolidatedDiscountTotal = 0m;

        foreach (var inv in invoices)
        {
            var invRate = inv.ExchangeRate > 0 ? inv.ExchangeRate : 1m;
            var invItemsTotal = inv.Items.Sum(i => Math.Abs(i.LineTotal));
            var invIncludedTotal = 0m;
            foreach (var item in inv.Items)
            {
                var itemBaseTotal = item.Quantity * item.UnitPrice * invRate;

                // LHDN rule (consolidate_invoice.py): line items exceeding RM 10,000 cannot be consolidated
                if (itemBaseTotal > 10000m)
                {
                    var singleInvoice = new SalesInvoice(
                        _guidGenerator.Create(),
                        inv.CompanyId,
                        inv.CustomerId,
                        await _numberGenerator.GenerateAsync("SalesInvoice", companyId, inv.IssueDate),
                        inv.IssueDate,
                        tenantId)
                    {
                        DueDate = inv.DueDate,
                        CurrencyCode = inv.CurrencyCode,
                        ExchangeRate = invRate,
                        Notes = "Auto-created from item exceeding 10,000 in original invoice",
                        BuyerTin = !string.IsNullOrWhiteSpace(inv.BuyerTin) ? inv.BuyerTin : EInvoiceConsts.GenericBuyerTin,
                        IsConsolidated = false,
                        IsSubmitToLhdn = true,
                        EInvoiceDocType = EInvoiceDocumentType.Invoice,
                        EInvoiceStatus = EInvoiceStatus.NotSubmitted
                    };

                    AddCopiedItem(singleInvoice, item, item.ClassificationCode);
                    if (inv.DiscountAmount > 0m && invItemsTotal > 0m)
                    {
                        var share = Math.Round(inv.DiscountAmount * (Math.Abs(item.LineTotal) / invItemsTotal), 2, MidpointRounding.AwayFromZero);
                        if (share > 0m)
                        {
                            singleInvoice.DiscountAmount = share;
                            singleInvoice.ApplyDiscountOn = inv.ApplyDiscountOn ?? "Grand Total";
                            singleInvoice.RecalculateTotals();
                        }
                    }
                    singleInvoicesToCreate.Add((singleInvoice, inv.Id));
                    continue;
                }

                // Consolidated B2C lines always carry LHDN classification code "004" (consolidate_invoice.py line 837)
                AddCopiedItem(consolidatedInvoice, item, EInvoiceConsts.ConsolidatedClassificationCode);
                invoicesIncludedInConsolidated.Add(inv.Id);
                invIncludedTotal += Math.Abs(item.LineTotal);
            }

            if (inv.DiscountAmount > 0m && invIncludedTotal > 0m && invItemsTotal > 0m)
            {
                var discountShare = invIncludedTotal >= invItemsTotal
                    ? inv.DiscountAmount
                    : Math.Round(inv.DiscountAmount * (invIncludedTotal / invItemsTotal), 2, MidpointRounding.AwayFromZero);
                consolidatedDiscountTotal += discountShare;
            }
        }

        // Rule: if all items were excluded (>10,000), abort without saving (consolidate_invoice.py line 841)
        if (!consolidatedInvoice.Items.Any())
        {
            throw new BusinessException(
                MyERPDomainErrorCodes.EInvoiceAllItemsExceedConsolidationThreshold,
                "All items were excluded because their amount exceeded 10,000. Consolidated invoice not created.");
        }

        if (consolidatedDiscountTotal > 0m)
        {
            consolidatedInvoice.DiscountAmount = Math.Round(consolidatedDiscountTotal, 2, MidpointRounding.AwayFromZero);
            consolidatedInvoice.ApplyDiscountOn = "Grand Total";
            consolidatedInvoice.RecalculateTotals();
        }

        // Calculate totals for consolidated invoice (done automatically in AddItem)
        consolidatedInvoice.ApplyRounding();
        // Per myinvois consolidate_invoice.py (lines 876-885): consolidated invoice carries zero AR
        // outstanding (no duplicate GL impact) and is submitted immediately for LHDN submission.
        consolidatedInvoice.SubmitAsEInvoiceOnly();

        await _salesInvoiceRepository.InsertAsync(consolidatedInvoice);
        createdInvoiceIds.Add(consolidatedInvoice.Id);

        foreach (var inv in invoices)
        {
            if (!invoicesIncludedInConsolidated.Contains(inv.Id))
                continue;

            inv.ConsolidatedSalesInvoiceId = consolidatedInvoice.Id;
            await _salesInvoiceRepository.UpdateAsync(inv);

            await _consolidationRepository.InsertAsync(new EInvoiceConsolidation(
                _guidGenerator.Create(),
                companyId,
                consolidatedInvoice.Id,
                inv.Id,
                tenantId
            ));
        }

        // Persist excluded single invoices (>10,000)
        foreach (var (singleInvoice, originalInvId) in singleInvoicesToCreate)
        {
            singleInvoice.ApplyRounding();
            // Per myinvois consolidate_invoice.py (lines 958-960): split >RM 10,000 invoice is submitted
            // immediately for individual LHDN submission while original invoice retains AR/GL impact.
            singleInvoice.SubmitAsEInvoiceOnly();
            await _salesInvoiceRepository.InsertAsync(singleInvoice);
            createdInvoiceIds.Add(singleInvoice.Id);

            await _consolidationRepository.InsertAsync(new EInvoiceConsolidation(
                _guidGenerator.Create(),
                companyId,
                singleInvoice.Id,
                originalInvId,
                tenantId
            ));
        }

        return createdInvoiceIds;
    }

    /// <summary>
    /// Frees the original invoices of a consolidated e-Invoice that is being cancelled in MyERP, so they can be
    /// consolidated again or submitted on their own. Whatever LHDN state they showed was the parent's.
    /// </summary>
    public async Task ReleaseOriginalsAsync(SalesInvoice consolidatedInvoice)
    {
        var originals = await _salesInvoiceRepository.GetListAsync(
            i => i.ConsolidatedSalesInvoiceId == consolidatedInvoice.Id);

        foreach (var original in originals)
        {
            original.ConsolidatedSalesInvoiceId = null;
            original.EInvoiceStatus = EInvoiceStatus.NotSubmitted;
            original.LhdnUuid = null;
            original.LhdnLongId = null;
            original.QrCodeUrl = null;
            original.LhdnValidationDate = null;
            original.LhdnSubmissionId = null;
            original.LhdnSubmittedAt = null;
            await _salesInvoiceRepository.UpdateAsync(original);
        }
    }

    /// <summary>
    /// Returns true only when <paramref name="tin"/> is a real registered buyer TIN,
    /// treating blank values and LHDN generic consumer B2C TINs (EI00000000010 / EI00000000020 / EI00000000030) as B2C.
    /// </summary>
    public static bool IsRealB2BTin(string? tin)
    {
        if (string.IsNullOrWhiteSpace(tin))
            return false;

        var normalized = tin.Trim();
        return !string.Equals(normalized, EInvoiceConsts.ConsolidatedBuyerTin, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(normalized, EInvoiceConsts.ForeignBuyerTin, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(normalized, EInvoiceConsts.ForeignSupplierTin, StringComparison.OrdinalIgnoreCase);
    }

    private static void AddCopiedItem(SalesInvoice target, SalesInvoiceItem source, string? classificationCode)
    {
        target.AddItem(
            source.ItemId,
            source.Description,
            source.Quantity,
            source.UnitPrice,
            source.TaxAmount,
            source.Uom);
        var added = target.Items.Last();
        added.TaxCategoryId = source.TaxCategoryId;
        if (!string.IsNullOrWhiteSpace(classificationCode))
        {
            added.ClassificationCode = classificationCode;
        }
    }

    /// <summary>
    /// Merges tax rows from multiple source Sales Invoices being consolidated into a single LHDN
    /// consolidated e-Invoice by grouping on <c>(AccountHead, ChargeType)</c> and summing
    /// <c>TaxAmount</c> per myinvois <c>consolidate_invoice.py: merge_sales_invoices()</c>.
    /// </summary>
    public static List<(string AccountHead, string ChargeType, decimal TaxAmount)> MergeConsolidatedTaxes(
        IEnumerable<(string AccountHead, string ChargeType, decimal TaxAmount)>? sourceTaxes)
    {
        var merged = new Dictionary<(string AccountHead, string ChargeType), decimal>();
        var order = new List<(string AccountHead, string ChargeType)>();

        if (sourceTaxes == null)
            return new List<(string AccountHead, string ChargeType, decimal TaxAmount)>();

        foreach (var tax in sourceTaxes)
        {
            var key = (tax.AccountHead ?? string.Empty, tax.ChargeType ?? string.Empty);
            if (!merged.ContainsKey(key))
            {
                merged[key] = tax.TaxAmount;
                order.Add(key);
            }
            else
            {
                merged[key] += tax.TaxAmount;
            }
        }

        return order.Select(k => (k.AccountHead, k.ChargeType, merged[k])).ToList();
    }
}
