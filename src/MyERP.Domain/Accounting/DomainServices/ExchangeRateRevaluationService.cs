using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Accounting.DomainServices;

/// <summary>
/// Exchange Rate Revaluation service — finds eligible foreign-currency Balance Sheet accounts
/// and calculates unrealized gain/loss at current exchange rates.
///
/// Per ERPNext rules:
/// - Only Balance Sheet accounts (Asset, Liability, Equity) qualify; Stock accounts excluded
/// - Only leaf accounts with foreign currency and non-zero balance in account or base currency
/// - Party accounts (Receivable/Payable) are revalued per (Account, PartyType, PartyId)
/// - Creates TWO separate Draft JEs: zero-balance JE (ExchangeGainOrLoss) + revaluation JE (ExchangeRateRevaluation)
/// - Reversal JE is always created in Draft status with ReversalOfId set (ERPNext PR #57476)
///
/// Source: erpnext/accounts/doctype/exchange_rate_revaluation/exchange_rate_revaluation.py
/// </summary>
public class ExchangeRateRevaluationService : DomainService
{
    private readonly IRepository<Account, Guid> _accountRepository;
    private readonly IRepository<JournalEntry, Guid> _journalEntryRepository;
    private readonly IRepository<JournalEntryLine, Guid> _journalEntryLineRepository;
    private readonly CurrencyExchangeService _exchangeRateService;

    public ExchangeRateRevaluationService(
        IRepository<Account, Guid> accountRepository,
        IRepository<JournalEntry, Guid> journalEntryRepository,
        IRepository<JournalEntryLine, Guid> journalEntryLineRepository,
        CurrencyExchangeService exchangeRateService)
    {
        _accountRepository = accountRepository;
        _journalEntryRepository = journalEntryRepository;
        _journalEntryLineRepository = journalEntryLineRepository;
        _exchangeRateService = exchangeRateService;
    }

    /// <summary>
    /// Find all accounts (and party sub-balances) eligible for revaluation in a company.
    /// Eligible = foreign currency, Balance Sheet (excluding Stock), leaf, non-zero gain/loss.
    /// </summary>
    public Task<List<EligibleAccountForRevaluation>> GetEligibleAccountsAsync(
        Guid companyId, string companyCurrency, DateTime postingDate)
        => GetEligibleAccountsAsync(companyId, companyCurrency, postingDate, roundingLossAllowance: 0m);

    /// <summary>
    /// Find all accounts (and party sub-balances) eligible for revaluation in a company,
    /// applying <paramref name="roundingLossAllowance"/> to treat sub-threshold residuals as zero.
    /// </summary>
    public async Task<List<EligibleAccountForRevaluation>> GetEligibleAccountsAsync(
        Guid companyId, string companyCurrency, DateTime postingDate, decimal roundingLossAllowance)
    {
        if (roundingLossAllowance < 0m || roundingLossAllowance >= 1m)
        {
            throw new BusinessException("MyERP:02017")
                .WithData("value", roundingLossAllowance);
        }

        var normalizedCompanyCurrency = (companyCurrency ?? string.Empty).Trim();

        var accountQuery = await _accountRepository.GetQueryableAsync();
        var foreignCurrencyAccounts = accountQuery
            .Where(a => a.CompanyId == companyId
                && !a.IsGroup
                && a.Currency != null
                && a.AccountSubType != AccountSubType.Stock
                && (a.AccountType == AccountType.Asset
                    || a.AccountType == AccountType.Liability
                    || a.AccountType == AccountType.Equity))
            .ToList()
            .Where(a => !string.IsNullOrWhiteSpace(a.Currency)
                && !string.Equals(a.Currency!.Trim(), normalizedCompanyCurrency, StringComparison.OrdinalIgnoreCase))
            .OrderBy(a => a.AccountCode, StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.AccountName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (!foreignCurrencyAccounts.Any())
            return new List<EligibleAccountForRevaluation>();

        var accountMap = foreignCurrencyAccounts.ToDictionary(a => a.Id);
        var accountIds = accountMap.Keys.ToHashSet();

        var jeQuery = await _journalEntryRepository.GetQueryableAsync();
        var lineQuery = await _journalEntryLineRepository.GetQueryableAsync();

        // Date-only upper bound so timestamped postings on postingDate are included (ERPNext parity)
        var asOfNextDay = postingDate.Date == DateTime.MaxValue.Date
            ? DateTime.MaxValue
            : postingDate.Date.AddDays(1);

        var postedJeDates = jeQuery
            .Where(j => j.CompanyId == companyId
                && j.Status == DocumentStatus.Posted
                && j.PostingDate < asOfNextDay)
            .Select(j => new { j.Id, j.PostingDate })
            .ToList()
            .ToDictionary(j => j.Id, j => j.PostingDate);

        if (postedJeDates.Count == 0)
            return new List<EligibleAccountForRevaluation>();

        var relevantLines = lineQuery
            .Where(l => accountIds.Contains(l.AccountId))
            .ToList()
            .Where(l => postedJeDates.ContainsKey(l.JournalEntryId))
            .ToList();

        if (relevantLines.Count == 0)
            return new List<EligibleAccountForRevaluation>();

        // Group by (AccountId, PartyType, PartyId) per ERPNext exchange_rate_revaluation.py:255
        var grouped = relevantLines.GroupBy(l => (
            l.AccountId,
            PartyType: string.IsNullOrWhiteSpace(l.PartyType) ? null : l.PartyType.Trim(),
            l.PartyId));

        var exchangeRateCache = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var result = new List<EligibleAccountForRevaluation>();

        foreach (var group in grouped)
        {
            var account = accountMap[group.Key.AccountId];
            var accountCurrency = account.Currency!.Trim();

            var balanceInCompanyCurrency = Math.Round(
                group.Sum(l => l.IsDebit ? l.Amount : -l.Amount),
                2,
                MidpointRounding.AwayFromZero);
            var balanceInAccountCurrency = Math.Round(
                group.Sum(l => l.IsDebit ? l.AmountInAccountCurrency : -l.AmountInAccountCurrency),
                2,
                MidpointRounding.AwayFromZero);

            if (Math.Abs(balanceInAccountCurrency) <= roundingLossAllowance)
                balanceInAccountCurrency = 0m;
            if (Math.Abs(balanceInCompanyCurrency) <= roundingLossAllowance)
                balanceInCompanyCurrency = 0m;

            if (balanceInAccountCurrency == 0m && balanceInCompanyCurrency == 0m)
                continue;

            var isZeroBalance = balanceInAccountCurrency == 0m || balanceInCompanyCurrency == 0m;

            decimal currentExchangeRate;
            decimal newExchangeRate;
            decimal newBalanceInCompanyCurrency;
            decimal gainLoss;

            if (!isZeroBalance)
            {
                currentExchangeRate = balanceInCompanyCurrency / balanceInAccountCurrency;
                if (!exchangeRateCache.TryGetValue(accountCurrency, out newExchangeRate))
                {
                    newExchangeRate = await _exchangeRateService.GetExchangeRateAsync(
                        accountCurrency, normalizedCompanyCurrency, postingDate);
                    exchangeRateCache[accountCurrency] = newExchangeRate;
                }

                newBalanceInCompanyCurrency = Math.Round(
                    balanceInAccountCurrency * newExchangeRate,
                    2,
                    MidpointRounding.AwayFromZero);
                gainLoss = newBalanceInCompanyCurrency - balanceInCompanyCurrency;
            }
            else if (balanceInCompanyCurrency != 0m)
            {
                // Foreign currency settled to 0, residual company-currency balance remains
                currentExchangeRate = 0m;
                newExchangeRate = 0m;
                newBalanceInCompanyCurrency = 0m;
                gainLoss = -balanceInCompanyCurrency;
            }
            else
            {
                // Company currency settled to 0, residual foreign-currency balance remains
                // Per ERPNext calculate_exchange_rate_using_last_gle (PR #71157)
                var candidates = group
                    .Where(l => l.Amount != 0m && l.AmountInAccountCurrency != 0m)
                    .Select(l => new GlEntryExchangeRateCandidate(
                        l.Id,
                        postedJeDates[l.JournalEntryId],
                        l.CreationTime,
                        "JournalEntry",
                        l.JournalEntryId,
                        Math.Abs(l.Amount / l.AmountInAccountCurrency)))
                    .ToList();

                var lastEntry = SelectLastGlEntryForExchangeRate(candidates);
                currentExchangeRate = lastEntry?.ExchangeRate ?? 0m;
                newExchangeRate = 0m;
                newBalanceInCompanyCurrency = 0m;
                gainLoss = Math.Round(
                    -(currentExchangeRate * balanceInAccountCurrency),
                    2,
                    MidpointRounding.AwayFromZero);
            }

            if (gainLoss == 0m)
                continue;

            result.Add(new EligibleAccountForRevaluation
            {
                AccountId = account.Id,
                AccountCode = account.AccountCode,
                AccountName = account.AccountName,
                AccountCurrency = accountCurrency,
                PartyType = group.Key.PartyType,
                PartyId = group.Key.PartyId,
                BalanceInAccountCurrency = balanceInAccountCurrency,
                BalanceInCompanyCurrency = balanceInCompanyCurrency,
                CurrentExchangeRate = currentExchangeRate,
                NewExchangeRate = newExchangeRate,
                NewBalanceInCompanyCurrency = newBalanceInCompanyCurrency,
                GainLoss = gainLoss,
                ZeroBalance = isZeroBalance,
            });
        }

        return result
            .OrderBy(r => r.AccountCode, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.AccountName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.PartyType, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.PartyId)
            .ToList();
    }

    /// <summary>
    /// Build a Draft Revaluation Journal Entry for non-zero-balance entries of a submitted ERR document.
    /// Does NOT post or insert — caller controls EntryNumber, optional Post() per Company.SubmitErrJournals, and persistence.
    /// Per ERPNext: voucher_type = "Exchange Rate Revaluation", multi_currency = 1, two lines per foreign account
    /// (new rate vs current rate) so account-currency balance is unchanged while company-currency balance moves by GainLoss.
    /// </summary>
    public Task<JournalEntry> CreateRevaluationJournalEntryAsync(
        ExchangeRateRevaluation err,
        Guid fiscalYearId,
        string companyCurrency = "MYR",
        Guid? defaultCostCenterId = null)
    {
        if (err.Status != ExchangeRateRevaluationStatus.Submitted)
            throw new BusinessException("MyERP:01001");

        var revalEntries = err.Entries.Where(e => !e.IsZeroBalance && e.GainLoss != 0m).ToList();
        if (revalEntries.Count == 0)
        {
            throw new BusinessException("MyERP:02018")
                .WithData("detail", "No non-zero-balance accounts have unrealized gain/loss to revalue.");
        }

        var je = new JournalEntry(
            Guid.NewGuid(),
            err.CompanyId,
            fiscalYearId,
            err.PostingDate,
            err.TenantId)
        {
            VoucherType = JournalEntryVoucherType.ExchangeRateRevaluation,
            IsMultiCurrency = true,
            ReferenceType = "ExchangeRateRevaluation",
            ReferenceId = err.Id,
            Narration = $"Exchange rate revaluation as of {err.PostingDate:yyyy-MM-dd}",
        };

        foreach (var entry in revalEntries)
        {
            var acctAbs = Math.Abs(entry.BalanceInAccountCurrency);
            var curCompAbs = Math.Abs(entry.CurrentBalanceInCompanyCurrency);
            var newCompAbs = Math.Abs(entry.NewBalanceInCompanyCurrency);

            if (Math.Sign(entry.BalanceInAccountCurrency) == Math.Sign(entry.CurrentBalanceInCompanyCurrency)
                && newCompAbs > 0m
                && curCompAbs > 0m)
            {
                var balanceIsDebit = entry.BalanceInAccountCurrency > 0m;
                var currentRate = Math.Round(curCompAbs / acctAbs, 6, MidpointRounding.AwayFromZero);

                // Line 1: re-book account balance at new exchange rate
                je.AddLine(new JournalEntryLine(
                    Guid.NewGuid(),
                    je.Id,
                    entry.AccountId,
                    newCompAbs,
                    isDebit: balanceIsDebit,
                    entry.AccountCurrency,
                    acctAbs,
                    entry.NewExchangeRate,
                    $"Revaluation at rate {entry.NewExchangeRate:0.######}")
                {
                    TenantId = err.TenantId,
                    PartyType = entry.PartyType,
                    PartyId = entry.PartyId,
                });

                // Line 2: reverse account balance at previous exchange rate (net 0 in account currency)
                je.AddLine(new JournalEntryLine(
                    Guid.NewGuid(),
                    je.Id,
                    entry.AccountId,
                    curCompAbs,
                    isDebit: !balanceIsDebit,
                    entry.AccountCurrency,
                    acctAbs,
                    currentRate,
                    $"Revaluation previous rate {currentRate:0.######}")
                {
                    TenantId = err.TenantId,
                    PartyType = entry.PartyType,
                    PartyId = entry.PartyId,
                });
            }
            else
            {
                // Fallback for opposite-sign balances or zero new balance: adjust base currency only
                var absGainLoss = Math.Abs(entry.GainLoss);
                je.AddLine(new JournalEntryLine(
                    Guid.NewGuid(),
                    je.Id,
                    entry.AccountId,
                    absGainLoss,
                    isDebit: entry.GainLoss > 0m,
                    entry.AccountCurrency,
                    amountInAccountCurrency: 0m,
                    exchangeRate: 0m,
                    "Exchange rate revaluation adjustment")
                {
                    TenantId = err.TenantId,
                    PartyType = entry.PartyType,
                    PartyId = entry.PartyId,
                });
            }
        }

        // Single balancing offset line on Unrealized Exchange Gain/Loss account (ERPNext lines 583-598)
        var netDiff = Math.Round(je.TotalDebit - je.TotalCredit, 2, MidpointRounding.AwayFromZero);
        if (netDiff != 0m)
        {
            var absDiff = Math.Abs(netDiff);
            je.AddLine(new JournalEntryLine(
                Guid.NewGuid(),
                je.Id,
                err.ExchangeGainLossAccountId,
                absDiff,
                isDebit: netDiff < 0m,
                companyCurrency,
                absDiff,
                exchangeRate: 1m,
                netDiff > 0m ? "Unrealized exchange gain" : "Unrealized exchange loss")
            {
                TenantId = err.TenantId,
                CostCenterId = defaultCostCenterId,
            });
        }

        return Task.FromResult(je);
    }

    /// <summary>
    /// Build a Draft Zero-Balance Journal Entry for entries where one currency has zero balance
    /// and the other carries a residual balance. Returns null if no zero-balance entries exist.
    /// Per ERPNext: voucher_type = "Exchange Gain Or Loss", multi_currency = 1.
    /// </summary>
    public Task<JournalEntry?> CreateZeroBalanceJournalEntryAsync(
        ExchangeRateRevaluation err,
        Guid fiscalYearId,
        string companyCurrency = "MYR",
        Guid? defaultCostCenterId = null)
    {
        if (err.Status != ExchangeRateRevaluationStatus.Submitted)
            throw new BusinessException("MyERP:01001");

        var zeroEntries = err.Entries.Where(e => e.IsZeroBalance && e.GainLoss != 0m).ToList();
        if (zeroEntries.Count == 0)
            return Task.FromResult<JournalEntry?>(null);

        var je = new JournalEntry(
            Guid.NewGuid(),
            err.CompanyId,
            fiscalYearId,
            err.PostingDate,
            err.TenantId)
        {
            VoucherType = JournalEntryVoucherType.ExchangeGainOrLoss,
            IsMultiCurrency = true,
            ReferenceType = "ExchangeRateRevaluation",
            ReferenceId = err.Id,
            Narration = $"Zero-balance exchange rate revaluation as of {err.PostingDate:yyyy-MM-dd}",
        };

        foreach (var entry in zeroEntries)
        {
            if (entry.BalanceInAccountCurrency == 0m && entry.CurrentBalanceInCompanyCurrency != 0m)
            {
                var baseAbs = Math.Abs(entry.CurrentBalanceInCompanyCurrency);
                // Clear residual base-currency balance without altering zero account-currency balance
                je.AddLine(new JournalEntryLine(
                    Guid.NewGuid(),
                    je.Id,
                    entry.AccountId,
                    baseAbs,
                    isDebit: entry.CurrentBalanceInCompanyCurrency < 0m,
                    entry.AccountCurrency,
                    amountInAccountCurrency: 0m,
                    exchangeRate: 0m,
                    "Zero-balance base currency write-off")
                {
                    TenantId = err.TenantId,
                    PartyType = entry.PartyType,
                    PartyId = entry.PartyId,
                });

                je.AddLine(new JournalEntryLine(
                    Guid.NewGuid(),
                    je.Id,
                    err.ExchangeGainLossAccountId,
                    Math.Abs(entry.GainLoss),
                    isDebit: entry.GainLoss < 0m,
                    companyCurrency,
                    Math.Abs(entry.GainLoss),
                    exchangeRate: 1m,
                    entry.GainLoss > 0m ? "Exchange gain on zero-balance account" : "Exchange loss on zero-balance account")
                {
                    TenantId = err.TenantId,
                    CostCenterId = defaultCostCenterId,
                });
            }
            else if (entry.CurrentBalanceInCompanyCurrency == 0m && entry.BalanceInAccountCurrency != 0m)
            {
                var acctAbs = Math.Abs(entry.BalanceInAccountCurrency);
                // Clear residual account-currency balance without altering zero base-currency balance
                je.AddLine(new JournalEntryLine(
                    Guid.NewGuid(),
                    je.Id,
                    entry.AccountId,
                    amountInCompanyCurrency: 0m,
                    isDebit: entry.BalanceInAccountCurrency < 0m,
                    entry.AccountCurrency,
                    amountInAccountCurrency: acctAbs,
                    exchangeRate: 0m,
                    "Zero-balance account currency write-off")
                {
                    TenantId = err.TenantId,
                    PartyType = entry.PartyType,
                    PartyId = entry.PartyId,
                });

                je.AddLine(new JournalEntryLine(
                    Guid.NewGuid(),
                    je.Id,
                    err.ExchangeGainLossAccountId,
                    amountInCompanyCurrency: 0m,
                    isDebit: entry.GainLoss < 0m,
                    companyCurrency,
                    amountInAccountCurrency: Math.Abs(entry.GainLoss),
                    exchangeRate: 1m,
                    entry.GainLoss > 0m ? "Exchange gain on zero-balance account" : "Exchange loss on zero-balance account")
                {
                    TenantId = err.TenantId,
                    CostCenterId = defaultCostCenterId,
                });
            }
        }

        return Task.FromResult<JournalEntry?>(je.Lines.Any() ? je : null);
    }

    /// <summary>
    /// Build a Draft reversal Journal Entry for an existing posted ERR Journal Entry.
    /// Does NOT post or insert — per ERPNext PR #57476, reversal must remain in Draft status for review.
    /// Copies full line fidelity (multi-currency, party, cost center, project, finance book) with debit/credit swapped.
    /// </summary>
    public Task<JournalEntry> CreateReversalJournalEntryAsync(
        JournalEntry originalJe,
        Guid fiscalYearId,
        Guid? tenantId = null,
        DateTime? reversalPostingDate = null)
    {
        if (originalJe.Status != DocumentStatus.Posted)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Only posted revaluation journal entries can be reversed.");
        }

        if (originalJe.ReversalOfId.HasValue || originalJe.VoucherType == JournalEntryVoucherType.Reversal)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Cannot reverse a journal entry that is already a reversal.");
        }

        var postingDate = reversalPostingDate?.Date ?? DateTime.UtcNow.Date;
        var label = string.IsNullOrWhiteSpace(originalJe.EntryNumber)
            ? originalJe.Id.ToString("N")[..8].ToUpperInvariant()
            : originalJe.EntryNumber;

        var reversal = new JournalEntry(
            Guid.NewGuid(),
            originalJe.CompanyId,
            fiscalYearId,
            postingDate,
            tenantId ?? originalJe.TenantId)
        {
            VoucherType = JournalEntryVoucherType.Reversal,
            ReversalOfId = originalJe.Id,
            IsMultiCurrency = originalJe.IsMultiCurrency,
            ReferenceType = originalJe.ReferenceType ?? "ExchangeRateRevaluation",
            ReferenceId = originalJe.ReferenceId,
            Narration = $"Reversal of Exchange Rate Revaluation {label}",
        };

        foreach (var line in originalJe.Lines)
        {
            reversal.AddReversalLine(line);
        }

        return Task.FromResult(reversal);
    }

    /// <summary>
    /// Selects the latest non-cancelled GL entry to derive the current exchange rate
    /// per ERPNext PR #71157 (<c>exchange_rate_revaluation.py: calculate_exchange_rate_using_last_gle</c>):
    /// orders by <c>(PostingDate DESC, CreationTime DESC, Id DESC)</c> so same-day entries resolve
    /// deterministically to the most recently created ledger entry rather than arbitrary ID ordering.
    /// </summary>
    public static GlEntryExchangeRateCandidate? SelectLastGlEntryForExchangeRate(
        IEnumerable<GlEntryExchangeRateCandidate>? entries)
    {
        if (entries == null)
        {
            return null;
        }

        return entries
            .Where(e => !e.IsCancelled)
            .OrderByDescending(e => e.PostingDate)
            .ThenByDescending(e => e.CreationTime)
            .ThenByDescending(e => e.Id)
            .FirstOrDefault();
    }
}

/// <summary>GL entry candidate used to determine latest exchange rate for revaluation (ERPNext PR #71157).</summary>
public readonly record struct GlEntryExchangeRateCandidate(
    Guid Id,
    DateTime PostingDate,
    DateTime CreationTime,
    string VoucherType,
    Guid VoucherId,
    decimal ExchangeRate,
    bool IsCancelled = false);

/// <summary>
/// Represents an account (or party sub-account) eligible for exchange rate revaluation with calculated gain/loss.
/// </summary>
public class EligibleAccountForRevaluation
{
    public Guid AccountId { get; set; }
    public string? AccountCode { get; set; }
    public string AccountName { get; set; } = null!;
    public string AccountCurrency { get; set; } = null!;
    public string? PartyType { get; set; }
    public Guid? PartyId { get; set; }
    public decimal BalanceInAccountCurrency { get; set; }
    public decimal BalanceInCompanyCurrency { get; set; }
    public decimal CurrentExchangeRate { get; set; }
    public decimal NewExchangeRate { get; set; }
    public decimal NewBalanceInCompanyCurrency { get; set; }
    public decimal GainLoss { get; set; }
    public bool ZeroBalance { get; set; }
}
