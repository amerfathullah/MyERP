using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Permissions;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Accounting;

/// <summary>
/// AppService for Exchange Rate Revaluation — period-end foreign currency revaluation.
/// Delegates to ExchangeRateRevaluationService for account resolution and JE generation.
/// Per DO-NOT: only Balance Sheet accounts qualify, not P&amp;L.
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
    /// List past exchange rate revaluation journal entries for a company (excluding reversal JEs,
    /// which are linked on each revaluation row via ReversalJournalEntryId / ReversalStatus).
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
            .Where(j => j.CompanyId == companyId
                && j.ReferenceType == "ExchangeRateRevaluation"
                && !j.ReversalOfId.HasValue)
            .OrderByDescending(j => j.PostingDate)
            .ThenByDescending(j => j.CreationTime)
            .Take(maxResultCount)
            .ToList();

        var entryIds = entries.Select(j => j.Id).ToHashSet();
        var reversalsByOriginal = new Dictionary<Guid, JournalEntry>();
        if (entryIds.Count > 0)
        {
            var jeQuery = await _journalEntryRepository.GetQueryableAsync();
            var reversals = jeQuery
                .Where(j => j.CompanyId == companyId
                    && j.ReversalOfId.HasValue
                    && entryIds.Contains(j.ReversalOfId.Value)
                    && j.Status != DocumentStatus.Cancelled)
                .OrderByDescending(j => j.CreationTime)
                .ToList();

            foreach (var rev in reversals)
            {
                if (rev.ReversalOfId.HasValue && !reversalsByOriginal.ContainsKey(rev.ReversalOfId.Value))
                {
                    reversalsByOriginal[rev.ReversalOfId.Value] = rev;
                }
            }
        }

        var items = entries.Select(j =>
        {
            var totalGainLoss = ComputeSignedGainLoss(j, fxAccountIds);
            reversalsByOriginal.TryGetValue(j.Id, out var reversal);

            return new ExchangeRateRevaluationDto
            {
                Id = j.Id,
                CompanyId = j.CompanyId,
                EntryNumber = j.EntryNumber,
                PostingDate = j.PostingDate,
                Status = j.Status,
                VoucherType = j.VoucherType,
                TotalGainLoss = totalGainLoss,
                EntryCount = j.Lines.Count,
                ReversalJournalEntryId = reversal?.Id,
                ReversalEntryNumber = reversal?.EntryNumber,
                ReversalStatus = reversal?.Status,
            };
        }).ToList();

        return new PagedResultDto<ExchangeRateRevaluationDto>(items.Count, items);
    }

    /// <summary>
    /// Get all foreign-currency Balance Sheet accounts (and party sub-balances) eligible for revaluation.
    /// Resolves company currency automatically when <paramref name="companyCurrency"/> is blank.
    /// </summary>
    public async Task<List<EligibleAccountDto>> GetEligibleAccountsAsync(
        Guid companyId,
        string? companyCurrency,
        DateTime postingDate,
        decimal roundingLossAllowance = 0m)
    {
        var resolvedCurrency = companyCurrency;
        if (string.IsNullOrWhiteSpace(resolvedCurrency))
        {
            var company = await ResolveCompanyAsync(companyId);
            resolvedCurrency = string.IsNullOrWhiteSpace(company?.CurrencyCode) ? "MYR" : company.CurrencyCode;
        }

        var accounts = await _service.GetEligibleAccountsAsync(
            companyId, resolvedCurrency, postingDate, roundingLossAllowance);

        var partyNames = await ResolvePartyNamesAsync(accounts);

        return accounts.Select(a =>
        {
            string? partyName = null;
            if (a.PartyId.HasValue && !string.IsNullOrWhiteSpace(a.PartyType))
            {
                partyNames.TryGetValue((a.PartyType!.ToUpperInvariant(), a.PartyId.Value), out partyName);
            }

            return new EligibleAccountDto
            {
                AccountId = a.AccountId,
                AccountCode = a.AccountCode,
                AccountName = a.AccountName,
                AccountCurrency = a.AccountCurrency,
                PartyType = a.PartyType,
                PartyId = a.PartyId,
                PartyName = partyName,
                BalanceInAccountCurrency = a.BalanceInAccountCurrency,
                CurrentExchangeRate = a.CurrentExchangeRate,
                NewExchangeRate = a.NewExchangeRate,
                BalanceInCompanyCurrency = a.BalanceInCompanyCurrency,
                NewBalanceInCompanyCurrency = a.NewBalanceInCompanyCurrency,
                GainLoss = a.GainLoss,
                ZeroBalance = a.ZeroBalance,
            };
        }).ToList();
    }

    /// <summary>
    /// Create revaluation Journal Entry (and separate zero-balance Journal Entry when applicable)
    /// for the given posting date, honoring <see cref="Core.Entities.Company.SubmitErrJournals"/>.
    /// </summary>
    [Authorize(MyERPPermissions.JournalEntries.Create)]
    public async Task<ExchangeRateRevaluationDto> CreateRevaluationAsync(CreateRevaluationDto input)
    {
        if (input.RoundingLossAllowance < 0m || input.RoundingLossAllowance >= 1m)
        {
            throw new BusinessException("MyERP:02017")
                .WithData("value", input.RoundingLossAllowance);
        }

        var company = await ResolveCompanyAsync(input.CompanyId);
        var companyCurrency = string.IsNullOrWhiteSpace(company?.CurrencyCode) ? "MYR" : company.CurrencyCode;

        var accounts = await _service.GetEligibleAccountsAsync(
            input.CompanyId, companyCurrency, input.PostingDate, input.RoundingLossAllowance);

        ApplyRateOverrides(accounts, input.RateOverrides);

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

        var postingOrchestrator = LazyServiceProvider?.LazyGetService<DocumentPostingOrchestrator>();
        if (postingOrchestrator != null)
        {
            await postingOrchestrator.ValidatePostingPeriodAsync(
                input.CompanyId, input.PostingDate, "ExchangeRateRevaluation");
        }

        var fxAccountId = company?.ExchangeGainLossAccountId
            ?? company?.ExchangeGainAccountId
            ?? company?.ExchangeLossAccountId;
        if (!fxAccountId.HasValue)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Company must have an Exchange Gain/Loss account configured to create a revaluation journal entry.");
        }

        var fiscalYear = await ResolveOpenFiscalYearAsync(input.CompanyId, input.PostingDate);
        if (fiscalYear == null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.FiscalYearClosed)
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
            if (acct.ZeroBalance)
            {
                err.AddZeroBalanceEntry(
                    acct.AccountId,
                    acct.AccountCurrency,
                    acct.BalanceInAccountCurrency,
                    acct.BalanceInCompanyCurrency,
                    acct.GainLoss,
                    acct.PartyType,
                    acct.PartyId);
            }
            else if (!string.IsNullOrWhiteSpace(acct.PartyType) && acct.PartyId.HasValue)
            {
                err.AddPartyEntry(
                    acct.AccountId,
                    acct.AccountCurrency,
                    acct.PartyType!,
                    acct.PartyId.Value,
                    acct.BalanceInAccountCurrency,
                    acct.BalanceInCompanyCurrency,
                    acct.NewExchangeRate);
            }
            else
            {
                err.AddEntry(
                    acct.AccountId,
                    acct.AccountCurrency,
                    acct.BalanceInAccountCurrency,
                    acct.BalanceInCompanyCurrency,
                    acct.NewExchangeRate);
            }
        }

        err.Submit();

        var autoSubmit = company?.SubmitErrJournals == true;
        var defaultCostCenterId = company?.DefaultCostCenterId;

        JournalEntry? zeroBalanceJe = null;
        if (err.Entries.Any(e => e.IsZeroBalance))
        {
            zeroBalanceJe = await _service.CreateZeroBalanceJournalEntryAsync(
                err, fiscalYear.Id, companyCurrency, defaultCostCenterId);
            if (zeroBalanceJe != null)
            {
                zeroBalanceJe.EntryNumber = await GenerateEntryNumberAsync(
                    input.CompanyId, input.PostingDate, zeroBalanceJe.Id, "ERRZ");
                if (autoSubmit)
                {
                    zeroBalanceJe.Post();
                }

                await _journalEntryRepository.InsertAsync(zeroBalanceJe, autoSave: true);
                err.ZeroBalanceJournalEntryId = zeroBalanceJe.Id;
            }
        }

        JournalEntry? revalJe = null;
        if (err.Entries.Any(e => !e.IsZeroBalance))
        {
            revalJe = await _service.CreateRevaluationJournalEntryAsync(
                err, fiscalYear.Id, companyCurrency, defaultCostCenterId);
            revalJe.EntryNumber = await GenerateEntryNumberAsync(
                input.CompanyId, input.PostingDate, revalJe.Id, "ERR");
            if (autoSubmit)
            {
                revalJe.Post();
            }

            await _journalEntryRepository.InsertAsync(revalJe, autoSave: true);
            err.RevaluationJournalEntryId = revalJe.Id;
        }

        var errRepo = LazyServiceProvider?.LazyGetService<IRepository<ExchangeRateRevaluation, Guid>>();
        if (errRepo != null)
        {
            await errRepo.InsertAsync(err, autoSave: true);
        }

        var primaryJe = revalJe ?? zeroBalanceJe!;

        return new ExchangeRateRevaluationDto
        {
            Id = primaryJe.Id,
            CompanyId = input.CompanyId,
            EntryNumber = primaryJe.EntryNumber,
            PostingDate = input.PostingDate,
            Status = primaryJe.Status,
            VoucherType = primaryJe.VoucherType,
            TotalGainLoss = totalGainLoss,
            EntryCount = nonZeroAccounts.Count,
            ZeroBalanceJournalEntryId = zeroBalanceJe?.Id,
            ZeroBalanceEntryNumber = zeroBalanceJe?.EntryNumber,
        };
    }

    /// <summary>
    /// Create a Draft reversal JE for an existing posted revaluation JE.
    /// Per upstream PR #57476: reversal must be Draft (not auto-submitted) with duplicate detection.
    /// </summary>
    [Authorize(MyERPPermissions.JournalEntries.Create)]
    public async Task<Guid> CreateReversalAsync(Guid revaluationJournalEntryId)
    {
        var originalJe = await _journalEntryRepository.GetAsync(revaluationJournalEntryId, includeDetails: true);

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

        var query = await _journalEntryRepository.GetQueryableAsync();
        var existingReversals = query
            .Where(j => j.ReversalOfId == revaluationJournalEntryId && j.Status != DocumentStatus.Cancelled)
            .Select(j => new { j.Id, j.Status })
            .ToList();

        if (existingReversals.Any(j => j.Status == DocumentStatus.Draft))
        {
            throw new BusinessException(MyERPDomainErrorCodes.DuplicateReversalDraft)
                .WithData("journalEntryId", revaluationJournalEntryId);
        }

        if (existingReversals.Any(j => j.Status == DocumentStatus.Posted))
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "A reversal journal entry has already been posted for this revaluation.");
        }

        var reversalDate = DateTime.UtcNow.Date;
        var openFy = await ResolveOpenFiscalYearAsync(originalJe.CompanyId, reversalDate);
        var reversalFyId = openFy?.Id ?? originalJe.FiscalYearId;

        var reversalJe = await _service.CreateReversalJournalEntryAsync(
            originalJe,
            reversalFyId,
            CurrentTenant.Id,
            reversalDate);
        reversalJe.EntryNumber = await GenerateEntryNumberAsync(
            originalJe.CompanyId, reversalDate, reversalJe.Id, "ERRR");

        await _journalEntryRepository.InsertAsync(reversalJe, autoSave: true);

        return reversalJe.Id;
    }

    private static void ApplyRateOverrides(
        List<EligibleAccountForRevaluation> accounts,
        List<RevaluationRateOverrideDto>? rateOverrides)
    {
        if (rateOverrides == null || rateOverrides.Count == 0)
            return;

        foreach (var ov in rateOverrides)
        {
            if (ov.NewExchangeRate <= 0m)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Override exchange rate must be greater than zero.");
            }

            var normPartyType = string.IsNullOrWhiteSpace(ov.PartyType) ? null : ov.PartyType.Trim();
            var match = accounts.FirstOrDefault(a =>
                !a.ZeroBalance
                && a.AccountId == ov.AccountId
                && string.Equals(a.PartyType, normPartyType, StringComparison.OrdinalIgnoreCase)
                && a.PartyId == ov.PartyId);

            if (match == null)
                continue;

            match.NewExchangeRate = ov.NewExchangeRate;
            match.NewBalanceInCompanyCurrency = Math.Round(
                match.BalanceInAccountCurrency * ov.NewExchangeRate,
                2,
                MidpointRounding.AwayFromZero);
            match.GainLoss = match.NewBalanceInCompanyCurrency - match.BalanceInCompanyCurrency;
        }
    }

    private static decimal ComputeSignedGainLoss(JournalEntry je, HashSet<Guid> fxAccountIds)
    {
        if (fxAccountIds.Count > 0 && je.Lines.Any(l => fxAccountIds.Contains(l.AccountId)))
        {
            // Credit on FX Gain/Loss account = unrealized gain (+); Debit = unrealized loss (-)
            return je.Lines
                .Where(l => fxAccountIds.Contains(l.AccountId))
                .Sum(l => l.IsDebit ? -l.Amount : l.Amount);
        }

        return je.Lines.Where(l => l.IsDebit).Sum(l => l.Amount);
    }

    private async Task<string> GenerateEntryNumberAsync(
        Guid companyId, DateTime postingDate, Guid jeId, string fallbackPrefix)
    {
        var numberGenerator = LazyServiceProvider?.LazyGetService<Core.DomainServices.IDocumentNumberGenerator>();
        if (numberGenerator != null)
        {
            try
            {
                return await numberGenerator.GenerateAsync("JE", companyId, postingDate);
            }
            catch
            {
                // Fallback when naming series is not seeded (e.g., unit tests)
            }
        }

        return $"{fallbackPrefix}-{postingDate:yyyyMMdd}-{jeId.ToString("N")[..6].ToUpperInvariant()}";
    }

    private async Task<FiscalYear?> ResolveOpenFiscalYearAsync(Guid companyId, DateTime postingDate)
    {
        var fyRepo = LazyServiceProvider?.LazyGetService<IRepository<FiscalYear, Guid>>();
        if (fyRepo == null)
            return null;

        var postingDay = postingDate.Date;
        var fyQuery = await fyRepo.GetQueryableAsync();
        return fyQuery
            .Where(f => f.CompanyId == companyId && !f.IsClosed)
            .ToList()
            .FirstOrDefault(f => f.StartDate.Date <= postingDay && f.EndDate.Date >= postingDay);
    }

    private async Task<Dictionary<(string PartyType, Guid PartyId), string>> ResolvePartyNamesAsync(
        List<EligibleAccountForRevaluation> accounts)
    {
        var result = new Dictionary<(string, Guid), string>();
        if (LazyServiceProvider == null || !accounts.Any(a => a.PartyId.HasValue))
            return result;

        var customerIds = accounts
            .Where(a => a.PartyId.HasValue && string.Equals(a.PartyType, "Customer", StringComparison.OrdinalIgnoreCase))
            .Select(a => a.PartyId!.Value)
            .Distinct()
            .ToList();

        if (customerIds.Count > 0)
        {
            var customerRepo = LazyServiceProvider.LazyGetService<IRepository<Customer, Guid>>();
            if (customerRepo != null)
            {
                var customers = (await customerRepo.GetQueryableAsync())
                    .Where(c => customerIds.Contains(c.Id))
                    .Select(c => new { c.Id, c.Name })
                    .ToList();
                foreach (var c in customers)
                {
                    result[("CUSTOMER", c.Id)] = c.Name;
                }
            }
        }

        var supplierIds = accounts
            .Where(a => a.PartyId.HasValue && string.Equals(a.PartyType, "Supplier", StringComparison.OrdinalIgnoreCase))
            .Select(a => a.PartyId!.Value)
            .Distinct()
            .ToList();

        if (supplierIds.Count > 0)
        {
            var supplierRepo = LazyServiceProvider.LazyGetService<IRepository<Supplier, Guid>>();
            if (supplierRepo != null)
            {
                var suppliers = (await supplierRepo.GetQueryableAsync())
                    .Where(s => supplierIds.Contains(s.Id))
                    .Select(s => new { s.Id, s.Name })
                    .ToList();
                foreach (var s in suppliers)
                {
                    result[("SUPPLIER", s.Id)] = s.Name;
                }
            }
        }

        return result;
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
}
