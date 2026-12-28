using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Permissions;
using MyERP.Purchasing.Entities;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Purchasing;

[Authorize(MyERPPermissions.SupplierScorecards.Default)]
public class SupplierScorecardAppService : ApplicationService, ISupplierScorecardAppService
{
    private readonly IRepository<SupplierScorecard, Guid> _repository;
    private readonly IRepository<ScorecardPeriod, Guid> _periodRepository;
    private readonly IRepository<Supplier, Guid> _supplierRepository;

    public SupplierScorecardAppService(
        IRepository<SupplierScorecard, Guid> repository,
        IRepository<ScorecardPeriod, Guid> periodRepository,
        IRepository<Supplier, Guid> supplierRepository)
    {
        _repository = repository;
        _periodRepository = periodRepository;
        _supplierRepository = supplierRepository;
    }

    public async Task<ScorecardDto> GetAsync(Guid id)
    {
        var scorecard = await _repository.GetAsync(id);
        return (await MapEnrichedManyAsync(new[] { scorecard }))[0];
    }

    public async Task<ScorecardDto> GetBySupplierId(Guid supplierId)
    {
        var query = await _repository.GetQueryableAsync();
        var scorecard = query.FirstOrDefault(x => x.SupplierId == supplierId);
        return scorecard != null ? (await MapEnrichedManyAsync(new[] { scorecard }))[0] : null!;
    }

    public async Task<PagedResultDto<ScorecardDto>> GetListAsync(PagedAndSortedResultRequestDto input)
    {
        var query = await _repository.GetQueryableAsync();
        var count = query.Count();
        var list = query.OrderByDescending(x => x.Score)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();

        return new PagedResultDto<ScorecardDto>(count, await MapEnrichedManyAsync(list));
    }

    [Authorize(MyERPPermissions.SupplierScorecards.Create)]
    public async Task<ScorecardDto> CreateAsync(CreateScorecardDto input)
    {
        if (input.Standings == null || input.Standings.Count == 0 || input.Criteria == null || input.Criteria.Count == 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);
        }

        // ERPNext: one Supplier Scorecard per Supplier
        var existingQuery = await _repository.GetQueryableAsync();
        if (existingQuery != null && existingQuery.Any(s => s.SupplierId == input.SupplierId))
        {
            throw new BusinessException(MyERPDomainErrorCodes.DuplicateRecord)
                .WithData("detail", "A Supplier Scorecard already exists for this Supplier.");
        }

        var scorecard = new SupplierScorecard(
            GuidGenerator.Create(),
            input.SupplierId,
            input.CompanyId,
            input.PeriodType,
            CurrentTenant.Id);

        scorecard.WeightingFunction = input.WeightingFunction;

        foreach (var standing in input.Standings)
        {
            scorecard.AddStanding(standing.Name, standing.MinScore, standing.MaxScore,
                standing.PreventPos, standing.PreventRfqs, standing.WarnPos, standing.WarnRfqs);
        }

        foreach (var criterion in input.Criteria)
        {
            scorecard.AddCriterion(criterion.Name, criterion.Weight, criterion.MaxScore, criterion.Formula);
        }

        scorecard.Validate();
        scorecard.UpdateScore(scorecard.Score);
        await _repository.InsertAsync(scorecard);

        // Sync enforcement flags to supplier
        await SyncEnforcementFlagsAsync(scorecard);

        await LogActivityAsync(scorecard, "Created", "Draft", "Active",
            $"Supplier scorecard created for supplier {scorecard.SupplierId.ToString()[..8]}");

        return (await MapEnrichedManyAsync(new[] { scorecard }))[0];
    }

    [Authorize(MyERPPermissions.SupplierScorecards.Edit)]
    public async Task<ScorecardDto> UpdateAsync(Guid id, CreateScorecardDto input)
    {
        if (input.Standings == null || input.Standings.Count == 0 || input.Criteria == null || input.Criteria.Count == 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);
        }

        var scorecard = await _repository.GetAsync(id);
        scorecard.PeriodType = input.PeriodType;
        scorecard.WeightingFunction = input.WeightingFunction;

        scorecard.ClearStandings();
        foreach (var standing in input.Standings)
        {
            scorecard.AddStanding(standing.Name, standing.MinScore, standing.MaxScore,
                standing.PreventPos, standing.PreventRfqs, standing.WarnPos, standing.WarnRfqs);
        }

        scorecard.ClearCriteria();
        foreach (var criterion in input.Criteria)
        {
            scorecard.AddCriterion(criterion.Name, criterion.Weight, criterion.MaxScore, criterion.Formula);
        }

        scorecard.Validate();
        scorecard.UpdateScore(scorecard.Score);
        await _repository.UpdateAsync(scorecard);

        await SyncEnforcementFlagsAsync(scorecard);
        await LogActivityAsync(scorecard, "Updated", "Active", "Active",
            $"Supplier scorecard updated for supplier {scorecard.SupplierId.ToString()[..8]}");

        return (await MapEnrichedManyAsync(new[] { scorecard }))[0];
    }

    /// <summary>
    /// Manually update the supplier's score and recalculate standing.
    /// </summary>
    [Authorize(MyERPPermissions.SupplierScorecards.Edit)]
    public async Task<ScorecardDto> UpdateScoreAsync(Guid id, decimal newScore)
    {
        var scorecard = await _repository.GetAsync(id);
        scorecard.UpdateScore(newScore);
        await _repository.UpdateAsync(scorecard);

        // Sync enforcement flags to supplier
        await SyncEnforcementFlagsAsync(scorecard);

        await LogActivityAsync(scorecard, "ScoreUpdated", "Active", "Active",
            $"Supplier scorecard score updated to {newScore:F2}");

        return (await MapEnrichedManyAsync(new[] { scorecard }))[0];
    }

    /// <summary>
    /// Submit a scorecard period evaluation.
    /// </summary>
    [Authorize(MyERPPermissions.SupplierScorecards.Edit)]
    public async Task SubmitPeriodAsync(Guid scorecardId, CreateScorecardPeriodDto input)
    {
        if (input.EndDate < input.StartDate)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidDateRange);
        }

        var scorecard = await _repository.GetAsync(scorecardId);

        // Deduplicate overlapping submitted scorecard periods (ERPNext PR #57115)
        var existingPeriods = await _periodRepository.GetQueryableAsync();
        var exists = existingPeriods.Any(p =>
            p.SupplierScorecardId == scorecardId &&
            p.IsSubmitted &&
            p.StartDate <= input.EndDate &&
            p.EndDate >= input.StartDate);

        if (exists)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DuplicateRecord)
                .WithData("reason", "A scorecard period overlapping these dates has already been submitted");
        }

        var period = new ScorecardPeriod(
            GuidGenerator.Create(),
            scorecardId,
            scorecard.SupplierId,
            input.StartDate,
            input.EndDate,
            CurrentTenant.Id);

        period.Submit(input.Score);
        await _periodRepository.InsertAsync(period);

        // Update main scorecard with latest period score
        scorecard.UpdateScore(input.Score);
        await _repository.UpdateAsync(scorecard);
        await SyncEnforcementFlagsAsync(scorecard);

        await LogActivityAsync(scorecard, "PeriodSubmitted", "Active", "Active",
            $"Scorecard period ({input.StartDate:yyyy-MM-dd} to {input.EndDate:yyyy-MM-dd}) submitted with score {input.Score:F2}");
    }

    public async Task<List<ScorecardPeriodDto>> GetPeriodsAsync(Guid scorecardId)
    {
        var query = await _periodRepository.GetQueryableAsync();
        if (query == null)
            return new List<ScorecardPeriodDto>();

        return query
            .Where(p => p.SupplierScorecardId == scorecardId)
            .OrderByDescending(p => p.EndDate)
            .ThenByDescending(p => p.CreationTime)
            .ToList()
            .Select(p => new ScorecardPeriodDto
            {
                Id = p.Id,
                SupplierScorecardId = p.SupplierScorecardId,
                SupplierId = p.SupplierId,
                StartDate = p.StartDate,
                EndDate = p.EndDate,
                TotalScore = p.TotalScore,
                IsSubmitted = p.IsSubmitted,
            })
            .ToList();
    }

    /// <summary>
    /// Sync prevent_pos/prevent_rfqs flags to the Supplier entity.
    /// </summary>
    private async Task SyncEnforcementFlagsAsync(SupplierScorecard scorecard)
    {
        var (preventPos, preventRfqs, _, _) = scorecard.GetEnforcementFlags();
        var supplier = await _supplierRepository.FindAsync(scorecard.SupplierId);
        if (supplier == null) return;

        supplier.PreventPurchaseOrders = preventPos;
        supplier.PreventRfqs = preventRfqs;
        await _supplierRepository.UpdateAsync(supplier);
    }

    [Authorize(MyERPPermissions.SupplierScorecards.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        // Per ERPNext supplier_scorecard.py on_trash(): clear Supplier standing enforcement flags on delete
        var scorecard = await _repository.FindAsync(id);
        if (scorecard != null)
        {
            var supplier = await _supplierRepository.FindAsync(scorecard.SupplierId);
            if (supplier != null && (supplier.PreventPurchaseOrders || supplier.PreventRfqs))
            {
                supplier.PreventPurchaseOrders = false;
                supplier.PreventRfqs = false;
                await _supplierRepository.UpdateAsync(supplier);
            }
        }

        await _repository.DeleteAsync(id);
    }

    private async Task<List<ScorecardDto>> MapEnrichedManyAsync(IReadOnlyList<SupplierScorecard> scorecards)
    {
        if (scorecards.Count == 0)
            return new List<ScorecardDto>();

        var supplierIds = scorecards.Select(s => s.SupplierId).Distinct().ToList();
        var supplierNames = new Dictionary<Guid, string>();
        var supplierQuery = await _supplierRepository.GetQueryableAsync();
        if (supplierQuery != null)
        {
            foreach (var sup in supplierQuery.Where(s => supplierIds.Contains(s.Id)).Select(s => new { s.Id, s.Name }).ToList())
            {
                supplierNames[sup.Id] = sup.Name;
            }
        }

        return scorecards.Select(sc =>
        {
            var dto = ObjectMapper.Map<SupplierScorecard, ScorecardDto>(sc);
            if (supplierNames.TryGetValue(sc.SupplierId, out var name))
            {
                dto.SupplierName = name;
            }
            return dto;
        }).ToList();
    }

    private async Task LogActivityAsync(SupplierScorecard scorecard, string action, string fromState, string toState, string description)
    {
        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "SupplierScorecard", scorecard.Id,
                action, scorecard.CompanyId,
                scorecard.SupplierId.ToString()[..8], fromState, toState, CurrentUser?.Id,
                description, CurrentTenant?.Id));
        }
    }
}
