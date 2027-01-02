using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.HumanResources.Entities;
using MyERP.Permissions;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Accounting;

/// <summary>
/// Exchange Rate Revaluation: preview of foreign balances, the saved document and its journals.
/// </summary>
[Authorize(MyERPPermissions.JournalEntries.Default)]
public class ExchangeRateRevaluationAppService : ApplicationService, IExchangeRateRevaluationAppService
{
    private readonly ExchangeRateRevaluationService _service;
    private readonly ExchangeRateRevaluationManager _manager;
    private readonly IRepository<ExchangeRateRevaluation, Guid> _repository;
    private readonly IRepository<JournalEntry, Guid> _journalRepository;
    private readonly IRepository<Company, Guid> _companyRepository;
    private readonly IRepository<Account, Guid> _accountRepository;

    public ExchangeRateRevaluationAppService(
        ExchangeRateRevaluationService service,
        ExchangeRateRevaluationManager manager,
        IRepository<ExchangeRateRevaluation, Guid> repository,
        IRepository<JournalEntry, Guid> journalRepository,
        IRepository<Company, Guid> companyRepository,
        IRepository<Account, Guid> accountRepository)
    {
        _service = service;
        _manager = manager;
        _repository = repository;
        _journalRepository = journalRepository;
        _companyRepository = companyRepository;
        _accountRepository = accountRepository;
    }

    public async Task<PagedResultDto<ExchangeRateRevaluationDto>> GetListAsync(GetExchangeRateRevaluationListDto input)
    {
        var company = await _companyRepository.GetAsync(input.CompanyId);
        var query = (await _repository.GetQueryableAsync()).Where(r => r.CompanyId == input.CompanyId);
        if (input.Status.HasValue)
            query = query.Where(r => r.Status == input.Status.Value);

        var totalCount = await AsyncExecuter.CountAsync(query);
        var revaluations = await AsyncExecuter.ToListAsync(query
            .OrderByDescending(r => r.PostingDate)
            .ThenByDescending(r => r.CreationTime)
            .Skip(input.SkipCount)
            .Take(input.MaxResultCount));

        var ids = revaluations.Select(r => r.Id).ToList();
        var journals = (await AsyncExecuter.ToListAsync(
                (await _journalRepository.GetQueryableAsync())
                    .Where(j => j.ReferenceType == ExchangeRateRevaluationService.ReferenceType
                        && j.ReferenceId != null && ids.Contains(j.ReferenceId.Value)
                        && j.Status != DocumentStatus.Cancelled)))
            .ToLookup(j => j.ReferenceId!.Value);

        return new PagedResultDto<ExchangeRateRevaluationDto>(
            totalCount,
            revaluations.Select(r => Fill(new ExchangeRateRevaluationDto(), r, company, journals[r.Id].ToList())).ToList());
    }

    public async Task<ExchangeRateRevaluationDetailDto> GetAsync(Guid id)
        => await MapDetailAsync(await _repository.GetAsync(id));

    public async Task<List<RevaluationAccountDto>> GetEligibleAccountsAsync(
        Guid companyId, DateTime postingDate, decimal roundingLossAllowance)
    {
        var company = await _companyRepository.GetAsync(companyId);
        var accounts = await _service.GetEligibleAccountsAsync(
            companyId, ExchangeRateRevaluationManager.GetCompanyCurrency(company), postingDate, roundingLossAllowance);
        var partyNames = await GetPartyNamesAsync(accounts.Select(a => (a.PartyType, a.PartyId)));

        return accounts.Select(a => new RevaluationAccountDto
        {
            AccountId = a.AccountId,
            AccountName = $"{a.AccountCode} - {a.AccountName}",
            AccountCurrency = a.AccountCurrency,
            PartyType = a.PartyType,
            PartyId = a.PartyId,
            PartyName = a.PartyId.HasValue ? partyNames.GetValueOrDefault(a.PartyId.Value) : null,
            BalanceInAccountCurrency = a.BalanceInAccountCurrency,
            BalanceInCompanyCurrency = a.BalanceInCompanyCurrency,
            CurrentExchangeRate = a.CurrentExchangeRate,
            NewExchangeRate = a.NewExchangeRate,
            NewBalanceInAccountCurrency = a.NewBalanceInAccountCurrency,
            NewBalanceInCompanyCurrency = a.NewBalanceInCompanyCurrency,
            ZeroBalance = a.ZeroBalance,
            GainLoss = a.GainLoss,
        }).ToList();
    }

    [Authorize(MyERPPermissions.JournalEntries.Create)]
    public async Task<ExchangeRateRevaluationDetailDto> CreateAsync(CreateRevaluationDto input)
    {
        var revaluation = await _manager.CreateDraftAsync(
            input.CompanyId, input.PostingDate, input.RoundingLossAllowance,
            input.Rates.Select(r => new RevaluationRateOverride(r.AccountId, r.PartyId, r.NewExchangeRate)).ToList());
        if (revaluation == null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "No account balance requires exchange rate revaluation on this date.");
        }

        await TryLogRevalActivityAsync(revaluation, "Created", "Draft", revaluation.Status.ToString(),
            $"Exchange Rate Revaluation created for {revaluation.PostingDate:yyyy-MM-dd}");
        return await MapDetailAsync(revaluation);
    }

    [Authorize(MyERPPermissions.JournalEntries.Create)]
    public async Task<ExchangeRateRevaluationDetailDto> SubmitAsync(Guid id)
    {
        var revaluation = await _repository.GetAsync(id);
        revaluation.Submit();
        await _repository.UpdateAsync(revaluation, autoSave: true);
        await TryLogRevalActivityAsync(revaluation, "Submitted", "Draft", revaluation.Status.ToString(),
            $"Exchange Rate Revaluation submitted ({revaluation.Entries.Count} entries)");
        return await MapDetailAsync(revaluation);
    }

    [Authorize(MyERPPermissions.JournalEntries.Post)]
    public async Task<ExchangeRateRevaluationDetailDto> CancelAsync(Guid id)
    {
        var revaluation = await _repository.GetAsync(id);
        var previousStatus = revaluation.Status.ToString();
        await _manager.CancelAsync(revaluation);
        await TryLogRevalActivityAsync(revaluation, "Cancelled", previousStatus, revaluation.Status.ToString(),
            "Exchange Rate Revaluation cancelled");
        return await MapDetailAsync(revaluation);
    }

    [Authorize(MyERPPermissions.JournalEntries.Create)]
    public async Task DeleteAsync(Guid id)
    {
        var revaluation = await _repository.GetAsync(id);
        if (revaluation.Status != ExchangeRateRevaluationStatus.Draft)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Only a draft Exchange Rate Revaluation can be deleted.");
        }
        await _repository.DeleteAsync(revaluation);
    }

    [Authorize(MyERPPermissions.JournalEntries.Create)]
    public async Task<ExchangeRateRevaluationDetailDto> CreateJournalsAsync(Guid id)
    {
        var revaluation = await _repository.GetAsync(id);
        await _manager.CreateJournalsAsync(revaluation);
        await TryLogRevalActivityAsync(revaluation, "JournalsCreated", revaluation.Status.ToString(), revaluation.Status.ToString(),
            "Revaluation journal entries created");
        return await MapDetailAsync(revaluation);
    }

    [Authorize(MyERPPermissions.JournalEntries.Create)]
    public async Task<ExchangeRateRevaluationDetailDto> CreateReversalsAsync(Guid id)
    {
        var revaluation = await _repository.GetAsync(id);
        await _manager.CreateReversalsAsync(revaluation, MalaysiaTime.Today);
        await TryLogRevalActivityAsync(revaluation, "ReversalsCreated", revaluation.Status.ToString(), revaluation.Status.ToString(),
            "Revaluation reversal journal entries created");
        return await MapDetailAsync(revaluation);
    }

    private async Task TryLogRevalActivityAsync(
        ExchangeRateRevaluation revaluation,
        string action,
        string fromStatus,
        string toStatus,
        string description)
    {
        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo == null) return;

        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "ExchangeRateRevaluation", revaluation.Id,
            action, revaluation.CompanyId,
            $"ERR-{revaluation.PostingDate:yyyyMMdd}", fromStatus, toStatus, CurrentUser.Id,
            description, CurrentTenant.Id));
    }

    private async Task<ExchangeRateRevaluationDetailDto> MapDetailAsync(ExchangeRateRevaluation revaluation)
    {
        var company = await _companyRepository.GetAsync(revaluation.CompanyId);
        var journals = await _manager.GetJournalsAsync(revaluation.Id);
        var dto = Fill(new ExchangeRateRevaluationDetailDto(), revaluation, company, journals);

        var accountIds = revaluation.Entries.Select(e => e.AccountId)
            .Append(revaluation.ExchangeGainLossAccountId).Distinct().ToList();
        var accountNames = (await _accountRepository.GetListAsync(a => accountIds.Contains(a.Id)))
            .ToDictionary(a => a.Id, a => $"{a.AccountCode} - {a.AccountName}");
        var partyNames = await GetPartyNamesAsync(revaluation.Entries.Select(e => (e.PartyType, e.PartyId)));

        dto.UnrealizedAccountId = revaluation.ExchangeGainLossAccountId;
        dto.UnrealizedAccountName = accountNames.GetValueOrDefault(revaluation.ExchangeGainLossAccountId);
        dto.Accounts = revaluation.Entries
            .Select(e => new RevaluationAccountDto
            {
                AccountId = e.AccountId,
                AccountName = accountNames.GetValueOrDefault(e.AccountId),
                AccountCurrency = e.AccountCurrency,
                PartyType = e.PartyType,
                PartyId = e.PartyId,
                PartyName = e.PartyId.HasValue ? partyNames.GetValueOrDefault(e.PartyId.Value) : null,
                BalanceInAccountCurrency = e.BalanceInAccountCurrency,
                BalanceInCompanyCurrency = e.CurrentBalanceInCompanyCurrency,
                CurrentExchangeRate = e.CurrentExchangeRate,
                NewExchangeRate = e.NewExchangeRate,
                NewBalanceInAccountCurrency = e.NewBalanceInAccountCurrency,
                NewBalanceInCompanyCurrency = e.NewBalanceInCompanyCurrency,
                ZeroBalance = e.ZeroBalance,
                GainLoss = e.GainLoss,
            })
            .OrderBy(a => a.AccountName).ThenBy(a => a.PartyName)
            .ToList();
        dto.Journals = journals
            .OrderBy(j => j.ReversalOfId.HasValue).ThenBy(j => j.PostingDate).ThenBy(j => j.EntryNumber)
            .Select(j => new RevaluationJournalDto
            {
                Id = j.Id,
                EntryNumber = j.EntryNumber,
                PostingDate = j.PostingDate,
                Status = j.Status,
                VoucherType = j.VoucherType,
                TotalDebit = j.TotalDebit,
                IsReversal = j.ReversalOfId.HasValue,
            })
            .ToList();
        return dto;
    }

    private static TDto Fill<TDto>(
        TDto dto, ExchangeRateRevaluation revaluation, Company company, List<JournalEntry> journals)
        where TDto : ExchangeRateRevaluationDto
    {
        bool HasJournal(JournalEntryVoucherType type, bool postedOnly) => journals.Any(j =>
            j.ReversalOfId == null && j.VoucherType == type && (!postedOnly || j.Status == DocumentStatus.Posted));
        bool HasEveryJournal(bool postedOnly) =>
            revaluation.Status == ExchangeRateRevaluationStatus.Submitted
            && (!revaluation.NeedsZeroBalanceJournal || HasJournal(JournalEntryVoucherType.ExchangeGainOrLoss, postedOnly))
            && (!revaluation.NeedsRevaluationJournal || HasJournal(JournalEntryVoucherType.ExchangeRateRevaluation, postedOnly));

        dto.Id = revaluation.Id;
        dto.CompanyId = revaluation.CompanyId;
        dto.CompanyCurrency = ExchangeRateRevaluationManager.GetCompanyCurrency(company);
        dto.PostingDate = revaluation.PostingDate;
        dto.RoundingLossAllowance = revaluation.RoundingLossAllowance;
        dto.GainLossBooked = revaluation.GainLossBooked;
        dto.GainLossUnbooked = revaluation.GainLossUnbooked;
        dto.TotalGainLoss = revaluation.TotalGainLoss;
        dto.Status = revaluation.Status;
        dto.EntryCount = revaluation.Entries.Count;
        dto.JournalsCreated = HasEveryJournal(postedOnly: false);
        dto.JournalsPosted = HasEveryJournal(postedOnly: true);
        dto.ReversalsPosted = journals.Any(j => j.ReversalOfId != null && j.Status == DocumentStatus.Posted);
        return dto;
    }

    private async Task<Dictionary<Guid, string>> GetPartyNamesAsync(IEnumerable<(string? Type, Guid? Id)> parties)
    {
        var byType = parties
            .Where(p => p.Id.HasValue && !string.IsNullOrEmpty(p.Type))
            .GroupBy(p => p.Type!, p => p.Id!.Value, StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<Guid, string>();
        foreach (var group in byType)
        {
            var ids = group.Distinct().ToList();
            switch (group.Key.ToLowerInvariant())
            {
                case "customer":
                    foreach (var c in await LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>()
                                 .GetListAsync(c => ids.Contains(c.Id)))
                        names[c.Id] = c.Name;
                    break;
                case "supplier":
                    foreach (var s in await LazyServiceProvider.LazyGetRequiredService<IRepository<Supplier, Guid>>()
                                 .GetListAsync(s => ids.Contains(s.Id)))
                        names[s.Id] = s.Name;
                    break;
                case "employee":
                    foreach (var e in await LazyServiceProvider.LazyGetRequiredService<IRepository<Employee, Guid>>()
                                 .GetListAsync(e => ids.Contains(e.Id)))
                        names[e.Id] = e.FullName;
                    break;
            }
        }
        return names;
    }
}
