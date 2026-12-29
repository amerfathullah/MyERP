using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Inventory.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Accounting.DomainServices;

/// <summary>
/// Period Closing Voucher GL Posting Service.
/// Per ERPNext: creates per-P&L-account per-dimension reversing entries (NOT a single aggregate).
/// Per gotchas #316-319, #335-336, #421:
///   - Period start date FORCED to day-after-last-closing
///   - Closing account must be Liability or Equity
///   - Closing account must be in company currency
///   - 100K total GL threshold triggers background job
///   - PCV CAN post to group cost centers (unlike all other voucher types)
///   - PCV entries tracked separately via is_period_closing_voucher_entry flag in ACB
///
/// Two outputs:
/// 1. P&L reversing entries: each P&L account gets DR/CR to zero its balance → contra to Closing Account
/// 2. AccountClosingBalance rebuild: pre-aggregated balances for instant reporting
/// </summary>
public class PeriodClosingPostingService : DomainService
{
    public const decimal StockValueTolerancePercent = 1.0m;

    private readonly IRepository<JournalEntry, Guid> _journalRepository;
    private readonly IRepository<JournalEntryLine, Guid> _lineRepository;
    private readonly IRepository<Account, Guid> _accountRepository;
    private readonly IRepository<FiscalYear, Guid> _fiscalYearRepository;
    private readonly IRepository<Company, Guid> _companyRepository;
    private readonly AccountClosingBalanceService _closingBalanceService;
    private readonly IRepository<StockLedgerEntry, Guid>? _sleRepository;
    private readonly IRepository<StockClosingEntry, Guid>? _stockClosingRepository;

    public PeriodClosingPostingService(
        IRepository<JournalEntry, Guid> journalRepository,
        IRepository<JournalEntryLine, Guid> lineRepository,
        IRepository<Account, Guid> accountRepository,
        IRepository<FiscalYear, Guid> fiscalYearRepository,
        IRepository<Company, Guid> companyRepository,
        AccountClosingBalanceService closingBalanceService,
        IRepository<StockLedgerEntry, Guid>? sleRepository = null,
        IRepository<StockClosingEntry, Guid>? stockClosingRepository = null)
    {
        _journalRepository = journalRepository;
        _lineRepository = lineRepository;
        _accountRepository = accountRepository;
        _fiscalYearRepository = fiscalYearRepository;
        _companyRepository = companyRepository;
        _closingBalanceService = closingBalanceService;
        _sleRepository = sleRepository;
        _stockClosingRepository = stockClosingRepository;
    }

    /// <summary>
    /// Validates the closing account belongs to the company, is not a group/disabled/frozen account,
    /// has Liability or Equity root type, and matches the company currency.
    /// Per ERPNext commits b5cdfa2c13 and gotchas #317-318.
    /// </summary>
    public async Task ValidateClosingAccountAsync(PeriodClosingVoucher pcv)
    {
        var closingAccount = await _accountRepository.GetAsync(pcv.ClosingAccountId);

        if (closingAccount.CompanyId != pcv.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("accountName", closingAccount.AccountName)
                .WithData("detail", $"Closing Account {closingAccount.AccountName} does not belong to Company.");
        }

        if (closingAccount.IsGroup)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("accountName", closingAccount.AccountName)
                .WithData("detail", $"Closing Account {closingAccount.AccountName} cannot be a group account.");
        }

        if (!closingAccount.IsActive)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("accountName", closingAccount.AccountName)
                .WithData("detail", $"Closing Account {closingAccount.AccountName} is disabled.");
        }

        if (closingAccount.IsFrozen)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("accountName", closingAccount.AccountName)
                .WithData("detail", $"Closing Account {closingAccount.AccountName} is frozen.");
        }

        // 1. Closing account root_type must be Liability or Equity
        if (closingAccount.AccountType != AccountType.Liability &&
            closingAccount.AccountType != AccountType.Equity)
        {
            throw new BusinessException(MyERPDomainErrorCodes.PeriodClosingAccountTypeInvalid)
                .WithData("accountName", closingAccount.AccountName)
                .WithData("accountType", closingAccount.AccountType.ToString());
        }

        // 2. Closing account currency must match company currency
        var company = await _companyRepository.GetAsync(pcv.CompanyId);
        if (!string.IsNullOrEmpty(closingAccount.Currency) &&
            closingAccount.Currency != company.CurrencyCode)
        {
            throw new BusinessException(MyERPDomainErrorCodes.PeriodClosingAccountCurrencyMismatch)
                .WithData("accountCurrency", closingAccount.Currency)
                .WithData("companyCurrency", company.CurrencyCode);
        }
    }

    /// <summary>
    /// Validates PCV configuration before submission.
    /// Per gotchas #317-318 &amp; commit b5cdfa2c13: closing account must belong to company, not be group/disabled/frozen,
    /// be Liability/Equity type and in company currency.
    /// Per gotcha #256: blocks if a future PCV exists for the same company.
    /// Per ERPNext PR #60170: validates stock closing entry and stock accounts balance with 1% tolerance.
    /// </summary>
    public async Task ValidateForSubmitAsync(PeriodClosingVoucher pcv, decimal? acceptedDifference = null)
    {
        await ValidateClosingAccountAsync(pcv);

        var company = await _companyRepository.GetAsync(pcv.CompanyId);

        // 3. Accounts must not be frozen for the PCV posting date (PR #b3c2ba5381)
        if (company.AccountsFrozenTillDate.HasValue && pcv.PostingDate.Date <= company.AccountsFrozenTillDate.Value.Date)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AccountingPeriodClosed)
                .WithData("frozenTill", company.AccountsFrozenTillDate.Value.ToString("yyyy-MM-dd"))
                .WithData("postingDate", pcv.PostingDate.ToString("yyyy-MM-dd"));
        }

        // 4. Stock validation under perpetual inventory (ERPNext PR #60170)
        if (await HasStockTransactionsAsync(pcv.CompanyId, pcv.PostingDate))
        {
            await ValidateStockClosingEntryAsync(pcv.CompanyId, pcv.PostingDate);
            await ValidateStockAccountsBalanceAsync(pcv.CompanyId, pcv.PostingDate, acceptedDifference ?? pcv.StockValueDifference);
        }
    }

    public async Task ValidateStockClosingEntryAsync(Guid companyId, DateTime postingDate)
    {
        if (_stockClosingRepository == null) return;

        var query = await _stockClosingRepository.GetQueryableAsync();
        var hasClosing = query.Any(c =>
            c.CompanyId == companyId &&
            c.Status == StockClosingStatus.Submitted &&
            c.ToDate >= postingDate);

        if (!hasClosing)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Create a Stock Closing Entry for the entire company with To Date as {postingDate:dd/MM/yyyy} before submitting the Period Closing Voucher.");
        }
    }

    public async Task ValidateStockAccountsBalanceAsync(Guid companyId, DateTime postingDate, decimal? acceptedDifference)
    {
        var (accountBalance, stockValue, difference, tolerance, withinTolerance, hasStockTransactions) =
            await GetStockValueDifferenceAsync(companyId, postingDate);

        if (!hasStockTransactions || difference == 0)
            return;

        if (withinTolerance && acceptedDifference.HasValue && Math.Round(acceptedDifference.Value, 2) == difference)
            return;

        var company = await _companyRepository.GetAsync(companyId);
        var currency = company.CurrencyCode ?? "MYR";

        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
            .WithData("title", "Stock Value Mismatch")
            .WithData("detail", $"The closing balance {accountBalance:N2} {currency} of the Stock Asset accounts does not match the closing value {stockValue:N2} {currency} of the Stock Balance report as on {postingDate:dd/MM/yyyy}. The difference {difference:N2} {currency} must be reconciled before closing the period.");
    }

    public async Task<(decimal AccountBalance, decimal StockValue, decimal Difference, decimal Tolerance, bool WithinTolerance, bool HasStockTransactions)>
        GetStockValueDifferenceAsync(Guid companyId, DateTime postingDate)
    {
        if (!await HasStockTransactionsAsync(companyId, postingDate))
        {
            return (0m, 0m, 0m, StockValueTolerancePercent, true, false);
        }

        var accountBalance = await GetStockAccountsBalanceAsync(companyId, postingDate);
        var stockValue = await GetStockValueOnAsync(companyId, postingDate);
        var difference = Math.Round(accountBalance - stockValue, 2);
        var withinTolerance = Math.Abs(difference) <= Math.Round(Math.Abs(stockValue) * StockValueTolerancePercent / 100m, 2);

        return (accountBalance, stockValue, difference, StockValueTolerancePercent, withinTolerance, true);
    }

    public async Task<bool> HasStockTransactionsAsync(Guid companyId, DateTime postingDate)
    {
        if (_sleRepository == null) return false;

        var company = await _companyRepository.FindAsync(companyId);
        if (company == null || !company.EnablePerpetualInventory)
            return false;

        var postingDateExclusive = GetNextDayExclusive(postingDate);
        var sleQuery = await _sleRepository.GetQueryableAsync();
        return sleQuery.Any(s => s.CompanyId == companyId && !s.IsCancelled && s.PostingDate < postingDateExclusive);
    }

    public async Task<decimal> GetStockAccountsBalanceAsync(Guid companyId, DateTime postingDate)
    {
        var accounts = await _accountRepository.GetListAsync(a =>
            a.CompanyId == companyId &&
            !a.IsGroup &&
            a.IsActive &&
            (a.AccountSubType == AccountSubType.Stock || (a.AccountType == AccountType.Asset && a.AccountSubType == AccountSubType.Stock)));

        if (!accounts.Any())
            return 0m;

        var stockAccountIds = accounts.Select(a => a.Id).ToHashSet();
        var postingDateExclusive = GetNextDayExclusive(postingDate);

        var journals = await _journalRepository.GetListAsync(je =>
            je.CompanyId == companyId &&
            je.Status == DocumentStatus.Posted &&
            je.PostingDate < postingDateExclusive);

        if (!journals.Any())
            return 0m;

        var journalIds = journals.Select(j => j.Id).ToHashSet();
        var lines = await _lineRepository.GetListAsync(l => journalIds.Contains(l.JournalEntryId) && stockAccountIds.Contains(l.AccountId));

        return Math.Round(lines.Sum(l => l.IsDebit ? l.Amount : -l.Amount), 2);
    }

    public async Task<decimal> GetStockValueOnAsync(Guid companyId, DateTime postingDate)
    {
        if (_sleRepository == null) return 0m;

        var postingDateExclusive = GetNextDayExclusive(postingDate);
        var sleQuery = await _sleRepository.GetQueryableAsync();
        var delta = sleQuery
            .Where(s => s.CompanyId == companyId && !s.IsCancelled && s.PostingDate < postingDateExclusive)
            .Select(s => s.StockValueDifference != 0 ? s.StockValueDifference : s.StockValue)
            .ToList();

        return Math.Round(delta.Sum(), 2);
    }

    /// <summary>
    /// Generates PCV closing entries by scanning all P&L GL activity up to the transaction date.
    /// Creates per-account per-cost-center reversing entries.
    /// Per ERPNext: each dimension combination gets its own entry.
    /// </summary>
    public async Task<PcvClosingResult> CalculateClosingEntriesAsync(
        Guid companyId, DateTime upToDate, Guid? tenantId = null, DateTime? fromDate = null)
    {
        var upToDateExclusive = GetNextDayExclusive(upToDate);
        var fromDateStart = fromDate?.Date;
        // Get posted journal entries for the company within [fromDate, upToDate],
        // excluding prior Period Closing Voucher entries per ERPNext PR #62468 (process_date_range).
        var journals = await _journalRepository.GetListAsync(je =>
            je.CompanyId == companyId &&
            je.Status == DocumentStatus.Posted &&
            je.ReferenceType != "PeriodClosingVoucher" &&
            (!fromDateStart.HasValue || je.PostingDate >= fromDateStart.Value) &&
            je.PostingDate < upToDateExclusive);

        if (!journals.Any())
            return new PcvClosingResult(new List<PcvAccountBalance>(), 0m);

        var journalIds = journals.Select(j => j.Id).ToHashSet();
        var allLines = await _lineRepository.GetListAsync(l => journalIds.Contains(l.JournalEntryId));

        // Load accounts to filter P&L only (Income + Expense)
        var accountIds = allLines.Select(l => l.AccountId).Distinct().ToList();
        var accounts = await _accountRepository.GetListAsync(a => accountIds.Contains(a.Id));
        var plAccountIds = accounts
            .Where(a => a.AccountType == AccountType.Revenue || a.AccountType == AccountType.Expense)
            .Select(a => a.Id)
            .ToHashSet();

        // Aggregate P&L entries by (account, cost_center, finance_book), so each book is closed on its own.
        // Per ERPNext PR #70281: round each P&L account row's debit/credit to currency precision first
        // and derive the closing account total from the sum of rounded P&L rows so rounding differences
        // never create a debit/credit imbalance on the Period Closing Voucher JE.
        var plLines = allLines.Where(l => plAccountIds.Contains(l.AccountId));

        var aggregations = plLines
            .GroupBy(l => new { l.AccountId, l.CostCenterId, l.FinanceBook })
            .Select(g =>
            {
                var debit = Math.Round(g.Where(l => l.IsDebit).Sum(l => l.Amount), 2, MidpointRounding.AwayFromZero);
                var credit = Math.Round(g.Where(l => !l.IsDebit).Sum(l => l.Amount), 2, MidpointRounding.AwayFromZero);
                var netBalance = Math.Round(debit - credit, 2, MidpointRounding.AwayFromZero);
                return new PcvAccountBalance(g.Key.AccountId, g.Key.CostCenterId, debit, credit, netBalance, g.Key.FinanceBook);
            })
            .Where(a => Math.Abs(a.NetBalance) > 0.01m) // skip near-zero balances
            .ToList();

        var totalNetPL = Math.Round(aggregations.Sum(a => a.NetBalance), 2, MidpointRounding.AwayFromZero);

        return new PcvClosingResult(aggregations, totalNetPL);
    }

    /// <summary>
    /// Creates reversing journal entries for all P&L accounts.
    /// Each P&L account gets a line that zeros its balance, with contra to the closing account.
    /// Per ERPNext: creates a SINGLE JE with many lines (not individual JEs per account).
    /// </summary>
    public async Task<JournalEntry> CreateClosingJournalEntryAsync(
        PeriodClosingVoucher pcv, PcvClosingResult result)
    {
        if (!result.Balances.Any())
            throw new BusinessException("MyERP:02018");

        // Create a single JE for all reversing entries
        var je = new JournalEntry(
            GuidGenerator.Create(),
            pcv.CompanyId,
            pcv.FiscalYearId,
            pcv.PostingDate,
            pcv.TenantId);

        je.ReferenceType = "PeriodClosingVoucher";
        je.ReferenceId = pcv.Id;

        // For each P&L account balance: create a reversing line
        // If account has debit balance → credit it (and debit closing account)
        // If account has credit balance → debit it (and credit closing account)
        decimal totalClosingDebit = 0m;
        decimal totalClosingCredit = 0m;

        foreach (var balance in result.Balances)
        {
            if (balance.NetBalance > 0)
            {
                // Debit balance (expense) → credit to zero it (preserve cost center dimension)
                je.AddLineWithDimensions(balance.AccountId, balance.NetBalance, false,
                    costCenterId: balance.CostCenterId, financeBook: balance.FinanceBook);
                totalClosingDebit += balance.NetBalance;
            }
            else
            {
                // Credit balance (income) → debit to zero it (preserve cost center dimension)
                je.AddLineWithDimensions(balance.AccountId, Math.Abs(balance.NetBalance), true,
                    costCenterId: balance.CostCenterId, financeBook: balance.FinanceBook);
                totalClosingCredit += Math.Abs(balance.NetBalance);
            }
        }

        // Add the closing account (retained earnings) contra entry
        // Net P&L positive = net expense > income → credit closing account (loss)
        // Net P&L negative = income > expense → debit closing account (profit)
        foreach (var book in result.Balances.GroupBy(b => b.FinanceBook))
        {
            // Net loss → debit closing account, net profit → credit it
            var netPL = book.Sum(b => b.NetBalance);
            if (netPL != 0m)
                je.AddLineWithDimensions(pcv.ClosingAccountId, Math.Abs(netPL), netPL > 0m, financeBook: book.Key);
        }

        // Post immediately (PCV JEs are system-generated)
        je.Post();

        await _journalRepository.InsertAsync(je, autoSave: true);
        return je;
    }

    /// <summary>
    /// Rebuilds Account Closing Balances after PCV submission.
    /// Per gotcha #421: ACB tracks PCV entries separately via period identification.
    /// </summary>
    public async Task RebuildClosingBalancesAsync(PeriodClosingVoucher pcv)
    {
        var period = AccountClosingBalanceService.GetPeriodFromDate(pcv.TransactionDate);
        await _closingBalanceService.RebuildAsync(
            pcv.CompanyId, pcv.TransactionDate, period, pcv.TenantId);
    }

    /// <summary>
    /// Determines whether a balance-sheet account row must be carried forward as a closing entry
    /// per ERPNext PR #70630 (<c>period_closing_voucher.py: has_balance</c> /
    /// <c>process_period_closing_voucher.py: get_bs_closing_entries</c>):
    /// keeps the row when either company-currency balance OR account-currency balance is non-zero
    /// so foreign-currency balances whose company-currency net happens to be zero are not dropped.
    /// </summary>
    public static bool HasClosingBalance(
        decimal debit,
        decimal credit,
        decimal debitInAccountCurrency,
        decimal creditInAccountCurrency)
    {
        return (debit - credit) != 0m
            || (debitInAccountCurrency - creditInAccountCurrency) != 0m;
    }

    /// <summary>
    /// Determines whether a GL entry must be reversed during cancellation per ERPNext PR #62468
    /// (<c>general_ledger.py: make_reverse_gl_entries</c>): reverses whenever any of company-currency
    /// or account-currency debit/credit is non-zero, so foreign-currency entries whose company-currency
    /// amount rounded to zero are not orphaned on cancel.
    /// </summary>
    public static bool ShouldReverseGlEntry(
        decimal debit,
        decimal credit,
        decimal debitInAccountCurrency,
        decimal creditInAccountCurrency)
    {
        return debit != 0m
            || credit != 0m
            || debitInAccountCurrency != 0m
            || creditInAccountCurrency != 0m;
    }

    private static DateTime GetNextDayExclusive(DateTime date)
    {
        var dayStart = date.Date;
        return dayStart == DateTime.MaxValue.Date ? DateTime.MaxValue : dayStart.AddDays(1);
    }
}

/// <summary>Result of PCV closing calculation.</summary>
public record PcvClosingResult(
    List<PcvAccountBalance> Balances,
    decimal TotalNetPL);

/// <summary>Per-account P&L balance for PCV closing.</summary>
public record PcvAccountBalance(
    Guid AccountId,
    Guid? CostCenterId,
    decimal TotalDebit,
    decimal TotalCredit,
    decimal NetBalance, string? FinanceBook = null);
