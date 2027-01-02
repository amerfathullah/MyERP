using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Accounting.DomainServices;

/// <summary>
/// Moves an Exchange Rate Revaluation through its life: draft, submit, journals, reversals, cancel.
/// Shared by the screen and the scheduled revaluation.
/// </summary>
public class ExchangeRateRevaluationManager : DomainService
{
    private readonly ExchangeRateRevaluationService _service;
    private readonly IRepository<ExchangeRateRevaluation, Guid> _revaluationRepository;
    private readonly IRepository<JournalEntry, Guid> _journalRepository;
    private readonly IRepository<Company, Guid> _companyRepository;
    private readonly IRepository<FiscalYear, Guid> _fiscalYearRepository;
    private readonly IDocumentNumberGenerator _numberGenerator;
    private readonly DocumentPostingOrchestrator _postingOrchestrator;

    public ExchangeRateRevaluationManager(
        ExchangeRateRevaluationService service,
        IRepository<ExchangeRateRevaluation, Guid> revaluationRepository,
        IRepository<JournalEntry, Guid> journalRepository,
        IRepository<Company, Guid> companyRepository,
        IRepository<FiscalYear, Guid> fiscalYearRepository,
        IDocumentNumberGenerator numberGenerator,
        DocumentPostingOrchestrator postingOrchestrator)
    {
        _service = service;
        _revaluationRepository = revaluationRepository;
        _journalRepository = journalRepository;
        _companyRepository = companyRepository;
        _fiscalYearRepository = fiscalYearRepository;
        _numberGenerator = numberGenerator;
        _postingOrchestrator = postingOrchestrator;
    }

    public static string GetCompanyCurrency(Company company)
        => string.IsNullOrWhiteSpace(company.CurrencyCode) ? "MYR" : company.CurrencyCode;

    /// <summary>
    /// Builds a draft from the ledger. Balances always come from the ledger; the caller may only replace the
    /// new rate of a row. Returns null when no balance has a gain or loss.
    /// </summary>
    public async Task<ExchangeRateRevaluation?> CreateDraftAsync(
        Guid companyId, DateTime postingDate, decimal roundingLossAllowance,
        IReadOnlyCollection<RevaluationRateOverride>? rateOverrides = null)
    {
        var company = await _companyRepository.GetAsync(companyId);
        var revaluation = new ExchangeRateRevaluation(
            GuidGenerator.Create(), companyId, postingDate.Date,
            GetUnrealizedAccount(company), roundingLossAllowance, company.TenantId);

        var accounts = await _service.GetEligibleAccountsAsync(
            companyId, GetCompanyCurrency(company), postingDate, roundingLossAllowance);
        foreach (var account in accounts)
        {
            var newRate = rateOverrides?
                .FirstOrDefault(r => r.AccountId == account.AccountId && r.PartyId == account.PartyId)?
                .NewExchangeRate ?? account.NewExchangeRate;
            if (!account.ZeroBalance && newRate <= 0m)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"New exchange rate of {account.AccountName} must be greater than zero.");
            }

            revaluation.AddBalance(
                account.AccountId, account.AccountCurrency, account.PartyType, account.PartyId,
                account.BalanceInAccountCurrency, account.BalanceInCompanyCurrency, newRate, account.LastLedgerRate);
        }

        return revaluation.Entries.Count == 0
            ? null
            : await _revaluationRepository.InsertAsync(revaluation, autoSave: true);
    }

    /// <summary>
    /// Creates the draft journals a submitted revaluation still needs. A journal that was cancelled may be
    /// created again; one that exists is never duplicated.
    /// </summary>
    public async Task<List<JournalEntry>> CreateJournalsAsync(ExchangeRateRevaluation revaluation)
    {
        EnsureSubmitted(revaluation);
        await _postingOrchestrator.ValidatePostingPeriodAsync(
            revaluation.CompanyId, revaluation.PostingDate, "JournalEntry");

        var company = await _companyRepository.GetAsync(revaluation.CompanyId);
        var fiscalYearId = await GetOpenFiscalYearIdAsync(revaluation.CompanyId, revaluation.PostingDate);
        var existing = (await GetJournalsAsync(revaluation.Id)).Where(j => j.ReversalOfId == null).ToList();

        var created = new List<JournalEntry>();
        if (existing.All(j => j.VoucherType != JournalEntryVoucherType.ExchangeGainOrLoss)
            && _service.BuildZeroBalanceJournal(revaluation, fiscalYearId, company.DefaultCostCenterId) is { } zeroBalance)
        {
            created.Add(zeroBalance);
            revaluation.ZeroBalanceJournalEntryId = zeroBalance.Id;
        }
        if (existing.All(j => j.VoucherType != JournalEntryVoucherType.ExchangeRateRevaluation)
            && _service.BuildRevaluationJournal(revaluation, fiscalYearId, company.DefaultCostCenterId) is { } restated)
        {
            created.Add(restated);
            revaluation.RevaluationJournalEntryId = restated.Id;
        }

        if (created.Count == 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Journal Entries of this Exchange Rate Revaluation already exist.");
        }

        foreach (var journal in created)
        {
            journal.EntryNumber = await _numberGenerator.GenerateAsync(
                "JournalEntry", revaluation.CompanyId, revaluation.PostingDate);
            await _journalRepository.InsertAsync(journal, autoSave: true);
        }
        await _revaluationRepository.UpdateAsync(revaluation, autoSave: true);
        return created;
    }

    /// <summary>
    /// Creates draft journals that undo every posted journal of the revaluation on <paramref name="postingDate"/>.
    /// Per ERPNext make_reverse_journal(): refused while a draft reversal is waiting.
    /// </summary>
    public async Task<List<JournalEntry>> CreateReversalsAsync(ExchangeRateRevaluation revaluation, DateTime postingDate)
    {
        EnsureSubmitted(revaluation);

        var journals = await GetJournalsAsync(revaluation.Id);
        var draft = journals.FirstOrDefault(j => j.ReversalOfId != null && j.Status == DocumentStatus.Draft);
        if (draft != null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Reverse journal is already available in draft status: {draft.EntryNumber}.");
        }

        var reversedIds = journals.Where(j => j.ReversalOfId != null).Select(j => j.ReversalOfId!.Value).ToHashSet();
        var originals = journals
            .Where(j => j.ReversalOfId == null && j.Status == DocumentStatus.Posted && !reversedIds.Contains(j.Id))
            .ToList();
        if (originals.Count == 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "This Exchange Rate Revaluation has no posted Journal Entry left to reverse.");
        }

        var fiscalYearId = await GetOpenFiscalYearIdAsync(revaluation.CompanyId, postingDate);
        var reversals = new List<JournalEntry>();
        foreach (var original in originals)
        {
            var reversal = _service.BuildReversalJournal(original, fiscalYearId, postingDate);
            reversal.EntryNumber = await _numberGenerator.GenerateAsync("JournalEntry", revaluation.CompanyId, postingDate);
            reversals.Add(await _journalRepository.InsertAsync(reversal, autoSave: true));
        }
        return reversals;
    }

    /// <summary>A revaluation can only be cancelled once none of its journals is in the ledger.</summary>
    public async Task CancelAsync(ExchangeRateRevaluation revaluation)
    {
        await _postingOrchestrator.ValidatePostingPeriodAsync(
            revaluation.CompanyId, revaluation.PostingDate, "ExchangeRateRevaluation");

        var posted = (await GetJournalsAsync(revaluation.Id)).FirstOrDefault(j => j.Status == DocumentStatus.Posted);
        if (posted != null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cannot cancel because posted Journal Entry {posted.EntryNumber} exists. Cancel it first.");
        }

        revaluation.Cancel();
        await _revaluationRepository.UpdateAsync(revaluation, autoSave: true);
    }

    /// <summary>
    /// Scheduled revaluation, per ERPNext create_err_and_its_journals(): creates and submits a revaluation of
    /// today's balances with its journals, posting them when the company asks for it. Does nothing when
    /// no balance moved or the day already has a revaluation.
    /// </summary>
    public async Task<ExchangeRateRevaluation?> RunScheduledAsync(Guid companyId, DateTime postingDate)
    {
        var day = postingDate.Date;
        var nextDay = day.AddDays(1);
        if (await _revaluationRepository.AnyAsync(r => r.CompanyId == companyId
                && r.PostingDate >= day && r.PostingDate < nextDay
                && r.Status != ExchangeRateRevaluationStatus.Cancelled))
        {
            return null;
        }

        var revaluation = await CreateDraftAsync(companyId, day, roundingLossAllowance: 0m);
        if (revaluation == null)
            return null;

        revaluation.Submit();
        var journals = await CreateJournalsAsync(revaluation);

        var company = await _companyRepository.GetAsync(companyId);
        if (company.SubmitErrJournals)
        {
            foreach (var journal in journals)
            {
                journal.Post();
                await _journalRepository.UpdateAsync(journal, autoSave: true);
            }
        }
        return revaluation;
    }

    /// <summary>Journals of a revaluation and their reversals, without cancelled ones.</summary>
    public async Task<List<JournalEntry>> GetJournalsAsync(Guid revaluationId)
        => (await _journalRepository.WithDetailsAsync(j => j.Lines))
            .Where(j => j.ReferenceType == ExchangeRateRevaluationService.ReferenceType
                && j.ReferenceId == revaluationId
                && j.Status != DocumentStatus.Cancelled)
            .ToList();

    private static void EnsureSubmitted(ExchangeRateRevaluation revaluation)
    {
        if (revaluation.Status != ExchangeRateRevaluationStatus.Submitted)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Exchange Rate Revaluation must be submitted first.");
        }
    }

    private static Guid GetUnrealizedAccount(Company company)
        => company.UnrealizedExchangeGainLossAccountId
            ?? throw new BusinessException(MyERPDomainErrorCodes.DefaultAccountNotConfigured)
                .WithData("reason", $"Please set Unrealized Exchange Gain/Loss Account in Company {company.Name}.");

    private async Task<Guid> GetOpenFiscalYearIdAsync(Guid companyId, DateTime date)
    {
        var day = date.Date;
        var nextDay = day.AddDays(1);
        var fiscalYear = await _fiscalYearRepository.FirstOrDefaultAsync(f =>
            f.CompanyId == companyId && !f.IsClosed && f.StartDate < nextDay && f.EndDate >= day);
        return fiscalYear?.Id ?? throw new BusinessException(MyERPDomainErrorCodes.FiscalYearClosed)
            .WithData("postingDate", day.ToString("yyyy-MM-dd"));
    }
}

/// <summary>New exchange rate entered by the user for one account (and party).</summary>
public sealed record RevaluationRateOverride(Guid AccountId, Guid? PartyId, decimal NewExchangeRate);
