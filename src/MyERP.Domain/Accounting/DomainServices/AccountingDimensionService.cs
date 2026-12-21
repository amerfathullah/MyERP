using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Accounting.DomainServices;

/// <summary>
/// Validates and manages accounting dimensions on GL entries.
/// ERPNext equivalent: accounts/doctype/accounting_dimension/accounting_dimension.py
/// 
/// Responsibilities:
/// 1. Validate mandatory dimensions are set on GL lines before posting
/// 2. Validate dimension values against allow/restrict filters per account
/// 3. Provide enabled dimensions list for transaction forms
/// </summary>
public class AccountingDimensionService : DomainService
{
    private readonly IRepository<AccountingDimension, Guid> _dimensionRepository;
    private readonly IRepository<AccountingDimensionFilter, Guid> _filterRepository;
    private readonly IRepository<GlDimensionValue, Guid> _glDimensionValueRepository;
    private readonly IRepository<Account, Guid> _accountRepository;
    private readonly IRepository<Company, Guid> _companyRepository;
    private List<AccountingDimension>? _enabledDimensionsCache;

    public AccountingDimensionService(
        IRepository<AccountingDimension, Guid> dimensionRepository,
        IRepository<AccountingDimensionFilter, Guid> filterRepository,
        IRepository<GlDimensionValue, Guid> glDimensionValueRepository,
        IRepository<Account, Guid> accountRepository,
        IRepository<Company, Guid> companyRepository)
    {
        _dimensionRepository = dimensionRepository;
        _filterRepository = filterRepository;
        _glDimensionValueRepository = glDimensionValueRepository;
        _accountRepository = accountRepository;
        _companyRepository = companyRepository;
    }

    /// <summary>
    /// Clears cached accounting dimension lookups after dimension updates
    /// (ERPNext PR #65679 / commit 51624525a5).
    /// </summary>
    public void ClearCache()
    {
        _enabledDimensionsCache = null;
    }

    /// <summary>
    /// Returns all enabled dimensions, optionally scoped by company.
    /// Global dimensions (CompanyId=null) are always included.
    /// Caches repeated transaction lookups per service instance and returns a fresh list copy
    /// per ERPNext PR #65679 (commit 51624525a5).
    /// </summary>
    public async Task<List<AccountingDimension>> GetEnabledDimensionsAsync(Guid? companyId = null)
    {
        _enabledDimensionsCache ??= await _dimensionRepository.GetListAsync(d => d.IsEnabled);

        if (companyId == null)
            return new List<AccountingDimension>(_enabledDimensionsCache);

        // Global (no company) + company-specific dimensions
        return _enabledDimensionsCache.Where(d => d.CompanyId == null || d.CompanyId == companyId).ToList();
    }

    /// <summary>
    /// Returns only mandatory dimensions for a company.
    /// </summary>
    public async Task<List<AccountingDimension>> GetMandatoryDimensionsAsync(Guid? companyId = null)
    {
        var enabled = await GetEnabledDimensionsAsync(companyId);
        return enabled.Where(d => d.IsMandatory).ToList();
    }

    /// <summary>
    /// Ensures every GL line posting to a Revenue or Expense (P&amp;L) account carries a cost
    /// center. Per ERPNext's pl_must_have_cost_center(): this is a fixed, always-on rule — unlike
    /// the configurable AccountingDimension "mandatory" flag below, it does not depend on any
    /// company setting and applies to every posting path (there is no repost/PCV bypass in this
    /// codebase to exempt). Balance Sheet accounts (Asset/Liability/Equity) are exempt — they
    /// represent company-wide positions, not department-level activity.
    ///
    /// A line missing a cost center is auto-filled from Company.DefaultCostCenterId first — matches
    /// ERPNext, where every company auto-creates a root cost center and most documents fall back to
    /// it (Company.cost_center) rather than actually requiring the user to pick one every time. Only
    /// throws when neither the line nor the company has a cost center to use.
    /// </summary>
    public async Task ValidatePlAccountsHaveCostCenterAsync(Guid companyId, IReadOnlyList<JournalEntryLine> lines)
    {
        var accountIds = lines.Select(l => l.AccountId).Distinct().ToList();
        var accountQuery = await _accountRepository.GetQueryableAsync();
        var accounts = accountQuery.Where(a => accountIds.Contains(a.Id))
            .Select(a => new { a.Id, a.AccountType, a.AccountName })
            .ToDictionary(a => a.Id);

        Guid? defaultCostCenterId = null;
        var needsDefault = lines.Any(l => !l.CostCenterId.HasValue
            && accounts.TryGetValue(l.AccountId, out var acc)
            && acc.AccountType is AccountType.Revenue or AccountType.Expense);
        if (needsDefault)
        {
            var company = await _companyRepository.FindAsync(companyId);
            defaultCostCenterId = company?.DefaultCostCenterId;
        }

        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.CostCenterId.HasValue) continue;
            if (!accounts.TryGetValue(line.AccountId, out var account)) continue;
            if (account.AccountType is not (AccountType.Revenue or AccountType.Expense)) continue;

            if (defaultCostCenterId.HasValue)
            {
                line.CostCenterId = defaultCostCenterId;
                continue;
            }

            throw new BusinessException(MyERPDomainErrorCodes.CostCenterRequiredForPlAccount)
                .WithData("accountName", account.AccountName)
                .WithData("lineIndex", i + 1);
        }
    }

    /// <summary>
    /// Validates that all mandatory dimensions are set on GL entry lines.
    /// Called before JournalEntry.Post() in the DocumentPostingOrchestrator.
    /// 
    /// Per ERPNext: mandatory dimensions must be filled on every GL line.
    /// Cost center is special: only mandatory on P&L accounts (not Balance Sheet).
    /// </summary>
    public async Task ValidateMandatoryDimensionsAsync(
        Guid companyId,
        IReadOnlyList<JournalEntryLine> lines,
        IReadOnlyList<GlDimensionValue>? dimensionValues = null)
    {
        await ValidatePlAccountsHaveCostCenterAsync(companyId, lines);

        var mandatoryDimensions = await GetMandatoryDimensionsAsync(companyId);
        if (!mandatoryDimensions.Any()) return;

        // Build lookup: lineId → set of filled dimension field names
        var filledDimensions = new Dictionary<Guid, HashSet<string>>();

        if (dimensionValues != null)
        {
            foreach (var dv in dimensionValues)
            {
                if (!filledDimensions.ContainsKey(dv.JournalEntryLineId))
                    filledDimensions[dv.JournalEntryLineId] = new HashSet<string>();
                filledDimensions[dv.JournalEntryLineId].Add(dv.DimensionFieldName);
            }
        }

        // Also check built-in dimension fields on JournalEntryLine itself
        foreach (var line in lines)
        {
            if (!filledDimensions.ContainsKey(line.Id))
                filledDimensions[line.Id] = new HashSet<string>();

            if (line.CostCenterId.HasValue)
                filledDimensions[line.Id].Add("cost_center_id");
            if (line.ProjectId.HasValue)
                filledDimensions[line.Id].Add("project_id");
        }

        // Validate each line has all mandatory dimensions
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var filled = filledDimensions.GetValueOrDefault(line.Id) ?? new HashSet<string>();

            foreach (var dim in mandatoryDimensions)
            {
                if (!filled.Contains(dim.FieldName))
                {
                    throw new BusinessException(MyERPDomainErrorCodes.MandatoryDimensionMissing)
                        .WithData("dimension", dim.Label)
                        .WithData("lineIndex", i + 1)
                        .WithData("accountId", line.AccountId);
                }
            }
        }
    }

    /// <summary>
    /// Returns true when accounting dimension filters must be skipped for a GL voucher type
    /// per ERPNext PR #71415 (<c>general_ledger.save_entries</c>):
    /// Period Closing Voucher entries pass an empty dimension filter map so mandatory/restricted
    /// dimension filters do not block period closing.
    /// </summary>
    public static bool ShouldSkipDimensionFiltersForVoucher(string? voucherType)
    {
        if (string.IsNullOrWhiteSpace(voucherType))
        {
            return false;
        }

        var normalized = voucherType.Replace(" ", string.Empty).Trim();
        return string.Equals(normalized, "PeriodClosingVoucher", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Validates dimension values against allow/restrict filters for specific accounts.
    /// Per ERPNext: certain accounts can only use specific dimension values.
    /// </summary>
    public Task ValidateDimensionFiltersAsync(
        Guid companyId,
        IReadOnlyList<JournalEntryLine> lines,
        IReadOnlyList<GlDimensionValue>? dimensionValues = null)
    {
        return ValidateDimensionFiltersAsync(companyId, lines, dimensionValues, voucherType: null);
    }

    /// <summary>
    /// Validates dimension values against allow/restrict filters for specific accounts,
    /// skipping filters for <c>Period Closing Voucher</c> entries per ERPNext PR #71415.
    /// </summary>
    public async Task ValidateDimensionFiltersAsync(
        Guid companyId,
        IReadOnlyList<JournalEntryLine> lines,
        IReadOnlyList<GlDimensionValue>? dimensionValues,
        string? voucherType)
    {
        if (ShouldSkipDimensionFiltersForVoucher(voucherType)) return;
        if (dimensionValues == null || !dimensionValues.Any()) return;

        // Get all filters for this company
        var filters = await _filterRepository.GetListAsync(f => f.CompanyId == companyId);
        if (!filters.Any()) return;

        // Build lookup: (accountId, dimensionId) → filter
        var filterLookup = filters.ToDictionary(f => (f.AccountId, f.AccountingDimensionId));

        foreach (var dv in dimensionValues)
        {
            var line = lines.FirstOrDefault(l => l.Id == dv.JournalEntryLineId);
            if (line == null) continue;

            var key = (line.AccountId, dv.AccountingDimensionId);
            if (filterLookup.TryGetValue(key, out var filter))
            {
                if (!filter.IsValuePermitted(dv.DimensionValueId))
                {
                    throw new BusinessException(MyERPDomainErrorCodes.DimensionValueRestricted)
                        .WithData("dimensionField", dv.DimensionFieldName)
                        .WithData("accountId", line.AccountId)
                        .WithData("valueId", dv.DimensionValueId);
                }
            }
        }
    }

    /// <summary>
    /// Saves dimension values for a posted journal entry's lines.
    /// Called after successful posting in the orchestrator.
    /// </summary>
    public async Task SaveDimensionValuesAsync(IReadOnlyList<GlDimensionValue> values)
    {
        if (values == null || !values.Any()) return;

        foreach (var value in values)
        {
            await _glDimensionValueRepository.InsertAsync(value);
        }
    }

    /// <summary>
    /// Filters accounting dimension defaults so client callers only receive defaults for companies
    /// they have permission to view (ERPNext PR #67760: <c>get_dimensions_for_user</c>).
    /// Throws when the caller lacks Company read permission (e.g., portal/website users).
    /// </summary>
    public static Dictionary<Guid, TDefault> FilterDimensionDefaultsForUser<TDefault>(
        IReadOnlyDictionary<Guid, TDefault> defaultsByCompany,
        IReadOnlySet<Guid> permittedCompanyIds,
        bool hasCompanyReadPermission)
    {
        if (!hasCompanyReadPermission)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DimensionValueRestricted)
                .WithData("reason", "Not permitted to access Company accounting dimension defaults.");
        }

        var filtered = new Dictionary<Guid, TDefault>();
        if (defaultsByCompany == null || permittedCompanyIds == null || permittedCompanyIds.Count == 0)
            return filtered;

        foreach (var kvp in defaultsByCompany)
        {
            if (permittedCompanyIds.Contains(kvp.Key))
                filtered[kvp.Key] = kvp.Value;
        }

        return filtered;
    }

    /// <summary>
    /// Returns true when the role has read access to <c>Accounting Dimension</c> metadata and filter
    /// options per ERPNext PR #69681 (<c>accounting_dimension.json</c> granted read/report/export to
    /// <c>Accounts User</c> alongside <c>Accounts Manager</c>).
    /// </summary>
    public static bool HasAccountingDimensionReadAccess(string? roleName)
    {
        var normalized = roleName?.Trim() ?? string.Empty;
        return string.Equals(normalized, "Accounts Manager", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "Accounts User", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "System Manager", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Deduplicates SELECT field names when building filtered dimension Link queries
    /// per ERPNext PR #70245 (<c>queries.py: get_filtered_dimensions</c>) so search fields that
    /// repeat an already-selected column (e.g. <c>name</c>) do not emit duplicate SQL columns.
    /// </summary>
    public static IReadOnlyList<string> BuildDeduplicatedDimensionQueryFields(
        IEnumerable<string> initialFields,
        IEnumerable<string> searchFields)
    {
        var fields = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddRange(IEnumerable<string>? source)
        {
            if (source == null) return;
            foreach (var raw in source)
            {
                var f = raw?.Trim();
                if (!string.IsNullOrWhiteSpace(f) && seen.Add(f))
                {
                    fields.Add(f);
                }
            }
        }

        AddRange(initialFields);
        AddRange(searchFields);
        return fields;
    }

    /// <summary>
    /// Builds General Ledger report dimension columns with <c>FieldType = "Link"</c> pointing to each
    /// dimension's target <c>DocumentType</c> (rather than its translated display label)
    /// per ERPNext PR #70248 (<c>general_ledger.py: get_columns</c>).
    /// </summary>
    public static IReadOnlyList<GeneralLedgerDimensionColumn> BuildGeneralLedgerDimensionColumns(
        IEnumerable<(string FieldName, string Label, string DocumentType)>? customDimensions)
    {
        var columns = new List<GeneralLedgerDimensionColumn>
        {
            new("project", "Project", "Link", "Project", 100),
        };

        if (customDimensions != null)
        {
            foreach (var dim in customDimensions)
            {
                if (string.IsNullOrWhiteSpace(dim.FieldName) || string.IsNullOrWhiteSpace(dim.DocumentType))
                {
                    continue;
                }

                var label = string.IsNullOrWhiteSpace(dim.Label) ? dim.DocumentType : dim.Label;
                columns.Add(new GeneralLedgerDimensionColumn(
                    dim.FieldName.Trim(),
                    label.Trim(),
                    "Link",
                    dim.DocumentType.Trim(),
                    100));
            }
        }

        columns.Add(new GeneralLedgerDimensionColumn("cost_center", "Cost Center", "Link", "Cost Center", 100));
        return columns;
    }

    /// <summary>
    /// Determines whether an accounting dimension's child-row propagation handler must chain to
    /// the standard field's pre-existing trigger per ERPNext PR #70157 (<c>transaction.js</c>):
    /// when a dimension reuses a non-custom standard fieldname (e.g. <c>customer</c>), its original
    /// handler must be preserved and invoked after copying the value to child rows.
    /// </summary>
    public static bool ShouldPreserveStandardFieldTriggerForDimension(
        string? dimensionFieldName,
        bool isCustomField)
    {
        return !string.IsNullOrWhiteSpace(dimensionFieldName) && !isCustomField;
    }

    /// <summary>
    /// Builds an Accounting Dimension offsetting GL entry by dividing and swapping BOTH company-currency
    /// amounts AND transaction-currency amounts across <paramref name="numberOfDimensions"/>
    /// per ERPNext PR #71771 (<c>general_ledger.make_acc_dimensions_offsetting_entry</c>).
    /// </summary>
    public static DimensionOffsettingGlAmount CreateDimensionOffsettingAmounts(
        decimal sourceDebit,
        decimal sourceCredit,
        decimal sourceDebitInTransactionCurrency,
        decimal sourceCreditInTransactionCurrency,
        int numberOfDimensions,
        int precision = 2)
    {
        var divisor = numberOfDimensions > 0 ? numberOfDimensions : 1;
        var offsetDebit = sourceCredit != 0m ? Math.Round(sourceCredit / divisor, precision, MidpointRounding.AwayFromZero) : 0m;
        var offsetCredit = sourceDebit != 0m ? Math.Round(sourceDebit / divisor, precision, MidpointRounding.AwayFromZero) : 0m;
        var offsetDebitTx = sourceCreditInTransactionCurrency != 0m
            ? Math.Round(sourceCreditInTransactionCurrency / divisor, precision, MidpointRounding.AwayFromZero)
            : 0m;
        var offsetCreditTx = sourceDebitInTransactionCurrency != 0m
            ? Math.Round(sourceDebitInTransactionCurrency / divisor, precision, MidpointRounding.AwayFromZero)
            : 0m;

        return new DimensionOffsettingGlAmount(
            Debit: offsetDebit,
            Credit: offsetCredit,
            DebitInAccountCurrency: offsetDebit,
            CreditInAccountCurrency: offsetCredit,
            DebitInTransactionCurrency: offsetDebitTx,
            CreditInTransactionCurrency: offsetCreditTx);
    }

    /// <summary>
    /// Builds the ordered accounting dimension filter options for financial statement and
    /// dimension-wise balance reports from user-scoped dimensions (<c>get_dimensions_for_user</c>)
    /// per ERPNext PR #70468 (<c>financial_statements.js</c> &amp; <c>dimension_wise_accounts_balance_report.js</c>),
    /// avoiding unfiltered <c>Accounting Dimension</c> list queries and deduplicating built-ins.
    /// </summary>
    public static IReadOnlyList<string> BuildReportDimensionFilterOptions(
        IEnumerable<string>? userVisibleDimensionDocTypes,
        bool includeBlankOption = false)
    {
        var options = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (includeBlankOption)
        {
            options.Add(string.Empty);
        }

        foreach (var builtIn in new[] { "Cost Center", "Project" })
        {
            if (seen.Add(builtIn))
            {
                options.Add(builtIn);
            }
        }

        if (userVisibleDimensionDocTypes != null)
        {
            foreach (var raw in userVisibleDimensionDocTypes)
            {
                var docType = raw?.Trim();
                if (!string.IsNullOrWhiteSpace(docType) && seen.Add(docType))
                {
                    options.Add(docType);
                }
            }
        }

        return options;
    }

    /// <summary>
    /// Orders filtered accounting dimension link query results deterministically by <c>name asc</c>,
    /// applies <paramref name="start"/> and <paramref name="pageLen"/> pagination, and deduplicates
    /// while preserving order per ERPNext PR #71359 (<c>queries.py: get_filtered_dimensions</c>).
    /// </summary>
    public static IReadOnlyList<T> PaginateAndOrderFilteredDimensions<T>(
        IEnumerable<T>? rows,
        Func<T, string> nameSelector,
        int start = 0,
        int? pageLen = 20)
    {
        if (rows == null)
        {
            return Array.Empty<T>();
        }

        var safeStart = Math.Max(0, start);
        if (pageLen.HasValue && pageLen.Value <= 0)
        {
            return Array.Empty<T>();
        }

        IEnumerable<T> ordered = rows.OrderBy(r => nameSelector(r) ?? string.Empty, StringComparer.Ordinal);
        ordered = ordered.Skip(safeStart);
        if (pageLen.HasValue)
        {
            ordered = ordered.Take(pageLen.Value);
        }

        var result = new List<T>();
        var seen = new HashSet<T>();
        foreach (var item in ordered)
        {
            if (seen.Add(item))
            {
                result.Add(item);
            }
        }

        return result;
    }

    /// <summary>
    /// Rejects group accounts on an <c>Accounting Dimension Filter</c> per ERPNext PR #62755
    /// (<c>accounting_dimension_filter.py: validate_ledger_accounts</c>): GL entries never post to
    /// group accounts, so a filter targeting one could never take effect.
    /// </summary>
    public static void ValidateDimensionFilterLedgerAccounts(
        IEnumerable<(int RowIdx, string AccountName, bool IsGroup)>? applicableAccounts)
    {
        if (applicableAccounts == null)
        {
            return;
        }

        foreach (var (rowIdx, accountName, isGroup) in applicableAccounts)
        {
            if (isGroup)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("row", rowIdx)
                    .WithData("account", accountName)
                    .WithData("detail", $"Row {rowIdx}: {accountName} is a group account. Select a ledger account.");
            }
        }
    }

    /// <summary>
    /// Checks whether an <c>Accounting Dimension Filter</c> should enforce unique-account checks against
    /// sibling filters and filters out disabled sibling filters per ERPNext PR #62755
    /// (<c>accounting_dimension_filter.py: validate_applicable_accounts</c>).
    /// </summary>
    public static IReadOnlyList<Guid> GetConflictingDimensionFilterAccounts(
        bool currentFilterDisabled,
        IEnumerable<Guid>? currentAccountIds,
        IEnumerable<(Guid FilterId, Guid AccountId, bool IsDisabled)>? siblingFilterAccounts,
        Guid currentFilterId)
    {
        if (currentFilterDisabled || currentAccountIds == null || siblingFilterAccounts == null)
        {
            return Array.Empty<Guid>();
        }

        var currentSet = currentAccountIds.ToHashSet();
        return siblingFilterAccounts
            .Where(s => s.FilterId != currentFilterId && !s.IsDisabled && currentSet.Contains(s.AccountId))
            .Select(s => s.AccountId)
            .Distinct()
            .ToList();
    }

    /// <summary>
    /// Returns only active <c>Accounting Dimension Filter</c> entries whose parent dimension is also enabled
    /// per ERPNext PR #62755 (<c>get_dimension_filter_map</c>): a disabled dimension is not posted to GL,
    /// so its filters cannot be satisfied.
    /// </summary>
    public static IReadOnlyList<T> FilterActiveDimensionFilters<T>(
        IEnumerable<T>? filters,
        Func<T, bool> isFilterDisabled,
        Func<T, bool> isDimensionDisabled)
    {
        if (filters == null)
        {
            return Array.Empty<T>();
        }

        return filters
            .Where(f => !isFilterDisabled(f) && !isDimensionDisabled(f))
            .ToList();
    }

    /// <summary>
    /// Determines whether an Accounting Dimension save should run fieldname conflict validation
    /// per ERPNext PR #61097 (<c>accounting_dimension.py: validate</c>): only when creating or when
    /// <c>Fieldname</c> actually changed so harmless re-saves do not trigger false conflict warnings.
    /// </summary>
    public static bool ShouldValidateDimensionFieldnameConflict(
        string? previousFieldname,
        string? currentFieldname)
    {
        return !string.Equals(
            previousFieldname?.Trim() ?? string.Empty,
            currentFieldname?.Trim() ?? string.Empty,
            StringComparison.OrdinalIgnoreCase);
    }
}

public readonly record struct DimensionOffsettingGlAmount(
    decimal Debit,
    decimal Credit,
    decimal DebitInAccountCurrency,
    decimal CreditInAccountCurrency,
    decimal DebitInTransactionCurrency,
    decimal CreditInTransactionCurrency);

public readonly record struct GeneralLedgerDimensionColumn(
    string FieldName,
    string Label,
    string FieldType,
    string Options,
    int Width);
