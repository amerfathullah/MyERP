using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Permissions;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Accounting;

/// <summary>
/// AppService for Exchange Rate Revaluation — period-end foreign currency revaluation.
/// Delegates to ExchangeRateRevaluationService for account resolution and JE generation.
/// Per DO-NOT: only Balance Sheet accounts qualify, not P&L.
/// </summary>
[Authorize(MyERPPermissions.JournalEntries.Default)]
public class ExchangeRateRevaluationAppService : ApplicationService, IExchangeRateRevaluationAppService
{
    private readonly ExchangeRateRevaluationService _service;
    private readonly IRepository<JournalEntry, Guid> _journalEntryRepository;

    public ExchangeRateRevaluationAppService(
        ExchangeRateRevaluationService service,
        IRepository<JournalEntry, Guid> journalEntryRepository)
    {
        _service = service;
        _journalEntryRepository = journalEntryRepository;
    }

    /// <summary>
    /// List past exchange rate revaluation journal entries for a company.
    /// </summary>
    public async Task<PagedResultDto<ExchangeRateRevaluationDto>> GetListAsync(Guid companyId, int maxResultCount = 20)
    {
        var company = await ResolveCompanyAsync(companyId);
        var fxAccountIds = new HashSet<Guid>();
        if (company?.ExchangeGainLossAccountId is Guid g1) fxAccountIds.Add(g1);
        if (company?.ExchangeGainAccountId is Guid g2) fxAccountIds.Add(g2);
        if (company?.ExchangeLossAccountId is Guid g3) fxAccountIds.Add(g3);

        var query = await _journalEntryRepository.WithDetailsAsync(j => j.Lines);
        var entries = query
            .Where(j => j.CompanyId == companyId && j.ReferenceType == "ExchangeRateRevaluation")
            .OrderByDescending(j => j.PostingDate)
            .Take(maxResultCount)
            .ToList();

        var items = entries.Select(j =>
        {
            decimal totalGainLoss;
            if (fxAccountIds.Count > 0 && j.Lines.Any(l => fxAccountIds.Contains(l.AccountId)))
            {
                // Credit on FX Gain/Loss account = unrealized gain (+); Debit = unrealized loss (-)
                totalGainLoss = j.Lines
                    .Where(l => fxAccountIds.Contains(l.AccountId))
                    .Sum(l => l.IsDebit ? -l.Amount : l.Amount);
            }
            else
            {
                totalGainLoss = j.Lines.Where(l => l.IsDebit).Sum(l => l.Amount);
            }

            return new ExchangeRateRevaluationDto
            {
                Id = j.Id,
                CompanyId = j.CompanyId,
                PostingDate = j.PostingDate,
                TotalGainLoss = totalGainLoss,
                EntryCount = j.Lines.Count,
            };
        }).ToList();

        return new PagedResultDto<ExchangeRateRevaluationDto>(items.Count, items);
    }

    /// <summary>
    /// Get all foreign-currency Balance Sheet accounts eligible for revaluation.
    /// </summary>
    public async Task<List<EligibleAccountDto>> GetEligibleAccountsAsync(
        Guid companyId, string companyCurrency, DateTime postingDate)
    {
        var accounts = await _service.GetEligibleAccountsAsync(companyId, companyCurrency, postingDate);
        return accounts.Select(a => new EligibleAccountDto
        {
            AccountId = a.AccountId,
            AccountName = a.AccountName,
            AccountCurrency = a.AccountCurrency,
            BalanceInAccountCurrency = a.BalanceInAccountCurrency,
            CurrentExchangeRate = a.CurrentExchangeRate,
            BalanceInCompanyCurrency = a.BalanceInCompanyCurrency,
            GainLoss = a.GainLoss,
        }).ToList();
    }

    /// <summary>
    /// Create a revaluation JE and its reversal for the given posting date.
    /// Per ERPNext: creates TWO separate JEs (zero-balance + revaluation).
    /// </summary>
    [Authorize(MyERPPermissions.JournalEntries.Create)]
    public async Task<ExchangeRateRevaluationDto> CreateRevaluationAsync(CreateRevaluationDto input)
    {
        var company = await ResolveCompanyAsync(input.CompanyId);
        var companyCurrency = string.IsNullOrWhiteSpace(company?.CurrencyCode) ? "MYR" : company.CurrencyCode;
        var accounts = await _service.GetEligibleAccountsAsync(
            input.CompanyId, companyCurrency, input.PostingDate);
        var nonZeroAccounts = accounts.Where(a => a.GainLoss != 0m).ToList();
        var totalGainLoss = nonZeroAccounts.Sum(a => a.GainLoss);

        if (nonZeroAccounts.Count == 0)
        {
            return new ExchangeRateRevaluationDto
            {
                CompanyId = input.CompanyId,
                PostingDate = input.PostingDate,
                TotalGainLoss = 0m,
                EntryCount = 0,
            };
        }

        var fxAccountId = company?.ExchangeGainLossAccountId
            ?? company?.ExchangeGainAccountId
            ?? company?.ExchangeLossAccountId;
        if (!fxAccountId.HasValue)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Company must have an Exchange Gain/Loss account configured to create a revaluation journal entry.");
        }

        var fyRepo = LazyServiceProvider?.LazyGetService<IRepository<FiscalYear, Guid>>();
        var postingDay = input.PostingDate.Date;
        var fiscalYear = fyRepo != null
            ? (await fyRepo.GetQueryableAsync())
                .Where(f => f.CompanyId == input.CompanyId && !f.IsClosed)
                .ToList()
                .FirstOrDefault(f => f.StartDate.Date <= postingDay && f.EndDate.Date >= postingDay)
            : null;
        if (fiscalYear == null)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.FiscalYearClosed)
                .WithData("postingDate", input.PostingDate.ToString("yyyy-MM-dd"));
        }

        var err = new ExchangeRateRevaluation(
            GuidGenerator.Create(),
            input.CompanyId,
            input.PostingDate,
            fxAccountId.Value,
            input.RoundingLossAllowance,
            CurrentTenant.Id);

        foreach (var acct in nonZeroAccounts)
        {
            err.AddEntry(
                acct.AccountId,
                acct.AccountCurrency,
                acct.BalanceInAccountCurrency,
                acct.BalanceInCompanyCurrency,
                acct.CurrentExchangeRate);
        }

        err.Submit();
        var je = await _service.CreateRevaluationJournalEntryAsync(err, fiscalYear.Id);
        je.ReferenceType = "ExchangeRateRevaluation";
        je.ReferenceId = err.Id;
        je.Narration = $"Exchange rate revaluation as of {input.PostingDate:yyyy-MM-dd}";

        var numberGenerator = LazyServiceProvider?.LazyGetService<Core.DomainServices.IDocumentNumberGenerator>();
        if (numberGenerator != null)
        {
            try
            {
                je.EntryNumber = await numberGenerator.GenerateAsync("JE", input.CompanyId, input.PostingDate);
            }
            catch
            {
                je.EntryNumber = $"ERR-{input.PostingDate:yyyyMMdd}-{je.Id.ToString("N")[..6].ToUpperInvariant()}";
            }
        }

        if (company?.SubmitErrJournals == true)
        {
            je.Post();
        }

        await _journalEntryRepository.InsertAsync(je, autoSave: true);

        return new ExchangeRateRevaluationDto
        {
            Id = je.Id,
            CompanyId = input.CompanyId,
            PostingDate = input.PostingDate,
            TotalGainLoss = totalGainLoss,
            EntryCount = nonZeroAccounts.Count,
        };
    }

    private async Task<Core.Entities.Company?> ResolveCompanyAsync(Guid companyId)
    {
        if (companyId == Guid.Empty || LazyServiceProvider == null)
            return null;

        var companyRepo = LazyServiceProvider.LazyGetService<IRepository<Core.Entities.Company, Guid>>();
        if (companyRepo == null)
            return null;

        return await companyRepo.FindAsync(companyId)
            ?? (await companyRepo.GetQueryableAsync())?.FirstOrDefault(c => c.Id == companyId);
    }

    /// <summary>
    /// Create a Draft reversal JE for an existing revaluation JE.
    /// Per upstream PR #57476: reversal must be Draft (not auto-submitted) + duplicate detection.
    /// </summary>
    [Authorize(MyERPPermissions.JournalEntries.Create)]
    public async Task<Guid> CreateReversalAsync(Guid revaluationJournalEntryId)
    {
        var originalJe = await _journalEntryRepository.GetAsync(revaluationJournalEntryId, includeDetails: true);

        // Duplicate draft reversal detection: block if a Draft reversal already exists
        var query = await _journalEntryRepository.GetQueryableAsync();
        var existingDraftReversal = query.Any(j =>
            j.ReversalOfId == revaluationJournalEntryId
            && j.Status == DocumentStatus.Draft);

        if (existingDraftReversal)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DuplicateReversalDraft)
                .WithData("journalEntryId", revaluationJournalEntryId);
        }

        // Create reversal JE as Draft (not submitted)
        var reversalJe = await _service.CreateReversalJournalEntryAsync(originalJe, originalJe.FiscalYearId);
        await _journalEntryRepository.InsertAsync(reversalJe);

        return reversalJe.Id;
    }
}
