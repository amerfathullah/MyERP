using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Accounting.DomainServices;

/// <summary>
/// Account Balance Service — the central query service for real-time account balances.
/// ERPNext equivalent: accounts/utils.py → get_balance_on()
/// 
/// Key feature: uses Account Closing Balance as opening + delta GL entries for efficiency.
/// If no closing balance exists, falls back to full GL scan from inception.
/// 
/// Used by: Trial Balance, Balance Sheet, P&L, Budget validation, Credit Limit checks,
///          Exchange Rate Revaluation, Reconciliation, Dashboard KPIs.
/// 
/// Balance is ALWAYS cumulative from inception to the specified date (ALL-TIME, not FY-scoped).
/// Per ERPNext: "the balance shown is from the inception of the company" (not fiscal year start).
/// 
/// For P&L period reports (revenue/expense for a specific period), callers compute:
///   period_balance = balance_at_end - balance_at_start
/// </summary>
public class AccountBalanceService : DomainService
{
    private readonly IRepository<JournalEntry, Guid> _journalRepository;
    private readonly IRepository<JournalEntryLine, Guid> _lineRepository;
    private readonly IRepository<AccountClosingBalance, Guid> _closingBalanceRepository;
    private readonly IRepository<Account, Guid> _accountRepository;

    public AccountBalanceService(
        IRepository<JournalEntry, Guid> journalRepository,
        IRepository<JournalEntryLine, Guid> lineRepository,
        IRepository<AccountClosingBalance, Guid> closingBalanceRepository,
        IRepository<Account, Guid> accountRepository)
    {
        _journalRepository = journalRepository;
        _lineRepository = lineRepository;
        _closingBalanceRepository = closingBalanceRepository;
        _accountRepository = accountRepository;
    }

    /// <summary>
    /// Gets the balance of an account as of a specific date (cumulative from inception).
    /// Returns: (Debit, Credit, Balance) where Balance = Debit - Credit.
    /// 
    /// Optimization: uses latest AccountClosingBalance as starting point if available,
    /// then only scans GL entries AFTER the closing date.
    /// </summary>
    public async Task<AccountBalanceResult> GetBalanceOnAsync(
        Guid companyId,
        Guid accountId,
        DateTime asOfDate,
        Guid? costCenterId = null,
        string? financeBook = null,
        bool includeDefaultFinanceBook = false)
    {
        var allowedFinanceBooks = await ResolveAllowedFinanceBooksAsync(companyId, financeBook, includeDefaultFinanceBook);

        // Strategy: find latest closing balance ≤ asOfDate, then add delta
        var closingRows = await FindLatestClosingBalancesAsync(companyId, accountId, asOfDate, costCenterId, allowedFinanceBooks);

        decimal openingDebit = 0m;
        decimal openingCredit = 0m;
        DateTime scanFromDate;

        if (closingRows.Count > 0)
        {
            openingDebit = closingRows.Sum(cb => cb.Debit);
            openingCredit = closingRows.Sum(cb => cb.Credit);
            scanFromDate = closingRows[0].ClosingDate.Date.AddDays(1); // Start AFTER closing date
        }
        else
        {
            scanFromDate = DateTime.MinValue; // Scan from inception
        }

        // Get GL entries from scanFromDate to asOfDate
        var (deltaDebit, deltaCredit) = await GetGlTotalsAsync(
            companyId, accountId, scanFromDate, asOfDate, costCenterId, allowedFinanceBooks);

        var totalDebit = openingDebit + deltaDebit;
        var totalCredit = openingCredit + deltaCredit;

        return new AccountBalanceResult(totalDebit, totalCredit);
    }

    /// <summary>
    /// Gets balances for ALL accounts in a company as of a date (for Trial Balance).
    /// Returns dictionary: AccountId → (Debit, Credit, Balance).
    /// </summary>
    public async Task<Dictionary<Guid, AccountBalanceResult>> GetTrialBalanceAsync(
        Guid companyId,
        DateTime asOfDate,
        Guid? costCenterId = null,
        string? financeBook = null,
        bool includeDefaultFinanceBook = false)
    {
        var allowedFinanceBooks = await ResolveAllowedFinanceBooksAsync(companyId, financeBook, includeDefaultFinanceBook);

        // Get all posted JEs up to end of asOfDate
        var asOfExclusive = asOfDate.Date.AddDays(1);
        var journals = await _journalRepository.GetListAsync(je =>
            je.CompanyId == companyId &&
            je.Status == DocumentStatus.Posted &&
            je.PostingDate < asOfExclusive);

        if (!journals.Any())
            return new Dictionary<Guid, AccountBalanceResult>();

        var journalIds = journals.Select(j => j.Id).ToHashSet();
        var allLines = await _lineRepository.GetListAsync(l => journalIds.Contains(l.JournalEntryId));

        // Apply filters
        var filteredLines = allLines.AsEnumerable();
        if (costCenterId.HasValue)
            filteredLines = filteredLines.Where(l => l.CostCenterId == costCenterId);

        // Per ERPNext PR #61266: keep balances within requested finance books + bookless entries
        filteredLines = filteredLines.Where(l => allowedFinanceBooks.Contains(l.FinanceBook ?? string.Empty));

        // Aggregate by account
        return filteredLines
            .GroupBy(l => l.AccountId)
            .ToDictionary(
                g => g.Key,
                g => new AccountBalanceResult(
                    g.Where(l => l.IsDebit).Sum(l => l.Amount),
                    g.Where(l => !l.IsDebit).Sum(l => l.Amount)));
    }

    /// <summary>
    /// Gets period balance (activity during a specific date range).
    /// Used for P&L reports: revenue/expenses for a period.
    /// Per ERPNext PR #60001: supports excludePeriodClosing to leave period closing entries out of actuals.
    /// </summary>
    public async Task<AccountBalanceResult> GetPeriodBalanceAsync(
        Guid companyId,
        Guid accountId,
        DateTime fromDate,
        DateTime toDate,
        Guid? costCenterId = null,
        string? financeBook = null,
        bool excludePeriodClosing = false,
        bool includeDefaultFinanceBook = false)
    {
        var allowedFinanceBooks = await ResolveAllowedFinanceBooksAsync(companyId, financeBook, includeDefaultFinanceBook);
        var (debit, credit) = await GetGlTotalsAsync(
            companyId, accountId, fromDate, toDate, costCenterId, allowedFinanceBooks, excludePeriodClosing);

        return new AccountBalanceResult(debit, credit);
    }

    /// <summary>
    /// Gets balance for a party (customer/supplier) — subledger balance.
    /// Used for: outstanding calculation, aging reports, credit limit checks.
    /// </summary>
    public async Task<AccountBalanceResult> GetPartyBalanceAsync(
        Guid companyId,
        string partyType,
        Guid partyId,
        DateTime asOfDate,
        Guid? accountId = null)
    {
        var asOfExclusive = asOfDate.Date.AddDays(1);
        var journals = await _journalRepository.GetListAsync(je =>
            je.CompanyId == companyId &&
            je.Status == DocumentStatus.Posted &&
            je.PostingDate < asOfExclusive);

        if (!journals.Any())
            return AccountBalanceResult.Zero;

        var journalIds = journals.Select(j => j.Id).ToHashSet();
        var allLines = await _lineRepository.GetListAsync(l =>
            journalIds.Contains(l.JournalEntryId) &&
            l.PartyType == partyType &&
            l.PartyId == partyId);

        if (accountId.HasValue)
            allLines = allLines.Where(l => l.AccountId == accountId.Value).ToList();

        return new AccountBalanceResult(
            allLines.Where(l => l.IsDebit).Sum(l => l.Amount),
            allLines.Where(l => !l.IsDebit).Sum(l => l.Amount));
    }

    /// <summary>
    /// Gets account balance in account currency (for multi-currency accounts).
    /// Used for: exchange rate revaluation, multi-currency reports.
    /// </summary>
    public async Task<(decimal BalanceInAccountCurrency, decimal BalanceInCompanyCurrency)> GetMultiCurrencyBalanceAsync(
        Guid companyId,
        Guid accountId,
        DateTime asOfDate)
    {
        var asOfExclusive = asOfDate.Date.AddDays(1);
        var journals = await _journalRepository.GetListAsync(je =>
            je.CompanyId == companyId &&
            je.Status == DocumentStatus.Posted &&
            je.PostingDate < asOfExclusive);

        if (!journals.Any())
            return (0m, 0m);

        var journalIds = journals.Select(j => j.Id).ToHashSet();
        var lines = await _lineRepository.GetListAsync(l =>
            journalIds.Contains(l.JournalEntryId) && l.AccountId == accountId);

        var balanceInCompanyCurrency = lines.Sum(l => l.IsDebit ? l.Amount : -l.Amount);
        var balanceInAccountCurrency = lines.Sum(l =>
            l.IsDebit ? l.AmountInAccountCurrency : -l.AmountInAccountCurrency);

        return (balanceInAccountCurrency, balanceInCompanyCurrency);
    }

    #region Private Helpers

    public async Task<HashSet<string>> ResolveAllowedFinanceBooksAsync(
        Guid companyId,
        string? financeBook,
        bool includeDefaultFinanceBook)
    {
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { string.Empty };

        if (!string.IsNullOrWhiteSpace(financeBook))
        {
            allowed.Add(financeBook.Trim());
        }

        // Without a book the figures cover the company's default book.
        if (includeDefaultFinanceBook || string.IsNullOrWhiteSpace(financeBook))
        {
            allowed.UnionWith(await LedgerFinanceBooks.GetDefaultAsync(
                LazyServiceProvider?.LazyGetService<IRepository<FinanceBook, Guid>>(), companyId));
        }

        return allowed;
    }

    /// <summary>
    /// Rows of the latest closing: one per cost center and finance book, which together make the balance.
    /// </summary>
    private async Task<List<AccountClosingBalance>> FindLatestClosingBalancesAsync(
        Guid companyId, Guid accountId, DateTime beforeDate, Guid? costCenterId, HashSet<string> allowedFinanceBooks)
    {
        var balances = await _closingBalanceRepository.GetListAsync(cb =>
            cb.CompanyId == companyId &&
            cb.AccountId == accountId &&
            (costCenterId == null || cb.CostCenterId == costCenterId) &&
            cb.ClosingDate <= beforeDate);

        // A row left out by its book still marks the date the other rows were built for.
        return balances
            .GroupBy(cb => cb.ClosingDate.Date)
            .OrderByDescending(g => g.Key)
            .FirstOrDefault()
            ?.Where(cb => allowedFinanceBooks.Contains(cb.FinanceBook ?? string.Empty))
            .ToList() ?? new List<AccountClosingBalance>();
    }

    private async Task<(decimal Debit, decimal Credit)> GetGlTotalsAsync(
        Guid companyId, Guid accountId, DateTime fromDate, DateTime toDate,
        Guid? costCenterId, HashSet<string> allowedFinanceBooks, bool excludePeriodClosing = false)
    {
        var toDateExclusive = toDate.Date.AddDays(1);
        var journals = await _journalRepository.GetListAsync(je =>
            je.CompanyId == companyId &&
            je.Status == DocumentStatus.Posted &&
            je.PostingDate >= fromDate &&
            je.PostingDate < toDateExclusive &&
            (!excludePeriodClosing || je.VoucherType != JournalEntryVoucherType.PeriodClosing));

        if (!journals.Any())
            return (0m, 0m);

        var journalIds = journals.Select(j => j.Id).ToHashSet();
        var lines = await _lineRepository.GetListAsync(l =>
            journalIds.Contains(l.JournalEntryId) && l.AccountId == accountId);

        var filteredLines = lines.AsEnumerable();
        if (costCenterId.HasValue)
            filteredLines = filteredLines.Where(l => l.CostCenterId == costCenterId);

        // Per ERPNext PR #61266 / PR #60001: keep balances strictly within allowed finance books
        filteredLines = filteredLines.Where(l => allowedFinanceBooks.Contains(l.FinanceBook ?? string.Empty));

        var debit = filteredLines.Where(l => l.IsDebit).Sum(l => l.Amount);
        var credit = filteredLines.Where(l => !l.IsDebit).Sum(l => l.Amount);

        return (debit, credit);
    }

    #endregion

    /// <summary>
    /// Resolves the start date used to label a financial statement / Cash Flow period column
    /// per ERPNext PR #64998 (<c>financial_statements.py: get_period_list</c>, <c>cash_flow.py</c>):
    /// when <paramref name="accumulatedValues"/> and <paramref name="resetPeriodOnFiscalYearChange"/> are true,
    /// clamps the label start date to <c>max(fromDateFiscalYearStartDate, rangeStartDate)</c> so date ranges
    /// starting mid-fiscal-year do not display an earlier fiscal year start date.
    /// </summary>
    public static DateTime ResolveAccumulatedPeriodLabelStartDate(
        DateTime periodFromDate,
        DateTime rangeStartDate,
        DateTime firstPeriodFromDate,
        DateTime fromDateFiscalYearStartDate,
        bool accumulatedValues,
        bool resetPeriodOnFiscalYearChange)
    {
        if (!accumulatedValues)
        {
            return periodFromDate.Date;
        }

        if (resetPeriodOnFiscalYearChange)
        {
            return fromDateFiscalYearStartDate.Date > rangeStartDate.Date
                ? fromDateFiscalYearStartDate.Date
                : rangeStartDate.Date;
        }

        return firstPeriodFromDate.Date;
    }

    /// <summary>
    /// Generates period-ending dates for the Account Balance Timeline dashboard chart across a timegrain
    /// per ERPNext PR #66292 (<c>account_balance_timeline.py: get_dates_from_timegrain</c>):
    /// supports Daily, Weekly, Monthly, Quarterly, and Yearly (advancing by 1 year to avoid infinite loop).
    /// </summary>
    public static IReadOnlyList<DateTime> GetTimelineDatesForTimegrain(
        DateTime fromDate,
        DateTime toDate,
        string timegrain)
    {
        var normalized = (timegrain ?? string.Empty).Trim();
        var (years, months, days) = normalized switch
        {
            "Daily" => (0, 0, 1),
            "Weekly" => (0, 0, 7),
            "Monthly" => (0, 1, 0),
            "Quarterly" => (0, 3, 0),
            "Yearly" => (1, 0, 0),
            _ => throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Unsupported account balance timeline timegrain: '{timegrain}'."),
        };

        var end = toDate.Date;
        var dates = new List<DateTime> { GetTimegrainPeriodEnding(fromDate.Date, normalized) };
        while (dates[^1] < end)
        {
            var next = dates[^1].AddYears(years).AddMonths(months).AddDays(days);
            dates.Add(GetTimegrainPeriodEnding(next, normalized));
        }

        return dates;
    }

    private static DateTime GetTimegrainPeriodEnding(DateTime date, string timegrain)
    {
        return timegrain switch
        {
            "Daily" => date.Date,
            "Weekly" => date.Date.AddDays((7 - (int)date.DayOfWeek) % 7),
            "Monthly" => new DateTime(date.Year, date.Month, DateTime.DaysInMonth(date.Year, date.Month)),
            "Quarterly" => GetQuarterEnd(date),
            "Yearly" => new DateTime(date.Year, 12, 31),
            _ => date.Date,
        };
    }

    private static DateTime GetQuarterEnd(DateTime date)
    {
        var endMonth = (((date.Month - 1) / 3) + 1) * 3;
        return new DateTime(date.Year, endMonth, DateTime.DaysInMonth(date.Year, endMonth));
    }

    /// <summary>
    /// Resolves the Account Balance Timeline <c>fromDate</c> from <paramref name="timespan"/> across ALL
    /// timegrains (Daily, Weekly, Monthly, Quarterly, Yearly) per ERPNext PR #71447
    /// (<c>account_balance_timeline.py: get</c>), removing the previous Monthly/Quarterly-only gate so
    /// every interval over the requested timespan is plotted.
    /// </summary>
    public static DateTime ResolveTimelineFromDateForTimespan(
        DateTime toDate,
        string? timespan,
        DateTime? explicitFromDate = null)
    {
        if (explicitFromDate.HasValue)
        {
            return explicitFromDate.Value.Date;
        }

        var end = toDate.Date;
        return (timespan ?? string.Empty).Trim() switch
        {
            "Last Week" => end.AddDays(-7),
            "Last Month" => end.AddMonths(-1),
            "Last Quarter" => end.AddMonths(-3),
            "Last 6 Months" => end.AddMonths(-6),
            "Last Year" => end.AddYears(-1),
            _ => end.AddYears(-1),
        };
    }

    /// <summary>
    /// Resolves whether <c>get_balance_on</c> requires a Fiscal Year for <paramref name="date"/>
    /// per ERPNext PR #71417 (<c>accounts/utils.py: get_balance_on</c>):
    /// Balance Sheet accounts (Asset, Liability, Equity) bypass the fiscal-year lookup so balances
    /// can be read on dates outside configured fiscal years (e.g., Bank Reconciliation Statement).
    /// Non-Balance-Sheet accounts fall back to today's fiscal year when <paramref name="date"/> is in
    /// the future (throwing if none exists) or return <see cref="BalanceOnFiscalYearDecision.ReturnZero"/>
    /// when <paramref name="date"/> predates all fiscal years.
    /// </summary>
    public static BalanceOnFiscalYearDecision ResolveFiscalYearDecisionForBalanceOn(
        AccountType? accountType,
        DateTime date,
        DateTime today,
        bool hasFiscalYearForDate,
        bool hasFiscalYearForToday)
    {
        if (accountType is AccountType.Asset or AccountType.Liability or AccountType.Equity)
        {
            return BalanceOnFiscalYearDecision.Proceed;
        }

        if (hasFiscalYearForDate)
        {
            return BalanceOnFiscalYearDecision.Proceed;
        }

        if (date.Date > today.Date)
        {
            if (hasFiscalYearForToday)
            {
                return BalanceOnFiscalYearDecision.Proceed;
            }

            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.FiscalYearClosed)
                .WithData("date", date.Date)
                .WithData("detail", $"Fiscal Year not found for {date:yyyy-MM-dd}.");
        }

        return BalanceOnFiscalYearDecision.ReturnZero;
    }

    /// <summary>
    /// Filters adjustment GL entries fetched via a flat scalar <c>voucher_no IN (...)</c> query to
    /// exact <c>(VoucherType, VoucherNo)</c> membership per ERPNext PR #71028
    /// (<c>customer_ledger_summary.py</c>), avoiding Postgres stack-depth exhaustion from large
    /// composite tuple <c>IN</c> expressions while preserving exact voucher-type disambiguation.
    /// </summary>
    public static IReadOnlyList<TEntry> FilterAdjustmentGlEntriesByCurrentPeriodVouchers<TEntry>(
        IEnumerable<TEntry>? candidateEntries,
        Func<TEntry, string> voucherTypeSelector,
        Func<TEntry, string> voucherNoSelector,
        IReadOnlySet<(string VoucherType, string VoucherNo)>? currentPeriodVouchers)
    {
        if (candidateEntries == null || currentPeriodVouchers == null || currentPeriodVouchers.Count == 0)
        {
            return Array.Empty<TEntry>();
        }

        return candidateEntries
            .Where(e => currentPeriodVouchers.Contains((voucherTypeSelector(e), voucherNoSelector(e))))
            .ToList();
    }

    private static readonly HashSet<string> AllowedAccountBalanceRootTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Asset", "Liability", "Income", "Expense", "Equity", "Revenue",
    };

    private static readonly HashSet<string> AllowedAccountBalanceAccountTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Accumulated Depreciation", "Asset Received But Not Billed", "Bank", "Cash", "Chargeable",
        "Capital Work in Progress", "Cost of Goods Sold", "Depreciation", "Equity", "Expense Account",
        "Expenses Included In Asset Valuation", "Expenses Included In Valuation", "Fixed Asset",
        "Income Account", "Payable", "Receivable", "Round Off", "Stock", "Stock Adjustment",
        "Stock Received But Not Billed", "Tax", "Temporary",
    };

    /// <summary>
    /// Validates Account Balance report filters server-side per ERPNext PR #69763
    /// (<c>account_balance.json: validate_filters = 1</c>): requires <paramref name="reportDate"/>
    /// and ensures optional <paramref name="rootType"/> and <paramref name="accountType"/> match
    /// allowed report options.
    /// </summary>
    public static void ValidateAccountBalanceReportFilters(
        DateTime? reportDate,
        string? rootType = null,
        string? accountType = null)
    {
        if (!reportDate.HasValue || reportDate.Value == default)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", "reportDate")
                .WithData("detail", "Date filter is mandatory for Account Balance report.");
        }

        if (!string.IsNullOrWhiteSpace(rootType) && !AllowedAccountBalanceRootTypes.Contains(rootType.Trim()))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", "rootType")
                .WithData("value", rootType)
                .WithData("detail", $"Invalid Root Type filter '{rootType}'.");
        }

        if (!string.IsNullOrWhiteSpace(accountType) && !AllowedAccountBalanceAccountTypes.Contains(accountType.Trim()))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", "accountType")
                .WithData("value", accountType)
                .WithData("detail", $"Invalid Account Type filter '{accountType}'.");
        }
    }
}

/// <summary>
/// Fiscal-year gating decision for <c>get_balance_on</c> (ERPNext PR #71417).
/// </summary>
public enum BalanceOnFiscalYearDecision
{
    Proceed = 0,
    ReturnZero = 1
}

/// <summary>
/// Result of an account balance query.
/// </summary>
public record AccountBalanceResult(decimal Debit, decimal Credit)
{
    /// <summary>Net balance: Debit - Credit. Positive = debit balance (asset/expense), negative = credit balance (liability/equity/revenue).</summary>
    public decimal Balance => Debit - Credit;

    /// <summary>Returns the absolute closing value.</summary>
    public decimal ClosingBalance => Math.Abs(Balance);

    /// <summary>Returns true if account has a debit balance.</summary>
    public bool IsDebitBalance => Balance > 0;

    /// <summary>Returns true if account has a credit balance.</summary>
    public bool IsCreditBalance => Balance < 0;

    public static AccountBalanceResult Zero => new(0m, 0m);

    /// <summary>Adds two results together (for tree accumulation).</summary>
    public AccountBalanceResult Add(AccountBalanceResult other)
        => new(Debit + other.Debit, Credit + other.Credit);
}
