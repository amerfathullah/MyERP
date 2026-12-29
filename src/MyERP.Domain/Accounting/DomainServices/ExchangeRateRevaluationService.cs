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
/// Exchange Rate Revaluation: reads foreign-currency Balance Sheet balances from the ledger, values them
/// at the rate of the revaluation date and books the unrealized gain or loss.
///
/// Per ERPNext rules:
/// - Only leaf Balance Sheet accounts (Asset, Liability, Equity) in a foreign currency, never stock accounts
/// - Balances are taken per account and party
/// - A balance left in one currency only is written off by its own journal; the rest is revalued by another
/// - Journals and their reversals start as Draft
///
/// Source: erpnext/accounts/doctype/exchange_rate_revaluation/exchange_rate_revaluation.py
/// </summary>
public class ExchangeRateRevaluationService : DomainService
{
    public const string ReferenceType = "ExchangeRateRevaluation";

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
    /// Balances with an exchange gain or loss at <paramref name="postingDate"/>, one row per account and party.
    /// </summary>
    public async Task<List<EligibleAccountForRevaluation>> GetEligibleAccountsAsync(
        Guid companyId, string companyCurrency, DateTime postingDate, decimal roundingLossAllowance = 0m)
    {
        var accountQuery = await _accountRepository.GetQueryableAsync();
        var accounts = accountQuery
            .Where(a => a.CompanyId == companyId
                && !a.IsGroup
                && a.Currency != null
                && a.Currency != ""
                && a.Currency != companyCurrency
                && a.AccountSubType != AccountSubType.Stock
                && (a.AccountType == AccountType.Asset
                    || a.AccountType == AccountType.Liability
                    || a.AccountType == AccountType.Equity))
            .OrderBy(a => a.AccountCode)
            .ToList();

        var result = new List<EligibleAccountForRevaluation>();
        if (accounts.Count == 0)
            return result;

        var accountIds = accounts.Select(a => a.Id).ToList();
        var asOfNextDay = postingDate.Date == DateTime.MaxValue.Date ? DateTime.MaxValue : postingDate.Date.AddDays(1);
        var linesByAccount = await GetLedgerLinesAsync(companyId, accountIds, asOfNextDay);
        var rates = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);

        async Task<decimal> GetRateAsync(string currency, DateTime date)
        {
            var key = $"{currency}|{date:yyyyMMdd}";
            if (!rates.TryGetValue(key, out var rate))
            {
                rate = await _exchangeRateService.GetExchangeRateAsync(
                    currency, companyCurrency, date, throwOnMissing: true);
                rates[key] = rate;
            }
            return rate;
        }

        foreach (var account in accounts)
        {
            foreach (var group in linesByAccount[account.Id]
                         .GroupBy(l => (PartyType: l.PartyId.HasValue ? l.PartyType : null, l.PartyId))
                         .OrderBy(g => g.Key.PartyType).ThenBy(g => g.Key.PartyId))
            {
                decimal companyBalance = 0m, accountBalance = 0m;
                foreach (var line in group)
                {
                    var sign = line.IsDebit ? 1m : -1m;
                    companyBalance += sign * line.Amount;
                    accountBalance += sign * await GetAmountInAccountCurrencyAsync(line, account.Currency!, GetRateAsync);
                }

                if (companyBalance == accountBalance)
                    continue;

                accountBalance = RoundBalance(accountBalance, roundingLossAllowance);
                companyBalance = RoundBalance(companyBalance, roundingLossAllowance);
                if (accountBalance == 0m && companyBalance == 0m)
                    continue;

                var hasBothBalances = accountBalance != 0m && companyBalance != 0m;
                var newRate = hasBothBalances ? await GetRateAsync(account.Currency!, postingDate.Date) : 0m;
                var lastLedgerRate = companyBalance == 0m ? GetLastLedgerRate(group, account.Currency!) : 0m;

                var entry = ExchangeRateRevaluationEntry.Calculate(
                    Guid.Empty, account.Id, account.Currency!, group.Key.PartyType, group.Key.PartyId,
                    accountBalance, companyBalance, newRate, lastLedgerRate);
                if (entry.GainLoss == 0m)
                    continue;

                result.Add(new EligibleAccountForRevaluation
                {
                    AccountId = account.Id,
                    AccountName = account.AccountName,
                    AccountCode = account.AccountCode,
                    AccountCurrency = account.Currency!,
                    PartyType = entry.PartyType,
                    PartyId = entry.PartyId,
                    BalanceInAccountCurrency = accountBalance,
                    BalanceInCompanyCurrency = companyBalance,
                    CurrentExchangeRate = entry.CurrentExchangeRate,
                    NewExchangeRate = entry.NewExchangeRate,
                    NewBalanceInAccountCurrency = entry.NewBalanceInAccountCurrency,
                    NewBalanceInCompanyCurrency = entry.NewBalanceInCompanyCurrency,
                    ZeroBalance = entry.ZeroBalance,
                    GainLoss = entry.GainLoss,
                    LastLedgerRate = lastLedgerRate,
                });
            }
        }

        return result;
    }

    /// <summary>
    /// Journal that writes off balances left in one currency only, or null when the document has none.
    /// Per ERPNext make_jv_for_zero_balance(): voucher type Exchange Gain Or Loss.
    /// </summary>
    public JournalEntry? BuildZeroBalanceJournal(
        ExchangeRateRevaluation revaluation, Guid fiscalYearId, Guid? costCenterId)
    {
        if (!revaluation.NeedsZeroBalanceJournal)
            return null;

        var journal = CreateJournal(revaluation, fiscalYearId, JournalEntryVoucherType.ExchangeGainOrLoss);
        foreach (var entry in revaluation.Entries.Where(e => e.ZeroBalance))
        {
            // The rest moves out of the account in the currency it is left in; the other currency stays at zero.
            AddSignedLine(journal, entry.AccountId, -entry.CurrentBalanceInCompanyCurrency,
                -entry.BalanceInAccountCurrency, entry.AccountCurrency, 0m, entry, costCenterId);

            var offsetsCompanyCurrency = entry.CurrentBalanceInCompanyCurrency != 0m;
            AddSignedLine(journal, revaluation.ExchangeGainLossAccountId,
                offsetsCompanyCurrency ? -entry.GainLoss : 0m, -entry.GainLoss, null, 1m, null, costCenterId);
        }

        journal.Validate();
        return journal;
    }

    /// <summary>
    /// Journal that restates every remaining balance at the new rate, or null when the document has none.
    /// Per ERPNext make_jv_for_revaluation(): each balance is booked in full at the new rate and taken out at
    /// the current one, so the account-currency balance does not move; the difference goes to the unrealized
    /// exchange gain/loss account in one line.
    /// </summary>
    public JournalEntry? BuildRevaluationJournal(
        ExchangeRateRevaluation revaluation, Guid fiscalYearId, Guid? costCenterId)
    {
        if (!revaluation.NeedsRevaluationJournal)
            return null;

        var journal = CreateJournal(revaluation, fiscalYearId, JournalEntryVoucherType.ExchangeRateRevaluation);
        foreach (var entry in revaluation.Entries.Where(e => !e.ZeroBalance))
        {
            AddSignedLine(journal, entry.AccountId, entry.NewBalanceInCompanyCurrency,
                entry.BalanceInAccountCurrency, entry.AccountCurrency, entry.NewExchangeRate, entry, costCenterId);
            AddSignedLine(journal, entry.AccountId, -entry.CurrentBalanceInCompanyCurrency,
                -entry.BalanceInAccountCurrency, entry.AccountCurrency, entry.CurrentExchangeRate, entry, costCenterId);
        }

        if (revaluation.GainLossUnbooked != 0m)
        {
            AddSignedLine(journal, revaluation.ExchangeGainLossAccountId,
                -revaluation.GainLossUnbooked, -revaluation.GainLossUnbooked, null, 1m, null, costCenterId);
        }

        journal.Validate();
        return journal;
    }

    /// <summary>
    /// Draft journal that undoes a posted revaluation journal on a later date (ERPNext make_reverse_journal).
    /// </summary>
    public JournalEntry BuildReversalJournal(JournalEntry original, Guid fiscalYearId, DateTime postingDate)
    {
        var reversal = new JournalEntry(
            GuidGenerator.Create(), original.CompanyId, fiscalYearId, postingDate.Date, original.TenantId)
        {
            VoucherType = JournalEntryVoucherType.Reversal,
            ReversalOfId = original.Id,
            ReferenceType = original.ReferenceType,
            ReferenceId = original.ReferenceId,
            ReferenceNumber = original.ReferenceNumber,
            IsMultiCurrency = original.IsMultiCurrency,
            Narration = $"Reversal of Journal Entry {original.EntryNumber}",
        };
        foreach (var line in original.Lines)
            reversal.AddReversalLine(line);

        return reversal;
    }

    private JournalEntry CreateJournal(
        ExchangeRateRevaluation revaluation, Guid fiscalYearId, JournalEntryVoucherType voucherType)
        => new(GuidGenerator.Create(), revaluation.CompanyId, fiscalYearId, revaluation.PostingDate, revaluation.TenantId)
        {
            VoucherType = voucherType,
            ReferenceType = ReferenceType,
            ReferenceId = revaluation.Id,
            IsMultiCurrency = true,
            Narration = $"Exchange Rate Revaluation as of {revaluation.PostingDate:yyyy-MM-dd}",
        };

    /// <summary>Adds a line from signed amounts (debit positive). Both currencies share the line's side.</summary>
    private void AddSignedLine(
        JournalEntry journal, Guid accountId, decimal companyAmount, decimal accountAmount,
        string? accountCurrency, decimal exchangeRate, ExchangeRateRevaluationEntry? party, Guid? costCenterId)
    {
        var isDebit = companyAmount != 0m ? companyAmount > 0m : accountAmount > 0m;
        journal.AddLine(new JournalEntryLine(
            GuidGenerator.Create(), journal.Id, accountId, Math.Abs(companyAmount), isDebit)
        {
            AccountCurrency = accountCurrency,
            AmountInAccountCurrency = isDebit ? accountAmount : -accountAmount,
            ExchangeRate = exchangeRate,
            PartyType = party?.PartyType,
            PartyId = party?.PartyId,
            CostCenterId = costCenterId,
        });
    }

    private async Task<ILookup<Guid, LedgerLine>> GetLedgerLinesAsync(
        Guid companyId, List<Guid> accountIds, DateTime before)
    {
        var journals = await _journalEntryRepository.GetQueryableAsync();
        var lines = await _journalEntryLineRepository.GetQueryableAsync();

        return (from line in lines
                join journal in journals on line.JournalEntryId equals journal.Id
                where accountIds.Contains(line.AccountId)
                    && journal.CompanyId == companyId
                    && journal.Status == Core.DocumentStatus.Posted
                    && journal.PostingDate < before
                select new LedgerLine
                {
                    Id = line.Id,
                    AccountId = line.AccountId,
                    PartyType = line.PartyType,
                    PartyId = line.PartyId,
                    IsDebit = line.IsDebit,
                    Amount = line.Amount,
                    AccountCurrency = line.AccountCurrency,
                    AmountInAccountCurrency = line.AmountInAccountCurrency,
                    JournalEntryId = journal.Id,
                    PostingDate = journal.PostingDate,
                    CreationTime = journal.CreationTime,
                })
            .ToList()
            .ToLookup(l => l.AccountId);
    }

    /// <summary>
    /// A line records its own currency. When that is not the account's (a company-currency document posted
    /// to a foreign account), the company amount is converted at the rate of its posting date.
    /// </summary>
    private static async Task<decimal> GetAmountInAccountCurrencyAsync(
        LedgerLine line, string accountCurrency, Func<string, DateTime, Task<decimal>> getRate)
    {
        if (string.Equals(line.AccountCurrency, accountCurrency, StringComparison.OrdinalIgnoreCase))
            return line.AmountInAccountCurrency;
        if (line.Amount == 0m)
            return 0m;

        var rate = await getRate(accountCurrency, line.PostingDate.Date);
        return rate > 0m ? line.Amount / rate : 0m;
    }

    private static decimal RoundBalance(decimal balance, decimal roundingLossAllowance)
    {
        var rounded = Math.Round(balance, 2, MidpointRounding.AwayFromZero);
        return Math.Abs(rounded) <= roundingLossAllowance ? 0m : rounded;
    }

    /// <summary>
    /// Rate of the last ledger entry that moved both currencies
    /// (ERPNext calculate_exchange_rate_using_last_gle).
    /// </summary>
    private static decimal GetLastLedgerRate(IEnumerable<LedgerLine> lines, string accountCurrency)
    {
        var last = SelectLastGlEntryForExchangeRate(lines
            .Where(l => l.Amount != 0m && l.AmountInAccountCurrency != 0m
                && string.Equals(l.AccountCurrency, accountCurrency, StringComparison.OrdinalIgnoreCase))
            .Select(l => new GlEntryExchangeRateCandidate(
                l.Id, l.PostingDate, l.CreationTime, "JournalEntry", l.JournalEntryId,
                l.Amount / l.AmountInAccountCurrency)));
        return Math.Round(last?.ExchangeRate ?? 0m, 9);
    }

    private sealed class LedgerLine
    {
        public Guid Id { get; init; }
        public Guid AccountId { get; init; }
        public string? PartyType { get; init; }
        public Guid? PartyId { get; init; }
        public bool IsDebit { get; init; }
        public decimal Amount { get; init; }
        public string? AccountCurrency { get; init; }
        public decimal AmountInAccountCurrency { get; init; }
        public Guid JournalEntryId { get; init; }
        public DateTime PostingDate { get; init; }
        public DateTime CreationTime { get; init; }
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

/// <summary>One account (and party) balance with the gain or loss it makes at the new rate.</summary>
public class EligibleAccountForRevaluation
{
    public Guid AccountId { get; set; }
    public string AccountCode { get; set; } = null!;
    public string AccountName { get; set; } = null!;
    public string AccountCurrency { get; set; } = null!;
    public string? PartyType { get; set; }
    public Guid? PartyId { get; set; }
    public decimal BalanceInAccountCurrency { get; set; }
    public decimal BalanceInCompanyCurrency { get; set; }
    public decimal CurrentExchangeRate { get; set; }
    public decimal NewExchangeRate { get; set; }
    public decimal NewBalanceInAccountCurrency { get; set; }
    public decimal NewBalanceInCompanyCurrency { get; set; }
    public bool ZeroBalance { get; set; }
    public decimal GainLoss { get; set; }
    public decimal LastLedgerRate { get; set; }
}
