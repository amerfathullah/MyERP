using System;
using System.Collections.Generic;
using System.Linq;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Accounting.Entities;

/// <summary>
/// Exchange Rate Revaluation document — revalues foreign currency Balance Sheet accounts
/// at period-end to recognize unrealized exchange gain/loss.
/// 
/// Creates TWO separate JEs per ERPNext pattern:
/// 1. Zero-balance JE (for accounts with zeroed-out currency)
/// 2. Revaluation JE (for accounts with balances in both currencies)
/// 
/// Source: erpnext/accounts/doctype/exchange_rate_revaluation/exchange_rate_revaluation.py
/// </summary>
public class ExchangeRateRevaluation : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    /// <summary>Date of revaluation (typically period-end).</summary>
    public DateTime PostingDate { get; set; }

    /// <summary>Reference to the Unrealized Exchange Gain/Loss account.</summary>
    public Guid ExchangeGainLossAccountId { get; set; }

    /// <summary>Allowance for rounding loss on zero-balance accounts. Range [0, 1).</summary>
    public decimal RoundingLossAllowance { get; set; }

    /// <summary>Total unrealized gain (positive) or loss (negative) from revaluation.</summary>
    public decimal TotalGainLoss { get; private set; }

    /// <summary>Part of the total on rows whose balance is gone in one of the two currencies (zero-balance journal).</summary>
    public decimal GainLossBooked { get; private set; }

    /// <summary>Part of the total on rows that still carry a balance in both currencies (revaluation journal).</summary>
    public decimal GainLossUnbooked { get; private set; }

    /// <summary>Whether some balance has to be written off by the zero-balance journal.</summary>
    public bool NeedsZeroBalanceJournal => GainLossBooked != 0m;

    /// <summary>Whether some balance has to be restated by the revaluation journal.</summary>
    public bool NeedsRevaluationJournal => Entries.Any(e => !e.ZeroBalance);

    /// <summary>Document status.</summary>
    public ExchangeRateRevaluationStatus Status { get; private set; } = ExchangeRateRevaluationStatus.Draft;

    /// <summary>Per-account revaluation detail lines.</summary>
    public ICollection<ExchangeRateRevaluationEntry> Entries { get; private set; }
        = new List<ExchangeRateRevaluationEntry>();

    /// <summary>ID of the generated revaluation Journal Entry.</summary>
    public Guid? RevaluationJournalEntryId { get; set; }

    /// <summary>ID of the generated zero-balance Journal Entry.</summary>
    public Guid? ZeroBalanceJournalEntryId { get; set; }

    protected ExchangeRateRevaluation() { }

    public ExchangeRateRevaluation(
        Guid id,
        Guid companyId,
        DateTime postingDate,
        Guid exchangeGainLossAccountId,
        decimal roundingLossAllowance = 0m,
        Guid? tenantId = null) : base(id)
    {
        CompanyId = companyId;
        PostingDate = postingDate;
        ExchangeGainLossAccountId = exchangeGainLossAccountId;
        TenantId = tenantId;

        if (roundingLossAllowance < 0 || roundingLossAllowance >= 1)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Rounding Loss Allowance should be between 0 and 1.");
        }
        RoundingLossAllowance = roundingLossAllowance;
    }

    /// <summary>
    /// Add a revaluation entry for an account.
    /// </summary>
    public void AddEntry(
        Guid accountId,
        string accountCurrency,
        decimal balanceInAccountCurrency,
        decimal currentBalanceInCompanyCurrency,
        decimal newExchangeRate)
        => AddBalance(accountId, accountCurrency, null, null,
            balanceInAccountCurrency, currentBalanceInCompanyCurrency, newExchangeRate);

    /// <summary>
    /// Add an entry for a party-specific balance (per-customer/supplier revaluation).
    /// </summary>
    public void AddPartyEntry(
        Guid accountId,
        string accountCurrency,
        string partyType,
        Guid partyId,
        decimal balanceInAccountCurrency,
        decimal currentBalanceInCompanyCurrency,
        decimal newExchangeRate)
        => AddBalance(accountId, accountCurrency, partyType, partyId,
            balanceInAccountCurrency, currentBalanceInCompanyCurrency, newExchangeRate);

    /// <summary>
    /// Adds the balance of an account (and party) at the revaluation date. Balances are signed: debit
    /// positive, credit negative. <paramref name="lastLedgerRate"/> values a balance that is left in
    /// account currency only.
    /// </summary>
    public void AddBalance(
        Guid accountId,
        string accountCurrency,
        string? partyType,
        Guid? partyId,
        decimal balanceInAccountCurrency,
        decimal balanceInCompanyCurrency,
        decimal newExchangeRate,
        decimal lastLedgerRate = 0m)
    {
        if (Status != ExchangeRateRevaluationStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        var entry = ExchangeRateRevaluationEntry.Calculate(
            Id, accountId, accountCurrency, partyType, partyId,
            balanceInAccountCurrency, balanceInCompanyCurrency, newExchangeRate, lastLedgerRate);

        // Skip entry if there is no gain or loss (ERPNext PR #49306 / commit e5affb16c7)
        if (entry.GainLoss == 0)
            return;

        Entries.Add(entry);
        RecalculateTotals();
    }

    private void RecalculateTotals()
    {
        GainLossBooked = Entries.Where(e => e.ZeroBalance).Sum(e => e.GainLoss);
        GainLossUnbooked = Entries.Where(e => !e.ZeroBalance).Sum(e => e.GainLoss);
        TotalGainLoss = GainLossBooked + GainLossUnbooked;
    }

    /// <summary>
    /// Submit the revaluation. Removes zero-gain entries and validates.
    /// </summary>
    public void Submit()
    {
        if (Status != ExchangeRateRevaluationStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        // Remove entries with zero gain/loss (nothing to revalue)
        var zeroEntries = Entries.Where(e => e.GainLoss == 0).ToList();
        foreach (var e in zeroEntries)
            Entries.Remove(e);

        if (!Entries.Any())
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "At least one account with exchange gain or loss is required.");
        }

        RecalculateTotals();
        Status = ExchangeRateRevaluationStatus.Submitted;
    }

    /// <summary>
    /// Cancel the revaluation.
    /// </summary>
    public void Cancel()
    {
        if (Status != ExchangeRateRevaluationStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        Status = ExchangeRateRevaluationStatus.Cancelled;
    }
}

/// <summary>
/// Per-account detail of an Exchange Rate Revaluation.
/// Shows old and new balance + calculated gain/loss per account (or per party).
/// </summary>
public class ExchangeRateRevaluationEntry : Volo.Abp.Domain.Entities.Entity<Guid>
{
    public Guid ExchangeRateRevaluationId { get; set; }
    public Guid AccountId { get; set; }

    /// <summary>Foreign currency of the account (e.g., "USD").</summary>
    public string AccountCurrency { get; set; } = null!;

    /// <summary>
    /// True when the balance is gone in one currency but not in the other. Such a row is written off
    /// instead of revalued.
    /// </summary>
    public bool ZeroBalance { get; private set; }

    /// <summary>Rate the current company-currency balance stands at.</summary>
    public decimal CurrentExchangeRate { get; private set; }

    /// <summary>Account-currency balance left after the revaluation (zero for zero-balance rows).</summary>
    public decimal NewBalanceInAccountCurrency { get; private set; }

    /// <summary>Balance in account's currency at revaluation date.</summary>
    public decimal BalanceInAccountCurrency { get; set; }

    /// <summary>Current balance in company currency (from GL at old rate).</summary>
    public decimal CurrentBalanceInCompanyCurrency { get; set; }

    /// <summary>New exchange rate used for revaluation.</summary>
    public decimal NewExchangeRate { get; set; }

    /// <summary>New balance in company currency (balance × new rate).</summary>
    public decimal NewBalanceInCompanyCurrency { get; set; }

    /// <summary>Unrealized gain (positive) or loss (negative).</summary>
    public decimal GainLoss { get; set; }

    /// <summary>Party type for party-specific revaluation (null for non-party accounts).</summary>
    public string? PartyType { get; set; }

    /// <summary>Party ID for party-specific revaluation.</summary>
    public Guid? PartyId { get; set; }

    protected ExchangeRateRevaluationEntry() { }

    public ExchangeRateRevaluationEntry(
        Guid id,
        Guid revaluationId,
        Guid accountId,
        string accountCurrency,
        decimal balanceInAccountCurrency,
        decimal currentBalanceInCompanyCurrency,
        decimal newExchangeRate,
        decimal newBalanceInCompanyCurrency,
        decimal gainLoss) : base(id)
    {
        ExchangeRateRevaluationId = revaluationId;
        AccountId = accountId;
        AccountCurrency = accountCurrency;
        BalanceInAccountCurrency = balanceInAccountCurrency;
        CurrentBalanceInCompanyCurrency = currentBalanceInCompanyCurrency;
        NewExchangeRate = newExchangeRate;
        NewBalanceInCompanyCurrency = newBalanceInCompanyCurrency;
        GainLoss = gainLoss;
        NewBalanceInAccountCurrency = balanceInAccountCurrency;
        CurrentExchangeRate = balanceInAccountCurrency != 0m
            ? Math.Round(currentBalanceInCompanyCurrency / balanceInAccountCurrency, 9)
            : 0m;
    }

    /// <summary>
    /// Values one balance, per ERPNext calculate_new_account_balance(). A balance in both currencies is
    /// restated at the new rate. A balance left in only one currency goes to zero: a company-currency rest
    /// is the gain or loss itself, an account-currency rest is valued at the rate of its last ledger entry.
    /// </summary>
    public static ExchangeRateRevaluationEntry Calculate(
        Guid revaluationId,
        Guid accountId,
        string accountCurrency,
        string? partyType,
        Guid? partyId,
        decimal balanceInAccountCurrency,
        decimal balanceInCompanyCurrency,
        decimal newExchangeRate,
        decimal lastLedgerRate)
    {
        var zeroBalance = balanceInAccountCurrency == 0m || balanceInCompanyCurrency == 0m;
        if (zeroBalance)
        {
            var gainLoss = balanceInCompanyCurrency != 0m
                ? -Math.Round(balanceInCompanyCurrency, 2, MidpointRounding.AwayFromZero)
                : -Math.Round(lastLedgerRate * balanceInAccountCurrency, 2, MidpointRounding.AwayFromZero);
            return new ExchangeRateRevaluationEntry(
                Guid.NewGuid(), revaluationId, accountId, accountCurrency,
                balanceInAccountCurrency, balanceInCompanyCurrency, 0m, 0m, gainLoss)
            {
                PartyType = partyType,
                PartyId = partyId,
                ZeroBalance = true,
                NewBalanceInAccountCurrency = 0m,
                CurrentExchangeRate = balanceInCompanyCurrency != 0m ? 0m : lastLedgerRate,
            };
        }

        var newBalance = Math.Round(balanceInAccountCurrency * newExchangeRate, 2, MidpointRounding.AwayFromZero);
        return new ExchangeRateRevaluationEntry(
            Guid.NewGuid(), revaluationId, accountId, accountCurrency,
            balanceInAccountCurrency, balanceInCompanyCurrency, newExchangeRate, newBalance,
            newBalance - Math.Round(balanceInCompanyCurrency, 2, MidpointRounding.AwayFromZero))
        {
            PartyType = partyType,
            PartyId = partyId,
        };
    }
}
