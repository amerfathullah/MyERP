using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MyERP.Accounting;
using MyERP.Core.Entities;
using MyERP.Inventory.Entities;
using MyERP.Projects.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Core.DomainServices;

/// <summary>
/// Validates transaction-level business rules that apply across all document types.
/// Centralized checks: posting date, company currency, frozen periods.
/// </summary>
public class TransactionValidationService : DomainService
{
    private readonly IRepository<Company, Guid> _companyRepository;
    private readonly IRepository<Project, Guid> _projectRepository;

    public TransactionValidationService(
        IRepository<Company, Guid> companyRepository,
        IRepository<Project, Guid> projectRepository)
    {
        _companyRepository = companyRepository;
        _projectRepository = projectRepository;
    }

    /// <summary>
    /// Validates a document's customer belongs to its linked project, when both are set.
    /// Per ERPNext validate_proj_cust: Project.CustomerId must be null or match the
    /// document's customer — prevents billing/costing a document against the wrong
    /// customer's project. Same rule applies to Sales Order, Delivery Note, Sales Invoice.
    /// </summary>
    public async Task ValidateProjectCustomerAsync(Guid? projectId, Guid customerId)
    {
        if (!projectId.HasValue) return;

        var project = await _projectRepository.FindAsync(projectId.Value);
        if (project == null) return;

        if (project.CustomerId.HasValue && project.CustomerId.Value != customerId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ProjectCustomerMismatch)
                .WithData("projectName", project.ProjectName)
                .WithData("customerId", customerId)
                .WithData("projectCustomerId", project.CustomerId.Value);
        }
    }

    /// <summary>
    /// Validates posting date is not in the future.
    /// Per ERPNext: future dates are only allowed with specific permission.
    /// </summary>
    public void ValidatePostingDate(DateTime postingDate)
    {
        if (postingDate.Date > DateTime.UtcNow.Date.AddDays(1))
        {
            throw new BusinessException(MyERPDomainErrorCodes.FuturePostingDate)
                .WithData("postingDate", postingDate.ToString("yyyy-MM-dd"))
                .WithData("today", DateTime.UtcNow.Date.ToString("yyyy-MM-dd"));
        }
    }

    /// <summary>
    /// Validates that the transaction currency is valid for the company.
    /// If currency matches company's base currency, exchange rate must be 1.
    /// Per DO-NOT: cannot change company default_currency after submitted transactions exist.
    /// </summary>
    public async Task ValidateCurrencyAsync(Guid companyId, string currencyCode, decimal exchangeRate)
    {
        var company = await _companyRepository.GetAsync(companyId);

        if (string.Equals(currencyCode, company.CurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            // Same as base currency — exchange rate must be 1
            if (exchangeRate != 1m)
            {
                throw new BusinessException(MyERPDomainErrorCodes.BaseCurrencyExchangeRateMustBeOne)
                    .WithData("currency", currencyCode)
                    .WithData("exchangeRate", exchangeRate);
            }
        }
        else
        {
            // Foreign currency — exchange rate must be positive
            if (exchangeRate <= 0)
            {
                throw new BusinessException(MyERPDomainErrorCodes.InvalidExchangeRate)
                    .WithData("currency", currencyCode)
                    .WithData("exchangeRate", exchangeRate);
            }
        }
    }

    /// <summary>
    /// Validates that each line's rate matches its reference document's rate (within 0.01 tolerance).
    /// Per ERPNext utilities/transaction_base.py → validate_rate_with_reference_doc.
    /// Used for Buying Settings.maintain_same_rate / Selling Settings.maintain_same_sales_rate.
    /// </summary>
    /// <param name="lines">Rows to check: item description, actual rate, reference doc's rate, and reference doc type label.</param>
    /// <param name="action">"Stop" (default) blocks submission; "Warn" logs and allows it through.</param>
    /// <param name="currentUserCanOverride">True if the current user holds the configured override role — skips the Stop.</param>
    public void ValidateMaintainSameRate(
        IEnumerable<(string ItemDescription, decimal Rate, decimal ReferenceRate, string ReferenceDocType)> lines,
        string action,
        bool currentUserCanOverride)
    {
        var mismatch = lines.FirstOrDefault(l => Math.Abs(l.Rate - l.ReferenceRate) >= 0.01m);
        if (mismatch.ItemDescription == null) return;

        if (!string.Equals(action, "Stop", StringComparison.OrdinalIgnoreCase) || currentUserCanOverride)
        {
            Logger.LogWarning(
                "Row rate mismatch: item {Item} rate {Rate} vs {RefType} rate {RefRate}.",
                mismatch.ItemDescription, mismatch.Rate, mismatch.ReferenceDocType, mismatch.ReferenceRate);
            return;
        }

        throw new BusinessException(MyERPDomainErrorCodes.RateMismatchWithReferenceDoc)
            .WithData("item", mismatch.ItemDescription)
            .WithData("rate", mismatch.Rate)
            .WithData("referenceRate", mismatch.ReferenceRate)
            .WithData("referenceDocType", mismatch.ReferenceDocType);
    }

    /// <summary>
    /// Determines whether reference-document rate validation applies per ERPNext PR #69299
    /// (<c>TransactionBase.validate_rate_with_reference_doc</c>):
    /// a Quotation's rate still binds a Sales Order even when it is an internal transfer;
    /// other doctypes skip rate validation on internal transfers.
    /// </summary>
    public static bool ShouldValidateRateWithReferenceDoc(string docType, bool isInternalTransfer)
    {
        if (!isInternalTransfer)
            return true;

        return string.Equals(docType, "Sales Order", StringComparison.OrdinalIgnoreCase)
            || string.Equals(docType, "SalesOrder", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Formats the rate-mismatch message per ERPNext PR #69299 (<c>TransactionBase.get_rate_mismatch_message</c>):
    /// includes the numeric <paramref name="rate"/> / <paramref name="referenceRate"/> comparison only when
    /// the current user has permission on the source document holding the reference row.
    /// </summary>
    public static string FormatRateMismatchMessage(
        int rowIdx,
        string refDocType,
        string refDocName,
        decimal rate,
        decimal referenceRate,
        bool hasSourceDocPermission)
    {
        if (hasSourceDocPermission)
        {
            return $"Row #{rowIdx}: Rate must be same as {refDocType}: {refDocName} ({rate} / {referenceRate})";
        }

        return $"Row #{rowIdx}: Rate must be same as {refDocType}: {refDocName}";
    }

    /// <summary>
    /// Resolves permitted company IDs for a multi-company report (e.g. Customer Acquisition and Loyalty)
    /// per ERPNext PR #69337 (<c>customer_acquisition_and_loyalty.py: get_companies</c>):
    /// - Rejects an explicitly requested <paramref name="requestedCompanyId"/> not in <paramref name="permittedCompanyIds"/>.
    /// - Returns <c>[requestedCompanyId]</c> when selected and permitted.
    /// - Returns <paramref name="permittedCompanyIds"/> (or <c>null</c> if unrestricted) when no company is selected.
    /// </summary>
    public static IReadOnlyList<Guid>? ResolvePermittedCompaniesForReport(
        Guid? requestedCompanyId,
        IReadOnlyCollection<Guid>? permittedCompanyIds)
    {
        var hasRestriction = permittedCompanyIds != null && permittedCompanyIds.Count > 0;
        if (requestedCompanyId.HasValue && requestedCompanyId.Value != Guid.Empty)
        {
            if (hasRestriction && !permittedCompanyIds!.Contains(requestedCompanyId.Value))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("companyId", requestedCompanyId.Value)
                    .WithData("detail", $"You do not have permission to access Company: {requestedCompanyId.Value}.");
            }

            return new[] { requestedCompanyId.Value };
        }

        return hasRestriction ? permittedCompanyIds!.Distinct().ToList() : null;
    }

    /// <summary>
    /// Enforces uniform portal document refusal per ERPNext PR #67758
    /// (<c>material_request_info.py: get_permitted_doc</c>):
    /// throws the exact same <c>Not Permitted</c> error whether the document is missing,
    /// has an invalid/blank identifier, or is unreadable by the caller, preventing name enumeration.
    /// </summary>
    public static void ValidatePortalDocumentAccess(
        string? documentName,
        bool documentExists,
        bool hasReadOrWebsitePermission)
    {
        if (string.IsNullOrWhiteSpace(documentName) || !documentExists || !hasReadOrWebsitePermission)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Not Permitted");
        }
    }

    /// <summary>
    /// Enforces <c>Company</c> and <c>Mode of Payment</c> select permissions for bank/cash account lookup
    /// per ERPNext PR #68371 (<c>sales_invoice.py: get_bank_cash_account</c> /
    /// <c>journal_entry.py: get_default_bank_cash_account</c>).
    /// </summary>
    public static void ValidateCompanyAndModeOfPaymentAccess(
        Guid companyId,
        Guid? modeOfPaymentId,
        IReadOnlyCollection<Guid>? permittedCompanyIds,
        IReadOnlyCollection<Guid>? permittedModeOfPaymentIds)
    {
        if (companyId == Guid.Empty
            || (permittedCompanyIds != null && permittedCompanyIds.Count > 0 && !permittedCompanyIds.Contains(companyId)))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("companyId", companyId)
                .WithData("detail", "Not Permitted to access Company.");
        }

        if (modeOfPaymentId.HasValue
            && modeOfPaymentId.Value != Guid.Empty
            && permittedModeOfPaymentIds != null
            && permittedModeOfPaymentIds.Count > 0
            && !permittedModeOfPaymentIds.Contains(modeOfPaymentId.Value))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("modeOfPaymentId", modeOfPaymentId.Value)
                .WithData("detail", "Not Permitted to access Mode of Payment.");
        }
    }

    /// <summary>
    /// Enforces <c>Company</c> read permission before returning a company default field
    /// per ERPNext PR #68578 (<c>accounts/utils.py: get_company_default</c>),
    /// and throws when the requested default is missing unless <paramref name="ignoreValidation"/> is true.
    /// </summary>
    public static string? ResolveCompanyDefaultWithPermissionCheck(
        Guid companyId,
        string fieldName,
        string? defaultValue,
        IReadOnlyCollection<Guid>? permittedCompanyIds,
        bool ignoreValidation = false)
    {
        if (companyId == Guid.Empty
            || (permittedCompanyIds != null && permittedCompanyIds.Count > 0 && !permittedCompanyIds.Contains(companyId)))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("companyId", companyId)
                .WithData("detail", "Not Permitted to read Company.");
        }

        if (!ignoreValidation && string.IsNullOrWhiteSpace(defaultValue))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("fieldName", fieldName)
                .WithData("detail", $"Please set default {fieldName} in Company.");
        }

        return defaultValue;
    }

    /// <summary>
    /// Requires read permission on <c>Sales Order</c> before listing Sales Order calendar events
    /// per ERPNext PR #68473 (<c>sales_order.py: get_events</c>).
    /// </summary>
    public static void ValidateSalesOrderEventsReadPermission(bool hasSalesOrderReadPermission)
    {
        if (!hasSalesOrderReadPermission)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Not Permitted to read Sales Order.");
        }
    }

    /// <summary>
    /// Validates Customer Group / Supplier Group default party account rows per ERPNext PR #64596
    /// (<c>customer_group.py: validate_party_account_rows</c>):
    /// allows a row with ONLY an <c>AdvanceAccountId</c> (without requiring a Receivable/Payable <c>AccountId</c>),
    /// rejects duplicate company rows, and rejects rows where neither <c>AccountId</c> nor <c>AdvanceAccountId</c> is set.
    /// </summary>
    public static void ValidatePartyGroupAccountRows(
        IEnumerable<(Guid CompanyId, Guid? AccountId, Guid? AdvanceAccountId)>? accountRows)
    {
        if (accountRows == null)
        {
            return;
        }

        var seenCompanies = new HashSet<Guid>();
        foreach (var row in accountRows)
        {
            if (row.CompanyId == Guid.Empty)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Company is required on party account row.");
            }

            if (!seenCompanies.Add(row.CompanyId))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("companyId", row.CompanyId)
                    .WithData("detail", "Duplicate Company in party account rows.");
            }

            var hasRegular = row.AccountId.HasValue && row.AccountId.Value != Guid.Empty;
            var hasAdvance = row.AdvanceAccountId.HasValue && row.AdvanceAccountId.Value != Guid.Empty;
            if (!hasRegular && !hasAdvance)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("companyId", row.CompanyId)
                    .WithData("detail", "Either Account or Advance Account must be specified for each Company.");
            }
        }
    }

    /// <summary>
    /// Enforces that POS invoice consolidation state is trusted ONLY when set server-side by the POS merge log
    /// per ERPNext PR #66971 (<c>sales_invoice.py</c>, <c>pos.py</c>, <c>selling_controller.py</c>):
    /// a client-supplied <c>IsConsolidated = true</c> without <paramref name="isFromPosMergeLog"/> is reset
    /// to <c>false</c> and cannot bypass customer-block checks or enabled Mode of Payment checks.
    /// </summary>
    public static (bool EffectiveIsConsolidated, bool BypassCustomerBlockCheck, bool BypassModeOfPaymentEnabledCheck)
        ResolveTrustedPosConsolidationState(
            bool requestedIsConsolidated,
            bool isFromPosMergeLog)
    {
        var effective = requestedIsConsolidated && isFromPosMergeLog;
        return (effective, BypassCustomerBlockCheck: isFromPosMergeLog, BypassModeOfPaymentEnabledCheck: isFromPosMergeLog);
    }

    /// <summary>
    /// Builds the Payment Request Print Format list for <paramref name="refDoctype"/> respecting
    /// caller Print Format permissions per ERPNext PR #67749 (<c>payment_request.py: get_print_format_list</c>):
    /// always starts with <c>"Standard"</c> and appends only permitted formats matching <paramref name="refDoctype"/>.
    /// </summary>
    public static List<string> BuildPermittedPaymentRequestPrintFormats(
        string refDoctype,
        IEnumerable<(string Name, string DocType, bool UserHasReadPermission)>? allPrintFormats)
    {
        var list = new List<string> { "Standard" };
        if (allPrintFormats == null || string.IsNullOrWhiteSpace(refDoctype))
        {
            return list;
        }

        foreach (var pf in allPrintFormats)
        {
            if (pf.UserHasReadPermission
                && string.Equals(pf.DocType, refDoctype, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(pf.Name)
                && !list.Contains(pf.Name, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(pf.Name);
            }
        }

        return list;
    }

    /// <summary>
    /// Enforces restricted default permissions for the <c>Customer</c> role on <c>Customer Group</c>
    /// per ERPNext PR #68340 (<c>customer_group.json</c> / <c>restrict_customer_group_permissions.py</c>):
    /// when <paramref name="hasReadPermission"/> is <c>false</c>, strips <c>print</c>, <c>email</c>,
    /// <c>export</c>, <c>report</c>, and <c>share</c>, retaining only <c>select</c>.
    /// </summary>
    public static (bool Select, bool Read, bool Print, bool Email, bool Export, bool Report, bool Share)
        RestrictCustomerGroupCustomerRolePermissions(
            bool select,
            bool hasReadPermission,
            bool print,
            bool email,
            bool export,
            bool report,
            bool share)
    {
        if (!hasReadPermission)
        {
            return (Select: select, Read: false, Print: false, Email: false, Export: false, Report: false, Share: false);
        }

        return (select, true, print, email, export, report, share);
    }

    /// <summary>
    /// Determines whether changing an account-currency amount on a Journal Entry row should overwrite
    /// company-currency debit/credit amounts per ERPNext PR #65261 (<c>journal_entry.js</c>):
    /// returns <c>false</c> for multi-currency <c>Exchange Gain Or Loss</c> journals because base and
    /// account-currency amounts are adjusted independently (including zero foreign balance revaluations).
    /// </summary>
    public static bool ShouldRecalculateJournalRowCompanyCurrencyAmounts(
        string? voucherType,
        bool isMultiCurrency)
    {
        return !(isMultiCurrency
            && string.Equals(voucherType, "Exchange Gain Or Loss", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Coerces nullable document totals to <c>0m</c> before taking absolute value for money-in-words
    /// formatting per ERPNext PR #68372 (<c>selling_controller.py: set_total_in_words</c>) so an empty
    /// document without items raises its normal mandatory-items error instead of a null-arithmetic crash.
    /// </summary>
    public static decimal ResolveAmountForMoneyInWords(
        decimal? grandTotal,
        decimal? roundedTotal,
        bool isRoundedTotalDisabled)
    {
        var raw = isRoundedTotalDisabled ? grandTotal : roundedTotal;
        return Math.Abs(raw ?? 0m);
    }

    /// <summary>
    /// Resolves exchange-rate sync when document currency or conversion rate changes per ERPNext PR #69369
    /// (<c>transaction.js</c>):
    /// - When <paramref name="docCurrency"/> equals <paramref name="companyCurrency"/>, forces <c>ConversionRate = 1m</c>.
    /// - When <paramref name="docCurrency"/> equals <paramref name="priceListCurrency"/>, syncs
    ///   <c>PlcConversionRate = ConversionRate</c> AND returns <c>PreservePlcConversionRate = true</c> so
    ///   <c>apply_price_list</c> keeps the user's typed rate instead of refetching the market rate.
    /// </summary>
    public static (decimal ConversionRate, decimal PlcConversionRate, bool PreservePlcConversionRate)
        ResolvePriceListRateSyncOnCurrencyChange(
            string? docCurrency,
            string? companyCurrency,
            string? priceListCurrency,
            decimal conversionRate,
            decimal currentPlcConversionRate)
    {
        var effectiveRate = string.Equals(docCurrency, companyCurrency, StringComparison.OrdinalIgnoreCase)
            ? 1m
            : conversionRate;

        var plcFollowsCurrency = !string.IsNullOrWhiteSpace(docCurrency)
            && string.Equals(docCurrency, priceListCurrency, StringComparison.OrdinalIgnoreCase);

        var effectivePlcRate = plcFollowsCurrency ? effectiveRate : currentPlcConversionRate;
        return (effectiveRate, effectivePlcRate, PreservePlcConversionRate: plcFollowsCurrency);
    }

    /// <summary>
    /// Determines whether pricing rules must be re-applied explicitly after a transaction/posting date
    /// change per ERPNext PR #69370 (<c>transaction.js: update_rates_for_new_date</c>):
    /// a changed conversion rate already re-prices via the rate trigger; an unchanged rate fires nothing,
    /// so pricing rules must be triggered explicitly.
    /// </summary>
    public static bool ShouldReapplyPricingRulesAfterDateChange(
        decimal previousConversionRate,
        decimal currentConversionRate)
        => previousConversionRate == currentConversionRate;

    /// <summary>
    /// Keeps previously applied pricing rule IDs intact on a row UOM change (instead of clearing them to
    /// empty string) per ERPNext PR #69279 (<c>transaction.js: uom</c>) so server-side pricing rule
    /// evaluation detects rules that no longer match the new UOM and resets stale discounts.
    /// </summary>
    public static string? PreserveAppliedPricingRulesOnUomChange(string? existingAppliedPricingRules)
        => existingAppliedPricingRules;

    /// <summary>
    /// Determines whether transaction UI/print totals should show the Net Total section per ERPNext PR #68233
    /// (<c>transaction.js</c>): checks <paramref name="discountAmount"/> as a decimal (<c>!= 0m</c>) instead of
    /// truncating to int so fractional additional discounts below <c>1</c> (e.g. <c>0.50</c>) still show Net Total.
    /// </summary>
    public static bool ShouldShowNetTotalRow(decimal discountAmount, bool hasTaxIncludedInPrintRate)
        => discountAmount != 0m || hasTaxIncludedInPrintRate;

    /// <summary>
    /// Computes <c>RateWithMargin</c> for a transaction item row per ERPNext PR #67995
    /// (<c>taxes_and_totals.js: apply_pricing_rule_on_item</c>): coerces nullable <paramref name="priceListRate"/>
    /// and <paramref name="marginRateOrAmount"/> to <c>0m</c> so newly added rows with unset margin compute
    /// their rate cleanly instead of propagating null/NaN.
    /// </summary>
    public static decimal CalculateItemRateWithMargin(
        decimal? priceListRate,
        decimal? blanketOrderRate,
        decimal? conversionFactor,
        bool isSalesOrderOrQuotation,
        string? marginType,
        decimal? marginRateOrAmount,
        int precision = 4)
    {
        var effectiveRate = priceListRate ?? 0m;
        if (isSalesOrderOrQuotation && blanketOrderRate.HasValue && blanketOrderRate.Value != 0m)
        {
            var factor = conversionFactor.HasValue && conversionFactor.Value != 0m ? conversionFactor.Value : 1m;
            effectiveRate = blanketOrderRate.Value * factor;
        }

        var margin = marginRateOrAmount ?? 0m;
        var rateWithMargin = string.Equals(marginType, "Percentage", StringComparison.OrdinalIgnoreCase)
            ? effectiveRate * (1m + margin / 100m)
            : effectiveRate + margin;

        return Math.Round(rateWithMargin, precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Validates that the price list is enabled (active).
    /// Per ERPNext AccountsController.validate_price_list (PR #58891 / commit f8c2f3440b):
    /// Returns retain a submitted voucher's pricing even if its price list is now disabled.
    /// In all other cases, disabled price lists are rejected.
    /// </summary>
    public async Task ValidatePriceListAsync(
        Guid? priceListId,
        bool isReturn = false,
        Guid? returnAgainstPriceListId = null)
    {
        if (!priceListId.HasValue) return;

        var priceListRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PriceList, Guid>>();
        var priceList = await priceListRepo.FindAsync(priceListId.Value);
        if (priceList == null) return;

        if (priceList.IsActive) return;

        // Returns retain submitted voucher's price list even if now disabled
        if (isReturn && returnAgainstPriceListId.HasValue && returnAgainstPriceListId.Value == priceListId.Value)
        {
            return;
        }

        throw new BusinessException(MyERPDomainErrorCodes.PriceListDisabled)
            .WithData("priceListName", priceList.Name);
    }

    /// <summary>
    /// Validates an inclusive tax row against the CURRENT form's tax rows (never a stale cached form)
    /// per ERPNext PR #67957 (<c>accounts.js: validate_inclusive_tax</c>):
    /// - Rejects <c>Actual</c> charge type when <paramref name="includedInPrintRate"/> is true.
    /// - For <c>On Previous Row Amount</c>, requires the referenced row (<paramref name="referencedRowId"/>)
    ///   in <paramref name="currentFormTaxes"/> to also be inclusive.
    /// - For <c>On Previous Row Total</c>, requires every tax row up to <paramref name="referencedRowId"/>
    ///   in <paramref name="currentFormTaxes"/> to be inclusive.
    /// </summary>
    public static void ValidateInclusiveTaxRowAgainstFormTaxes(
        int rowIdx,
        string? chargeType,
        bool includedInPrintRate,
        int? referencedRowId,
        IReadOnlyList<(int RowIdx, bool IncludedInPrintRate)>? currentFormTaxes)
    {
        if (!includedInPrintRate || string.IsNullOrWhiteSpace(chargeType))
        {
            return;
        }

        if (string.Equals(chargeType.Trim(), "Actual", StringComparison.OrdinalIgnoreCase))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("rowIdx", rowIdx)
                .WithData("detail", $"Actual type tax cannot be included in Item rate in row {rowIdx}");
        }

        if (currentFormTaxes == null || !referencedRowId.HasValue || referencedRowId.Value <= 0)
        {
            return;
        }

        var refId = referencedRowId.Value;
        if (string.Equals(chargeType.Trim(), "On Previous Row Amount", StringComparison.OrdinalIgnoreCase))
        {
            if (refId <= currentFormTaxes.Count && !currentFormTaxes[refId - 1].IncludedInPrintRate)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("rowIdx", rowIdx)
                    .WithData("referencedRowId", refId)
                    .WithData("detail", $"Row {rowIdx}: Referred row {refId} must also be included in basic rate.");
            }
        }
        else if (string.Equals(chargeType.Trim(), "On Previous Row Total", StringComparison.OrdinalIgnoreCase))
        {
            var limit = Math.Min(refId, currentFormTaxes.Count);
            for (var i = 0; i < limit; i++)
            {
                if (!currentFormTaxes[i].IncludedInPrintRate)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("rowIdx", rowIdx)
                        .WithData("referencedRowId", refId)
                        .WithData("detail", $"Row {rowIdx}: All tax rows up to row {refId} must be included in basic rate.");
                }
            }
        }
    }

    /// <summary>
    /// Resolves <c>ignore_permissions</c> on a Sales Invoice mapped from a Sales Order per ERPNext PR #66588
    /// (<c>sales_order/mapper.py: make_sales_invoice</c>): propagates the caller's
    /// <paramref name="callerIgnorePermissions"/> flag instead of hardcoding <c>true</c>.
    /// </summary>
    public static bool ResolveMappedSalesInvoiceIgnorePermissions(bool callerIgnorePermissions)
    {
        return callerIgnorePermissions;
    }

    /// <summary>
    /// Filters Party Types by an optional <c>account</c> filter per ERPNext PR #66626
    /// (<c>party_type.py: get_party_type</c>):
    /// - When <paramref name="accountFilter"/> is provided, returns an empty list if it is not a string
    ///   or if the caller lacks read/select permission on that Account.
    /// - When the account's type is <c>Receivable</c> or <c>Payable</c>, returns Party Types matching
    ///   that <paramref name="accountType"/> plus <c>Employee</c>.
    /// </summary>
    public static IReadOnlyList<string> FilterPartyTypesByAccountFilter(
        object? accountFilter,
        bool hasAccountPermission,
        string? accountType,
        IEnumerable<(string PartyTypeName, string? AccountType)>? allPartyTypes)
    {
        if (allPartyTypes == null)
        {
            return Array.Empty<string>();
        }

        if (accountFilter != null)
        {
            if (accountFilter is not string accountStr || string.IsNullOrWhiteSpace(accountStr) || !hasAccountPermission)
            {
                return Array.Empty<string>();
            }

            if (string.Equals(accountType, "Receivable", StringComparison.OrdinalIgnoreCase)
                || string.Equals(accountType, "Payable", StringComparison.OrdinalIgnoreCase))
            {
                return allPartyTypes
                    .Where(p => string.Equals(p.AccountType, accountType, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(p.PartyTypeName, "Employee", StringComparison.OrdinalIgnoreCase))
                    .Select(p => p.PartyTypeName)
                    .ToList();
            }
        }

        return allPartyTypes.Select(p => p.PartyTypeName).ToList();
    }

    /// <summary>
    /// Validates a Request for Quotation <c>send_supplier_emails</c> request per ERPNext PR #65960
    /// (<c>request_for_quotation.py: send_supplier_emails</c>): requires portal enabled and RFQ
    /// <c>write</c> permission, returning <c>true</c> only when the RFQ is submitted.
    /// </summary>
    public static bool ValidateRfqSendSupplierEmailsRequest(
        bool isPortalEnabled,
        bool hasRfqWritePermission,
        bool isSubmitted)
    {
        if (!isPortalEnabled)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Supplier portal is not enabled for Request for Quotation.");
        }

        if (!hasRfqWritePermission)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Write permission on Request for Quotation is required to send supplier emails.");
        }

        return isSubmitted;
    }

    /// <summary>
    /// Enforces Account role and Company user permissions for <c>get_income_account</c> and
    /// <c>get_expense_account</c> queries per ERPNext PR #65940 (<c>queries.py</c>):
    /// throws when the caller lacks Account permission, then restricts matching accounts to
    /// <paramref name="requestedCompanyId"/> and <paramref name="allowedCompanyIds"/>.
    /// </summary>
    public static IReadOnlyList<(Guid AccountId, Guid CompanyId, string AccountName)> FilterPermittedAccountsForQuery(
        bool hasAccountRolePermission,
        Guid? requestedCompanyId,
        IReadOnlySet<Guid>? allowedCompanyIds,
        IEnumerable<(Guid AccountId, Guid CompanyId, string AccountName)>? accounts)
    {
        if (!hasAccountRolePermission)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Not permitted to query Account.");
        }

        if (accounts == null)
        {
            return Array.Empty<(Guid AccountId, Guid CompanyId, string AccountName)>();
        }

        var query = accounts;
        if (requestedCompanyId.HasValue)
        {
            query = query.Where(a => a.CompanyId == requestedCompanyId.Value);
        }

        if (allowedCompanyIds != null)
        {
            query = query.Where(a => allowedCompanyIds.Contains(a.CompanyId));
        }

        return query.ToList();
    }

    /// <summary>
    /// Enforces read permissions on both <c>Payment Entry</c> and <c>Journal Entry</c> (plus optional
    /// company scope) before exposing advance entries on an invoice per ERPNext PR #66229
    /// (<c>accounts_controller.py: set_advances</c>).
    /// </summary>
    public static void ValidateGetAdvancesAccess(
        bool ignorePermissions,
        bool hasPaymentEntryReadPermission,
        bool hasJournalEntryReadPermission,
        Guid? companyId = null,
        IReadOnlySet<Guid>? allowedCompanyIds = null)
    {
        if (ignorePermissions)
            return;

        if (!hasPaymentEntryReadPermission || !hasJournalEntryReadPermission)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "You need read permission on Payment Entry and Journal Entry to get advances.");
        }

        if (companyId.HasValue
            && allowedCompanyIds != null
            && allowedCompanyIds.Count > 0
            && !allowedCompanyIds.Contains(companyId.Value))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("companyId", companyId.Value)
                .WithData("detail", $"Not permitted to fetch advances for company {companyId.Value}.");
        }
    }

    private static readonly HashSet<string> JournalOutstandingAllowedDoctypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Journal Entry", "JournalEntry",
        "Sales Invoice", "SalesInvoice",
        "Purchase Invoice", "PurchaseInvoice"
    };

    /// <summary>
    /// Guards Journal Entry <c>get_outstanding</c> reference lookups per ERPNext PR #69481
    /// (<c>journal_entry.py: get_outstanding</c>): returns <c>false</c> for unsupported doctypes,
    /// and throws when the caller lacks read permission on the referenced document.
    /// </summary>
    public static bool ValidateJournalEntryOutstandingLookup(
        string? referenceDoctype,
        string? referenceName,
        bool hasDocumentReadPermission)
    {
        if (string.IsNullOrWhiteSpace(referenceDoctype)
            || !JournalOutstandingAllowedDoctypes.Contains(referenceDoctype.Trim()))
        {
            return false;
        }

        if (!hasDocumentReadPermission)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("doctype", referenceDoctype)
                .WithData("docname", referenceName ?? string.Empty)
                .WithData("detail", $"Not permitted to read {referenceDoctype} {referenceName}.");
        }

        return true;
    }

    /// <summary>
    /// Validates that submitted transaction rows do not reference closed source document rows
    /// per ERPNext PR #69155 (<c>StatusUpdater.validate_closed_source_items</c>):
    /// allows returns against closed source rows, and skips rows with an excluded secondary link
    /// (e.g. a Purchase Invoice row billing a Purchase Receipt after its Purchase Order row closed).
    /// </summary>
    public static void ValidateClosedSourceRows(
        bool isSubmitted,
        bool isReturn,
        IEnumerable<(int RowIdx, Guid? SourceRowId, bool HasExcludedSecondaryLink)> rows,
        IReadOnlySet<Guid>? closedSourceRowIds)
    {
        if (!isSubmitted || isReturn || rows == null || closedSourceRowIds == null || closedSourceRowIds.Count == 0)
            return;

        foreach (var row in rows)
        {
            if (row.HasExcludedSecondaryLink || !row.SourceRowId.HasValue)
                continue;

            if (closedSourceRowIds.Contains(row.SourceRowId.Value))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("rowIdx", row.RowIdx)
                    .WithData("detail", $"Row #{row.RowIdx}: Source document row is closed and cannot be referenced.");
            }
        }
    }

    /// <summary>
    /// Encodes the Sales Person name query parameter when building the linked Customers list URL
    /// per ERPNext PR #69641 (<c>sales_person.py</c>).
    /// </summary>
    public static string BuildLinkedCustomersUrlForSalesPerson(string customersListUrl, string salesPersonName)
    {
        return $"{customersListUrl}?sales_person={Uri.EscapeDataString(salesPersonName ?? string.Empty)}";
    }

    /// <summary>
    /// Enforces read permission on both <c>Account</c> and (when provided) <c>Bank Account</c>
    /// in Bank Clearance and its summary report per ERPNext PR #62752 (<c>bank_clearance.py</c>).
    /// </summary>
    public static void ValidateBankClearanceAccess(
        Guid? accountId,
        bool hasAccountReadPermission,
        Guid? bankAccountId = null,
        bool hasBankAccountReadPermission = true)
    {
        if (!accountId.HasValue || accountId.Value == Guid.Empty)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Account is mandatory to get payment entries.");
        }

        if (!hasAccountReadPermission)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("accountId", accountId.Value)
                .WithData("detail", $"Not permitted to read Account {accountId.Value}.");
        }

        if (bankAccountId.HasValue && bankAccountId.Value != Guid.Empty && !hasBankAccountReadPermission)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("bankAccountId", bankAccountId.Value)
                .WithData("detail", $"Not permitted to read Bank Account {bankAccountId.Value}.");
        }
    }

    /// <summary>
    /// Enforces read permission on a <c>Process Payment Reconciliation</c> document before returning
    /// its reconciled count per ERPNext PR #65793 (<c>process_payment_reconciliation.py</c>).
    /// </summary>
    public static void ValidateProcessPaymentReconciliationReadAccess(
        string? documentName,
        bool hasDocumentReadPermission)
    {
        if (!string.IsNullOrWhiteSpace(documentName) && !hasDocumentReadPermission)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("documentName", documentName)
                .WithData("detail", $"Not permitted to read Process Payment Reconciliation {documentName}.");
        }
    }

    /// <summary>
    /// Determines whether rendering a billing address during party details lookup requires Address read
    /// permission per ERPNext PR #69646 (<c>party.py: set_address_details</c>):
    /// skips permission checks only when <paramref name="ignorePermissions"/> is true OR the address
    /// is linked to the transaction's own company (<paramref name="isLinkedToCompany"/>).
    /// </summary>
    public static void ValidateBillingAddressRenderAccess(
        bool ignorePermissions,
        bool isLinkedToCompany,
        bool hasAddressReadPermission,
        string? addressName = null)
    {
        var checkPermissions = !ignorePermissions && !isLinkedToCompany;
        if (checkPermissions && !hasAddressReadPermission)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("address", addressName ?? string.Empty)
                .WithData("detail", $"Not permitted to read Address {addressName}.");
        }
    }

    /// <summary>
    /// Enforces both <c>Sales Order</c> read permission and <c>Production Plan</c> create permission
    /// before creating a Production Plan from a Sales Order per ERPNext PR #70096
    /// (<c>sales_order/mapper.py: make_production_plan</c>).
    /// </summary>
    public static void ValidateMakeProductionPlanAccess(
        bool hasSalesOrderReadPermission,
        bool hasProductionPlanCreatePermission,
        string? salesOrderNumber = null)
    {
        if (!hasSalesOrderReadPermission)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("salesOrder", salesOrderNumber ?? string.Empty)
                .WithData("detail", $"Not permitted to read Sales Order {salesOrderNumber}.");
        }

        if (!hasProductionPlanCreatePermission)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Not permitted to create Production Plan.");
        }
    }

    /// <summary>
    /// Determines which post-repricing validations must run during submitted order <c>Update Items</c>
    /// per ERPNext PR #70103 (<c>child_item_update.py: ChildItemUpdater</c>):
    /// - <c>ValidateMaxDiscount</c>: runs on <c>Sales Order</c> and <c>Quotation</c>.
    /// - <c>ValidateMaintainSameRate</c>: runs on <c>Sales Order</c> and <c>Purchase Order</c>.
    /// </summary>
    public static (bool ValidateMaxDiscount, bool ValidateMaintainSameRate) GetUpdateItemsValidationFlags(string? parentDoctype)
    {
        var normalized = parentDoctype?.Trim() ?? string.Empty;
        var validateMaxDiscount =
            string.Equals(normalized, "Sales Order", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "SalesOrder", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "Quotation", StringComparison.OrdinalIgnoreCase);

        var validateSameRate =
            string.Equals(normalized, "Sales Order", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "SalesOrder", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "Purchase Order", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "PurchaseOrder", StringComparison.OrdinalIgnoreCase);

        return (validateMaxDiscount, validateSameRate);
    }

    /// <summary>
    /// Blocks changing the item code of an existing child row during submitted order <c>Update Items</c>
    /// per ERPNext PR #70232 (<c>child_item_update.py: _validate_item_codes_unchanged</c>):
    /// callers must remove the row and add a new one instead.
    /// </summary>
    public static void ValidateUpdateItemsCodesUnchanged(
        IReadOnlyDictionary<Guid, (int RowIdx, string ItemCode)> existingRowsById,
        IEnumerable<(Guid? RowId, string? ItemCode)> updatedRows)
    {
        if (existingRowsById == null || updatedRows == null)
            return;

        foreach (var row in updatedRows)
        {
            if (!row.RowId.HasValue || !existingRowsById.TryGetValue(row.RowId.Value, out var existing))
                continue;

            if (!string.IsNullOrWhiteSpace(row.ItemCode)
                && !string.Equals(row.ItemCode.Trim(), existing.ItemCode?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("rowIdx", existing.RowIdx)
                    .WithData("existingItemCode", existing.ItemCode ?? string.Empty)
                    .WithData("newItemCode", row.ItemCode.Trim())
                    .WithData("detail",
                        $"Row #{existing.RowIdx}: Cannot change the item of an existing row from {existing.ItemCode} to {row.ItemCode.Trim()}. Remove the row and add a new one instead.");
            }
        }
    }

    private static readonly HashSet<string> AllowedPortalOrderDoctypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Quotation",
        "Sales Order",
        "SalesOrder",
        "Delivery Note",
        "DeliveryNote",
        "Sales Invoice",
        "SalesInvoice",
        "Supplier Quotation",
        "SupplierQuotation",
        "Purchase Order",
        "PurchaseOrder",
        "Purchase Invoice",
        "PurchaseInvoice"
    };

    /// <summary>
    /// Restricts portal order page lookups to permitted transaction doctypes per ERPNext PR #70125
    /// (<c>templates/pages/order.py: PORTAL_ORDER_DOCTYPES</c>).
    /// </summary>
    public static void ValidatePortalOrderDoctype(string? doctype)
    {
        var normalized = doctype?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(normalized) || !AllowedPortalOrderDoctypes.Contains(normalized))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("doctype", normalized)
                .WithData("detail", $"Doctype '{normalized}' is not permitted on the portal order page.");
        }
    }

    /// <summary>
    /// Sanitizes HTML/rich text entered via Update Items descriptions or Purchase Invoice hold comments
    /// per ERPNext PR #62747 (<c>child_item_update.py</c> &amp; <c>purchase_invoice.py</c>):
    /// strips <c>&lt;script&gt;</c>/<c>&lt;iframe&gt;</c> blocks, inline <c>on*</c> event handlers,
    /// and <c>javascript:</c> URIs.
    /// </summary>
    public static string SanitizeRichTextInput(string? rawHtml)
    {
        if (string.IsNullOrEmpty(rawHtml))
            return string.Empty;

        var sanitized = System.Text.RegularExpressions.Regex.Replace(
            rawHtml,
            @"<(script|iframe|object|embed)\b[^>]*>[\s\S]*?</\1>",
            string.Empty,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        sanitized = System.Text.RegularExpressions.Regex.Replace(
            sanitized,
            @"<(script|iframe|object|embed)\b[^>]*/?>",
            string.Empty,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        sanitized = System.Text.RegularExpressions.Regex.Replace(
            sanitized,
            @"\s+on[a-z]+\s*=\s*(""[^""]*""|'[^']*'|[^\s>]+)",
            string.Empty,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        sanitized = System.Text.RegularExpressions.Regex.Replace(
            sanitized,
            @"javascript\s*:",
            string.Empty,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        return sanitized;
    }

    /// <summary>
    /// Selects the earliest schedule date across buying document rows normalizing to date-only values
    /// per ERPNext PR #69359 (<c>buying_controller.py</c>).
    /// </summary>
    public static DateTime? ResolveEarliestItemScheduleDate(IEnumerable<DateTime?>? itemScheduleDates)
    {
        if (itemScheduleDates == null)
            return null;

        DateTime? earliest = null;
        foreach (var dt in itemScheduleDates)
        {
            if (!dt.HasValue)
                continue;

            var d = dt.Value.Date;
            if (!earliest.HasValue || d < earliest.Value)
                earliest = d;
        }

        return earliest;
    }

    /// <summary>
    /// Always sanitizes portal order Terms &amp; Conditions HTML unconditionally (<c>always_sanitize=True</c>)
    /// per ERPNext PR #69515 (<c>templates/pages/order.html</c>).
    /// </summary>
    public static string SanitizePortalOrderTerms(string? termsHtml)
    {
        return SanitizeRichTextInput(termsHtml);
    }

    /// <summary>
    /// Filters portal order document fields when a Desk user accesses the portal order page via
    /// document read permission rather than customer website permission per ERPNext PR #70100
    /// (<c>templates/pages/order.py: apply_fieldlevel_read_permissions</c>):
    /// - Rejects when neither website permission nor document read permission is held.
    /// - When website permission is held, returns all fields unchanged.
    /// - When only Desk document read permission is held, hides fields not in <paramref name="readableFields"/>.
    /// </summary>
    public static Dictionary<string, object?> ApplyPortalOrderFieldReadPermissions(
        IReadOnlyDictionary<string, object?> documentFields,
        bool hasWebsitePermission,
        bool hasDocumentReadPermission,
        IReadOnlySet<string>? readableFields)
    {
        if (!hasWebsitePermission && !hasDocumentReadPermission)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Not Permitted to access this portal order.");
        }

        if (documentFields == null)
        {
            return new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        }

        if (hasWebsitePermission || readableFields == null)
        {
            return new Dictionary<string, object?>(documentFields, StringComparer.OrdinalIgnoreCase);
        }

        var filtered = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in documentFields)
        {
            if (readableFields.Contains(key))
            {
                filtered[key] = value;
            }
        }

        return filtered;
    }

    /// <summary>
    /// Determines whether coupon savings may be displayed on the portal order page per ERPNext PR #70100
    /// (<c>order_taxes.html</c>): requires a coupon code AND that <c>price_list_rate</c>, <c>qty</c>,
    /// and <c>discount_percentage</c> are all readable (non-null numeric values) on every item row.
    /// </summary>
    public static bool CanDisplayPortalCouponSavings(
        string? couponCode,
        IEnumerable<(decimal? PriceListRate, decimal? Qty, decimal? DiscountPercentage)>? items)
    {
        if (string.IsNullOrWhiteSpace(couponCode))
        {
            return false;
        }

        if (items == null)
        {
            return true;
        }

        return items.All(i => i.PriceListRate.HasValue && i.Qty.HasValue && i.DiscountPercentage.HasValue);
    }

    /// <summary>
    /// Always enforces user permissions on direct employee search queries without honoring any
    /// caller-supplied <c>ignore_user_permissions</c> bypass per ERPNext PR #70007 (<c>queries.py: employee_query</c>).
    /// </summary>
    public static IReadOnlyList<Guid> EnforceEmployeeQueryUserPermissions(
        IEnumerable<Guid> employeeIds,
        IReadOnlySet<Guid>? permittedEmployeeIds)
    {
        if (employeeIds == null)
            return Array.Empty<Guid>();

        if (permittedEmployeeIds == null)
            return employeeIds.ToList();

        return employeeIds.Where(id => permittedEmployeeIds.Contains(id)).ToList();
    }

    /// <summary>
    /// Evaluates Issue portal website permission per ERPNext PR #70072 (<c>issue.py: has_website_permission</c>):
    /// returns <c>false</c> immediately for <c>Guest</c> users before checking <c>raised_by</c>.
    /// </summary>
    public static bool HasIssueWebsitePermission(string? user, string? raisedBy, bool hasContactPermission)
    {
        var normalizedUser = user?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(normalizedUser)
            || string.Equals(normalizedUser, "Guest", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(raisedBy?.Trim(), normalizedUser, StringComparison.OrdinalIgnoreCase))
            return true;

        return hasContactPermission;
    }

    /// <summary>
    /// Restricts the <c>Customer</c> role on <c>Territory</c> to <c>select</c>-only access
    /// per ERPNext PR #67235 (<c>territory.json</c> / <c>territory.py</c>): denies read, email,
    /// export, print, report, and share.
    /// </summary>
    public static bool HasCustomerTerritoryActionPermission(string? action)
    {
        return string.Equals(action?.Trim(), "select", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// HTML-escapes bank transaction description, reference number, and party columns displayed in the
    /// Bank Reconciliation Tool data table and dialog per ERPNext PR #69576 (<c>data_table_manager.js</c>
    /// &amp; <c>dialog_manager.js</c>).
    /// </summary>
    public static string EscapeHtmlForGridCell(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        return System.Net.WebUtility.HtmlEncode(value);
    }

    /// <summary>
    /// Enforces guest endpoint rate limiting per ERPNext PR #69686
    /// (<c>help_search / guest whitelisted endpoints: @rate_limit(limit=30, seconds=60)</c>).
    /// Rejects calls once <paramref name="requestsInWindow"/> exceeds <paramref name="maxRequestsPerWindow"/>.
    /// </summary>
    public static void ValidateGuestEndpointRateLimit(
        int requestsInWindow,
        int maxRequestsPerWindow = 30)
    {
        if (maxRequestsPerWindow <= 0 || requestsInWindow > maxRequestsPerWindow)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("requestsInWindow", requestsInWindow)
                .WithData("maxRequestsPerWindow", maxRequestsPerWindow)
                .WithData("detail",
                    $"Guest endpoint rate limit exceeded ({requestsInWindow}/{maxRequestsPerWindow} requests per window).");
        }
    }

    /// <summary>
    /// Resolves <c>plc_conversion_rate</c> alongside <c>conversion_rate</c> per ERPNext PR #70521
    /// (<c>accounts_controller.py: set_price_list_currency</c>):
    /// - Sets <c>plc_conversion_rate = 1</c> when <paramref name="priceListCurrency"/> matches <paramref name="companyCurrency"/>.
    /// - Fetches the price-list exchange rate only when <paramref name="priceListCurrency"/> differs from
    ///   <paramref name="documentCurrency"/> and either the rate is missing/zero or the price-list currency changed.
    /// - Always keeps <c>plc_conversion_rate == conversion_rate</c> whenever <paramref name="priceListCurrency"/>
    ///   equals <paramref name="documentCurrency"/>.
    /// </summary>
    public static (decimal ConversionRate, decimal PlcConversionRate) ResolvePriceListConversionRate(
        string companyCurrency,
        string? documentCurrency,
        decimal currentConversionRate,
        string? priceListCurrency,
        decimal currentPlcConversionRate,
        string? previousPriceListCurrency,
        Func<string, string, decimal> fetchExchangeRate)
    {
        var docCurr = string.IsNullOrWhiteSpace(documentCurrency) ? companyCurrency : documentCurrency.Trim();
        var plcCurr = string.IsNullOrWhiteSpace(priceListCurrency) ? docCurr : priceListCurrency.Trim();
        var compCurr = companyCurrency.Trim();

        var conversionRate = string.Equals(docCurr, compCurr, StringComparison.OrdinalIgnoreCase)
            ? 1m
            : (currentConversionRate > 0m ? currentConversionRate : fetchExchangeRate(docCurr, compCurr));

        decimal plcRate;
        if (string.Equals(plcCurr, compCurr, StringComparison.OrdinalIgnoreCase))
        {
            plcRate = 1m;
        }
        else if (!string.Equals(plcCurr, docCurr, StringComparison.OrdinalIgnoreCase)
            && (currentPlcConversionRate <= 0m
                || (!string.IsNullOrWhiteSpace(previousPriceListCurrency)
                    && !string.Equals(previousPriceListCurrency.Trim(), plcCurr, StringComparison.OrdinalIgnoreCase))))
        {
            plcRate = fetchExchangeRate(plcCurr, compCurr);
        }
        else
        {
            plcRate = currentPlcConversionRate;
        }

        if (string.Equals(plcCurr, docCurr, StringComparison.OrdinalIgnoreCase))
        {
            plcRate = conversionRate;
        }

        return (conversionRate, plcRate);
    }

    /// <summary>
    /// Rejects Receivable/Payable party accounts used as Income, Expense, or Tax &amp; Charges account
    /// (ERPNext PR #66608: <c>taxes.py:validate_account_is_not_party_account</c>).
    /// </summary>
    public static void ValidateAccountIsNotPartyAccount(
        int rowIdx,
        string accountLabel,
        AccountSubType? accountSubType,
        string? context = null)
    {
        if (accountSubType is not (AccountSubType.AccountsReceivable or AccountSubType.AccountsPayable))
        {
            return;
        }

        var partyAccountType = accountSubType == AccountSubType.AccountsReceivable ? "Receivable" : "Payable";
        var ctx = string.IsNullOrWhiteSpace(context) ? string.Empty : $"{context.Trim()} ";
        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
            .WithData("row", rowIdx)
            .WithData("account", accountLabel)
            .WithData("accountType", partyAccountType)
            .WithData("detail",
                $"Row {rowIdx}: {accountLabel} is a {partyAccountType} account and cannot be used as {ctx}Account. Please select a different account.");
    }

    /// <summary>
    /// Validates user company permission on report filter inputs per ERPNext PR #71175
    /// (<c>trial_balance.py: validate_company_permission</c>):
    /// - Only <c>null</c> or empty string (<c>""</c>) bypasses the check (falsy strings like <c>"0"</c>
    ///   or <c>"false"</c> are still checked rather than silently bypassing SQL filters).
    /// - When <paramref name="allowedCompanies"/> is non-empty, rejects any company not in the allowed set.
    /// </summary>
    public static void ValidateReportCompanyPermission(
        string? companyFilter,
        IReadOnlyCollection<string>? allowedCompanies)
    {
        if (companyFilter == null || companyFilter.Length == 0)
        {
            return;
        }

        if (allowedCompanies == null || allowedCompanies.Count == 0)
        {
            return;
        }

        if (!allowedCompanies.Contains(companyFilter, StringComparer.OrdinalIgnoreCase))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("company", companyFilter)
                .WithData("detail", $"Not permitted to access report data for Company {companyFilter}.");
        }
    }

    /// <summary>
    /// Strongly-typed GUID overload of <see cref="ValidateReportCompanyPermission(string?, IReadOnlyCollection{string}?)"/>
    /// per ERPNext PR #71175.
    /// </summary>
    public static void ValidateReportCompanyPermission(
        Guid? requestedCompanyId,
        IReadOnlyCollection<Guid>? allowedCompanyIds)
    {
        if (!requestedCompanyId.HasValue || requestedCompanyId.Value == Guid.Empty)
        {
            return;
        }

        if (allowedCompanyIds == null || allowedCompanyIds.Count == 0)
        {
            return;
        }

        if (!allowedCompanyIds.Contains(requestedCompanyId.Value))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("companyId", requestedCompanyId.Value)
                .WithData("detail", $"Not permitted to access report data for Company {requestedCompanyId.Value}.");
        }
    }

    /// <summary>
    /// Rounds a regional whole-unit tax amount using the configured midpoint rounding mode
    /// per ERPNext PR #70473 (<c>taxes_and_totals.py: round_off_totals / round_off_base_values</c>):
    /// replaces hardcoded banker's rounding with Frappe's <c>rounded()</c> (commercial half-away-from-zero
    /// by default, or banker's half-to-even when configured), then rounds to currency precision.
    /// </summary>
    public static decimal RoundRegionalTaxAmount(
        decimal taxAmount,
        bool isRoundOffApplicableAccount,
        int precision = 2,
        bool useCommercialRounding = true)
    {
        var mode = useCommercialRounding ? MidpointRounding.AwayFromZero : MidpointRounding.ToEven;
        var effective = isRoundOffApplicableAccount
            ? Math.Round(taxAmount, 0, mode)
            : taxAmount;

        return Math.Round(effective, Math.Max(0, precision), mode);
    }

    /// <summary>
    /// Validates candidate DocTypes for a Transaction Deletion Record per ERPNext PR #70514
    /// (<c>transaction_deletion_record.py: validate_doctypes_to_delete</c>):
    /// rejects any DocType in <paramref name="protectedDocTypes"/> OR in <paramref name="excludedDocTypes"/>
    /// (<c>doctypes_to_be_ignored</c>) on the server side.
    /// </summary>
    public static void ValidateTransactionDeletionDocTypes(
        IEnumerable<string> docTypesToDelete,
        IReadOnlySet<string> protectedDocTypes,
        IReadOnlySet<string> excludedDocTypes)
    {
        if (docTypesToDelete == null)
            return;

        foreach (var docType in docTypesToDelete)
        {
            if (string.IsNullOrWhiteSpace(docType))
                continue;

            var name = docType.Trim();
            if (protectedDocTypes != null && protectedDocTypes.Contains(name))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("docType", name)
                    .WithData("detail", $"Cannot delete {name}, it is a protected DocType.");
            }

            if (excludedDocTypes != null && excludedDocTypes.Contains(name))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("docType", name)
                    .WithData("detail", $"Cannot delete {name}, it is in the Excluded DocTypes list.");
            }
        }
    }

    /// <summary>
    /// Filters CSV-imported DocTypes for a Transaction Deletion Record per ERPNext PR #70514,
    /// skipping both protected and excluded DocTypes with clear diagnostic reasons.
    /// </summary>
    public static (IReadOnlyList<string> Imported, IReadOnlyList<string> Skipped)
        FilterTransactionDeletionCsvImport(
            IEnumerable<string> csvDocTypes,
            IReadOnlySet<string> protectedDocTypes,
            IReadOnlySet<string> excludedDocTypes)
    {
        var imported = new List<string>();
        var skipped = new List<string>();

        if (csvDocTypes == null)
            return (imported, skipped);

        foreach (var raw in csvDocTypes)
        {
            var name = raw?.Trim();
            if (string.IsNullOrWhiteSpace(name))
                continue;

            if (protectedDocTypes != null && protectedDocTypes.Contains(name))
            {
                skipped.Add($"{name}: Protected DocType");
                continue;
            }

            if (excludedDocTypes != null && excludedDocTypes.Contains(name))
            {
                skipped.Add($"{name}: Excluded DocType");
                continue;
            }

            imported.Add(name);
        }

        return (imported, skipped);
    }

    /// <summary>
    /// Determines whether <c>Maintain Same Rate</c> / <c>Maintain Same Sales Rate</c> applies
    /// per ERPNext PR #67150 (<c>get_item_details.py: maintain_same_rate_enabled</c> /
    /// <c>transaction_base.py: validate_rate_with_reference_doc</c>):
    /// - Skips return documents and true same-company internal transfers
    ///   (<paramref name="isInternalParty"/> &amp;&amp; <paramref name="companyId"/> == <paramref name="representsCompanyId"/>).
    /// - Inter-company transactions between distinct companies STILL enforce same-rate validation.
    /// </summary>
    public static bool ShouldEnforceMaintainSameRate(
        bool maintainSameRateSetting,
        bool isReturn,
        bool isInternalParty,
        Guid? companyId,
        Guid? representsCompanyId)
    {
        if (!maintainSameRateSetting || isReturn)
            return false;

        var isSameCompanyTransfer = isInternalParty
            && companyId.HasValue
            && companyId.Value != Guid.Empty
            && representsCompanyId.HasValue
            && companyId.Value == representsCompanyId.Value;

        return !isSameCompanyTransfer;
    }

    /// <summary>
    /// Validates that a return document's currency matches the original document's currency
    /// per ERPNext PR #71769 (<c>sales_and_purchase_return.py: validate_return_against</c>),
    /// preventing mismatched-currency returns even when inter-company counterpart references are absent.
    /// </summary>
    public static void ValidateReturnCurrencyMatchesOriginal(
        string docType,
        string? returnAgainstReference,
        string? returnCurrency,
        string? originalCurrency)
    {
        if (string.IsNullOrWhiteSpace(returnAgainstReference) || string.IsNullOrWhiteSpace(originalCurrency))
        {
            return;
        }

        if (!string.Equals(returnCurrency?.Trim(), originalCurrency.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("docType", docType)
                .WithData("returnAgainst", returnAgainstReference)
                .WithData("returnCurrency", returnCurrency ?? string.Empty)
                .WithData("originalCurrency", originalCurrency)
                .WithData("detail", $"Currency must be same as {docType} {returnAgainstReference} ({originalCurrency}).");
        }
    }

    /// <summary>
    /// Resolves overflow validation vs warning policy for StatusUpdater links per ERPNext PR #70305
    /// (<c>status_updater.py</c>, <c>purchase_order.py</c>, <c>pick_list.py</c>,
    /// <c>purchase_receipt.py</c>, <c>purchase_invoice.py</c>, <c>subcontracting_receipt.py</c>):
    /// - Replaces coarse <c>validate_qty=False</c> with granular <c>validate_overflow=False</c> so
    ///   non-overflow checks remain active.
    /// - <c>PurchaseOrder -> SupplierQuotation</c>: Supplier Quotation is a price offer, so ordering
    ///   above quoted qty is allowed (<c>ValidateOverflow = false</c>) with a warning (<c>WarnOnOverflow = true</c>).
    /// - <c>PickList / PurchaseReceipt / PurchaseInvoice -> MaterialRequest</c> and return
    ///   <c>SubcontractingReceipt -> SubcontractingReceipt</c> skip overflow (<c>ValidateOverflow = false</c>).
    /// - Allowance-rule messaging applies to all target doctypes except <c>Packed Item</c>.
    /// </summary>
    public static StatusUpdaterOverflowPolicy EvaluateStatusUpdaterOverflowPolicy(
        string? sourceDocType,
        string? targetDocType,
        bool isReturn = false)
    {
        var source = NormalizeDocType(sourceDocType);
        var target = NormalizeDocType(targetDocType);

        var enforceAllowanceRules = !string.Equals(target, "PackedItem", StringComparison.OrdinalIgnoreCase);

        if (string.Equals(source, "PurchaseOrder", StringComparison.OrdinalIgnoreCase)
            && string.Equals(target, "SupplierQuotation", StringComparison.OrdinalIgnoreCase))
        {
            return new StatusUpdaterOverflowPolicy(
                ValidateOverflow: false,
                WarnOnOverflow: true,
                EnforceAllowanceRules: enforceAllowanceRules);
        }

        var skipOverflow =
            (string.Equals(target, "MaterialRequest", StringComparison.OrdinalIgnoreCase)
                && (string.Equals(source, "PickList", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(source, "PurchaseReceipt", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(source, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase)))
            || (isReturn
                && string.Equals(source, "SubcontractingReceipt", StringComparison.OrdinalIgnoreCase)
                && string.Equals(target, "SubcontractingReceipt", StringComparison.OrdinalIgnoreCase));

        return new StatusUpdaterOverflowPolicy(
            ValidateOverflow: !skipOverflow,
            WarnOnOverflow: false,
            EnforceAllowanceRules: enforceAllowanceRules);
    }

    /// <summary>
    /// Determines whether overflow warnings should be emitted per ERPNext PR #70305
    /// (<c>purchase_order.py: validate</c> and <c>child_item_update.py: ChildItemUpdater</c>):
    /// runs on Draft save, and during submitted <c>Update Items</c> whenever qty, row set, or
    /// conversion factor changed.
    /// </summary>
    public static bool ShouldWarnAboutOverflow(
        bool isDraftSave,
        bool isUpdateItems,
        bool anyQtyChanged,
        bool itemsAddedOrRemoved,
        bool anyConversionFactorChanged)
    {
        return isDraftSave || (isUpdateItems && (anyQtyChanged || itemsAddedOrRemoved || anyConversionFactorChanged));
    }

    /// <summary>
    /// Builds non-blocking overflow warnings for target rows where ordering above target qty is
    /// permitted (e.g. Purchase Order against Supplier Quotation) per ERPNext PR #70305
    /// (<c>status_updater.py: warn_about_rows_over_target_qty</c>):
    /// - Aggregates rows by target row ID and orders warnings by first source row index.
    /// - Adds current document row quantities only when <paramref name="isDraft"/> is true
    ///   (submitted documents are already counted in <c>CurrentFulfilledQty</c>).
    /// </summary>
    public static IReadOnlyList<TargetQtyOverflowWarning> BuildTargetQtyOverflowWarnings(
        bool isDraft,
        string targetParentDocType,
        IEnumerable<TargetQtyOverflowSourceRow>? sourceRows,
        IReadOnlyDictionary<Guid, TargetQtyOverflowSnapshot>? targetsById,
        int precision = 3)
    {
        if (sourceRows == null || targetsById == null || targetsById.Count == 0)
        {
            return Array.Empty<TargetQtyOverflowWarning>();
        }

        var rowsByTarget = new Dictionary<Guid, List<TargetQtyOverflowSourceRow>>();
        foreach (var row in sourceRows)
        {
            if (row.TargetRowId == Guid.Empty)
            {
                continue;
            }

            if (!rowsByTarget.TryGetValue(row.TargetRowId, out var list))
            {
                list = new List<TargetQtyOverflowSourceRow>();
                rowsByTarget[row.TargetRowId] = list;
            }

            list.Add(row);
        }

        if (rowsByTarget.Count == 0)
        {
            return Array.Empty<TargetQtyOverflowWarning>();
        }

        var warnings = new List<TargetQtyOverflowWarning>();
        var orderedTargets = rowsByTarget
            .Where(kv => targetsById.ContainsKey(kv.Key))
            .OrderBy(kv => kv.Value[0].RowIdx);

        foreach (var (targetRowId, rows) in orderedTargets)
        {
            var target = targetsById[targetRowId];
            var totalFulfilled = target.CurrentFulfilledQty;
            if (isDraft)
            {
                totalFulfilled += rows.Sum(r => r.Qty);
            }

            var overQty = Math.Round(totalFulfilled - target.TargetRefQty, precision, MidpointRounding.AwayFromZero);
            if (overQty > 0m)
            {
                var firstRow = rows[0];
                var message =
                    $"Row #{firstRow.RowIdx}: Item {firstRow.ItemCode} exceeds the quantity in {targetParentDocType} {target.ParentNumber} by {overQty} {firstRow.Uom}, counting all documents made against it.";
                warnings.Add(new TargetQtyOverflowWarning(
                    firstRow.RowIdx,
                    firstRow.ItemCode,
                    targetParentDocType,
                    target.ParentNumber,
                    overQty,
                    firstRow.Uom,
                    message));
            }
        }

        return warnings;
    }

    private static string NormalizeDocType(string? docType)
    {
        return (docType ?? string.Empty).Replace(" ", string.Empty).Trim();
    }

    /// <summary>
    /// Converts a portal order item description from HTML to plain text, truncates to
    /// <paramref name="maxLength"/> characters, and HTML-escapes the output per ERPNext PR #71250
    /// (<c>templates/pages/order.html</c>) so malicious item descriptions cannot inject HTML/XSS.
    /// </summary>
    public static string FormatPortalOrderItemDescription(string? htmlDescription, int maxLength = 140)
    {
        if (string.IsNullOrWhiteSpace(htmlDescription))
        {
            return string.Empty;
        }

        // Decode entities first, strip tags, collapse whitespace, truncate, then HTML-encode
        var withoutTags = System.Text.RegularExpressions.Regex.Replace(htmlDescription, "<[^>]*>", " ");
        var decoded = System.Net.WebUtility.HtmlDecode(withoutTags);
        var collapsed = System.Text.RegularExpressions.Regex.Replace(decoded, @"\s+", " ").Trim();

        if (maxLength > 0 && collapsed.Length > maxLength)
        {
            collapsed = collapsed[..maxLength];
        }

        return System.Net.WebUtility.HtmlEncode(collapsed);
    }

    /// <summary>
    /// Validates that a Sales Partner <paramref name="commissionRate"/> lies within <c>[0, 100]</c>
    /// per ERPNext PR #67436 (<c>sales_common.js: calculate_commission</c>), rejecting both negative
    /// rates and rates above 100%.
    /// </summary>
    public static void ValidateCommissionRateRange(decimal commissionRate, string fieldLabel = "Commission Rate")
    {
        if (commissionRate < 0m || commissionRate > 100m)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", fieldLabel)
                .WithData("value", commissionRate)
                .WithData("detail", $"{fieldLabel} must be between 0 and 100.");
        }
    }

    /// <summary>
    /// Filters out Sales Team rows with a blank <c>SalesPerson</c> before Sales Team validation
    /// per ERPNext PR #64842 (<c>SellingController.validate_sales_team</c>), leaving blank rows
    /// to standard mandatory-field validation instead of failing with a misleading duplicate/invalid-row error.
    /// </summary>
    public static IReadOnlyList<string> FilterNonBlankSalesTeamMembers(IEnumerable<string?>? salesPersonNames)
    {
        if (salesPersonNames == null)
        {
            return Array.Empty<string>();
        }

        return salesPersonNames
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!.Trim())
            .ToList();
    }
}

public sealed record StatusUpdaterOverflowPolicy(
    bool ValidateOverflow,
    bool WarnOnOverflow,
    bool EnforceAllowanceRules);

public sealed record TargetQtyOverflowSourceRow(
    int RowIdx,
    Guid TargetRowId,
    string ItemCode,
    decimal Qty,
    string Uom);

public sealed record TargetQtyOverflowSnapshot(
    Guid TargetRowId,
    string ParentNumber,
    decimal TargetRefQty,
    decimal CurrentFulfilledQty);

public sealed record TargetQtyOverflowWarning(
    int RowIdx,
    string ItemCode,
    string TargetParentDocType,
    string TargetParentNumber,
    decimal OverQty,
    string Uom,
    string Message);
