using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Permissions;
using MyERP.Shared;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Accounting;

[Authorize(MyERPPermissions.Accounts.Default)]
public class PeriodClosingVoucherAppService : ApplicationService, IPeriodClosingVoucherAppService
{
    private readonly IRepository<PeriodClosingVoucher, Guid> _repository;
    private readonly AccountClosingBalanceService _closingBalanceService;
    private readonly DocumentPostingOrchestrator _postingOrchestrator;

    public PeriodClosingVoucherAppService(
        IRepository<PeriodClosingVoucher, Guid> repository,
        AccountClosingBalanceService closingBalanceService,
        DocumentPostingOrchestrator postingOrchestrator)
    {
        _repository = repository;
        _closingBalanceService = closingBalanceService;
        _postingOrchestrator = postingOrchestrator;
    }

    public async Task<PagedResultDto<PeriodClosingVoucherDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        var query = (await _repository.WithDetailsAsync()).AsQueryable();

        if (input.CompanyId.HasValue)
            query = query.Where(x => x.CompanyId == input.CompanyId.Value);

        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var filter = input.Filter;
            query = query.Where(x => x.VoucherNumber != null && x.VoucherNumber.Contains(filter));
        }

        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<DocumentStatus>(input.Status, true, out var status))
            query = query.Where(x => x.Status == status);

        if (input.FromDate.HasValue)
            query = query.Where(x => x.PostingDate >= input.FromDate.Value.Date);

        if (input.ToDate.HasValue)
            query = query.Where(x => x.PostingDate < input.ToDate.Value.Date.AddDays(1));

        var totalCount = query.Count();
        var items = query.OrderByDescending(p => p.PostingDate)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();
        var dtos = items.Select(ObjectMapper.Map<PeriodClosingVoucher, PeriodClosingVoucherDto>).ToList();
        await PopulateClosingAccountNamesAsync(dtos);
        return new PagedResultDto<PeriodClosingVoucherDto>(totalCount, dtos);
    }

    public async Task<PeriodClosingVoucherDto> GetAsync(Guid id)
    {
        var pcv = (await _repository.WithDetailsAsync()).First(p => p.Id == id);
        var dto = ObjectMapper.Map<PeriodClosingVoucher, PeriodClosingVoucherDto>(pcv);
        await PopulateClosingAccountNamesAsync([dto]);
        return dto;
    }

    /// <summary>
    /// Gets the GL entries (Journal Entry lines) created by a Period Closing Voucher.
    /// Per ERPNext: PCV creates one JE with per-P&amp;L-account per-dimension reversing entries.
    /// This enables the audit trail: users can see exactly what GL postings the PCV made.
    /// </summary>
    public async Task<PcvGlEntryDto[]> GetGlEntriesAsync(Guid id)
    {
        var jeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JournalEntry, Guid>>();
        var accountRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Account, Guid>>();

        var linkedJes = (await jeRepo.WithDetailsAsync())
            .Where(je => je.ReferenceType == "PeriodClosingVoucher" && je.ReferenceId == id)
            .ToList();

        if (!linkedJes.Any())
            return [];

        // Resolve account names for display
        var accountIds = linkedJes.SelectMany(je => je.Lines).Select(l => l.AccountId).Distinct().ToList();
        var accountQuery = await accountRepo.GetQueryableAsync();
        var accountNames = accountQuery
            .Where(a => accountIds.Contains(a.Id))
            .Select(a => new { a.Id, a.AccountName, a.AccountCode })
            .ToDictionary(a => a.Id, a => $"{a.AccountCode} - {a.AccountName}");

        return linkedJes.SelectMany(je => je.Lines.Select(line => new PcvGlEntryDto
        {
            AccountId = line.AccountId,
            AccountName = accountNames.TryGetValue(line.AccountId, out var name) ? name : line.AccountId.ToString(),
            Debit = line.IsDebit ? line.Amount : 0,
            Credit = !line.IsDebit ? line.Amount : 0,
            CostCenterId = line.CostCenterId,
            PostingDate = je.PostingDate,
        })).OrderBy(e => e.AccountName).ToArray();
    }

    [Authorize(MyERPPermissions.Accounts.Create)]
    public async Task<PeriodClosingVoucherDto> CreateAsync(CreatePeriodClosingVoucherDto input)
    {
        var transactionDate = input.TransactionDate == default ? input.PostingDate : input.TransactionDate;
        var pcvId = GuidGenerator.Create();
        var pcv = new PeriodClosingVoucher(pcvId, input.CompanyId,
            input.FiscalYearId, input.PostingDate, transactionDate,
            input.ClosingAccountId, CurrentTenant.Id)
        {
            VoucherNumber = $"PCV-{input.PostingDate:yyyyMMdd}-{pcvId.ToShortCode()}",
            Remarks = input.Remarks,
        };

        var pcvPostingService = LazyServiceProvider.LazyGetRequiredService<PeriodClosingPostingService>();
        await ValidatePostingDateWithinFiscalYearAsync(pcv);
        await pcvPostingService.ValidateClosingAccountAsync(pcv);

        await _repository.InsertAsync(pcv);
        await TryLogPcvActivityAsync(pcv, "Created", "Draft", pcv.Status.ToString(),
            $"Period Closing Voucher '{pcv.VoucherNumber}' created for {pcv.PostingDate:yyyy-MM-dd}");
        var dto = ObjectMapper.Map<PeriodClosingVoucher, PeriodClosingVoucherDto>(pcv);
        await PopulateClosingAccountNamesAsync([dto]);
        return dto;
    }

    private async Task ValidatePostingDateWithinFiscalYearAsync(PeriodClosingVoucher pcv)
    {
        if (pcv.FiscalYearId == Guid.Empty) return;

        var fyRepo = LazyServiceProvider?.LazyGetService<IRepository<FiscalYear, Guid>>();
        if (fyRepo == null) return;

        var fy = await fyRepo.FindAsync(pcv.FiscalYearId);
        if (fy == null) return;

        if (pcv.PostingDate.Date < fy.StartDate.Date || pcv.PostingDate.Date > fy.EndDate.Date)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Posting date {pcv.PostingDate:yyyy-MM-dd} must fall within Fiscal Year '{fy.Name}' ({fy.StartDate:yyyy-MM-dd} to {fy.EndDate:yyyy-MM-dd}).");
        }
    }

    public async Task<PeriodClosingStockDifferenceDto> GetStockValueDifferenceAsync(Guid id)
    {
        var pcv = await _repository.GetAsync(id);
        var pcvPostingService = LazyServiceProvider.LazyGetRequiredService<PeriodClosingPostingService>();
        var (accountBalance, stockValue, difference, tolerance, withinTolerance, hasStockTransactions) =
            await pcvPostingService.GetStockValueDifferenceAsync(pcv.CompanyId, pcv.PostingDate);

        return new PeriodClosingStockDifferenceDto
        {
            AccountBalance = accountBalance,
            StockValue = stockValue,
            Difference = difference,
            Tolerance = tolerance,
            WithinTolerance = withinTolerance,
            HasStockTransactions = hasStockTransactions,
        };
    }

    [Authorize(MyERPPermissions.Accounts.Create)]
    public async Task<PeriodClosingVoucherDto> SubmitAsync(Guid id, SubmitPeriodClosingVoucherDto? input = null)
    {
        var pcv = (await _repository.WithDetailsAsync()).First(p => p.Id == id);
        if (pcv.Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        if (input?.StockValueDifference.HasValue == true)
        {
            pcv.SetStockValueDifference(input.StockValueDifference.Value);
        }

        // Validate posting period is not frozen/closed and falls within the selected Fiscal Year
        await ValidatePostingDateWithinFiscalYearAsync(pcv);
        await _postingOrchestrator.ValidatePostingPeriodAsync(
            pcv.CompanyId, pcv.PostingDate, "PeriodClosingVoucher");

        // Block if a future PCV already exists for this company
        var allPcvs = await _repository.GetListAsync(p =>
            p.CompanyId == pcv.CompanyId && p.Status == DocumentStatus.Submitted
            && p.PostingDate > pcv.PostingDate);
        if (allPcvs.Any())
            throw new BusinessException("MyERP:02034")
                .WithData("existingDate", allPcvs.First().PostingDate.ToString("dd/MM/yyyy"));

        await ValidatePreviousYearClosedAsync(pcv);

        // Validate closing account via dedicated domain service (type + currency checks, stock tolerance)
        var pcvPostingService = LazyServiceProvider.LazyGetRequiredService<PeriodClosingPostingService>();
        await pcvPostingService.ValidateForSubmitAsync(pcv, input?.StockValueDifference);

        // Resolve period_start_date per ERPNext period_closing_voucher.py:
        // day after previous submitted PCV's PostingDate, or FiscalYear.StartDate if none.
        DateTime? periodStartDate = null;
        var priorPcvs = await _repository.GetListAsync(p =>
            p.CompanyId == pcv.CompanyId &&
            p.Status == DocumentStatus.Submitted &&
            p.PostingDate < pcv.PostingDate);
        if (priorPcvs.Any())
        {
            periodStartDate = priorPcvs.Max(p => p.PostingDate).Date.AddDays(1);
        }
        else if (pcv.FiscalYearId != Guid.Empty)
        {
            var fyRepo = LazyServiceProvider?.LazyGetService<IRepository<FiscalYear, Guid>>();
            var fy = fyRepo != null ? await fyRepo.FindAsync(pcv.FiscalYearId) : null;
            if (fy != null)
            {
                periodStartDate = fy.StartDate.Date;
            }
        }

        // Calculate P&L closing entries via domain service (per-account per-CC aggregation)
        var result = await pcvPostingService.CalculateClosingEntriesAsync(
            pcv.CompanyId, pcv.PostingDate, CurrentTenant.Id, periodStartDate);

        if (!result.Balances.Any())
        {
            pcv.Submit();
            await _repository.UpdateAsync(pcv);

            // Rebuild Account Closing Balances even when P&L nets to zero (ERPNext commit c2c6810199)
            var zeroPlPeriod = AccountClosingBalanceService.GetPeriodFromDate(pcv.PostingDate);
            await _closingBalanceService.RebuildAsync(
                pcv.CompanyId, pcv.PostingDate, zeroPlPeriod, CurrentTenant.Id);
            await TryLogPcvActivityAsync(pcv, "Submitted", "Draft", pcv.Status.ToString(),
                $"Period Closing Voucher '{pcv.VoucherNumber}' submitted (zero net P&L)");

            var zeroDto = ObjectMapper.Map<PeriodClosingVoucher, PeriodClosingVoucherDto>(pcv);
            await PopulateClosingAccountNamesAsync([zeroDto]);
            return zeroDto;
        }

        // Persist per-account per-dimension closing entries on the PCV aggregate so
        // TotalClosingAmount and EntryCount accurately reflect the closed P&L activity.
        foreach (var balance in result.Balances)
        {
            pcv.AddEntry(
                balance.AccountId,
                balance.CostCenterId,
                Math.Abs(balance.NetBalance),
                isDebit: balance.NetBalance < 0);
        }

        // Create reversing JE via domain service (proper per-dimension entries)
        var je = await pcvPostingService.CreateClosingJournalEntryAsync(pcv, result);

        pcv.Submit();
        await _repository.UpdateAsync(pcv);

        // Build Account Closing Balances — enables O(1) Trial Balance queries
        var period = AccountClosingBalanceService.GetPeriodFromDate(pcv.PostingDate);
        await _closingBalanceService.RebuildAsync(
            pcv.CompanyId, pcv.PostingDate, period, CurrentTenant.Id);
        await TryLogPcvActivityAsync(pcv, "Submitted", "Draft", pcv.Status.ToString(),
            $"Period Closing Voucher '{pcv.VoucherNumber}' submitted ({result.Balances.Count} P&L balances closed)");

        var submittedDto = ObjectMapper.Map<PeriodClosingVoucher, PeriodClosingVoucherDto>(pcv);
        await PopulateClosingAccountNamesAsync([submittedDto]);
        return submittedDto;
    }

    [Authorize(MyERPPermissions.Accounts.Delete)]
    public async Task<PeriodClosingVoucherDto> CancelAsync(Guid id)
    {
        var pcv = await _repository.GetAsync(id);
        if (pcv.Status != DocumentStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        // Per PR b3c2ba5381: validate account frozen date on cancel (uses today since reversals post at current date)
        await _postingOrchestrator.ValidatePostingPeriodAsync(
            pcv.CompanyId, MalaysiaTime.Today, "PeriodClosingVoucher");

        // Block cancel if a future PCV exists for this company
        var futurePcvs = await _repository.GetListAsync(p =>
            p.CompanyId == pcv.CompanyId && p.Status == DocumentStatus.Submitted
            && p.PostingDate > pcv.PostingDate);
        if (futurePcvs.Any())
            throw new BusinessException("MyERP:02036")
                .WithData("existingDate", futurePcvs.First().PostingDate.ToString("dd/MM/yyyy"));

        pcv.Cancel();
        await _repository.UpdateAsync(pcv);

        // Reverse the linked Period Closing Journal Entry via contra reversal entry
        // (immutable double-entry GL protocol; original posted JE stays intact for audit)
        await _postingOrchestrator.ReverseGlForDocumentAsync("PeriodClosingVoucher", pcv.Id);

        // Delete closing balances for the cancelled period
        var period = AccountClosingBalanceService.GetPeriodFromDate(pcv.PostingDate);
        await _closingBalanceService.DeleteForPeriodAsync(pcv.CompanyId, period);
        await TryLogPcvActivityAsync(pcv, "Cancelled", "Submitted", pcv.Status.ToString(),
            $"Period Closing Voucher '{pcv.VoucherNumber}' cancelled and closing balances deleted");

        var cancelledDto = ObjectMapper.Map<PeriodClosingVoucher, PeriodClosingVoucherDto>(pcv);
        await PopulateClosingAccountNamesAsync([cancelledDto]);
        return cancelledDto;
    }

    private async Task TryLogPcvActivityAsync(
        PeriodClosingVoucher pcv,
        string action,
        string fromStatus,
        string toStatus,
        string description)
    {
        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo == null) return;

        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "PeriodClosingVoucher", pcv.Id,
            action, pcv.CompanyId,
            pcv.VoucherNumber ?? pcv.Id.ToString(), fromStatus, toStatus, CurrentUser.Id,
            description, CurrentTenant.Id));
    }

    private async Task PopulateClosingAccountNamesAsync(System.Collections.Generic.IReadOnlyList<PeriodClosingVoucherDto> dtos)
    {
        if (dtos.Count == 0 || LazyServiceProvider == null) return;
        var accountRepo = LazyServiceProvider.LazyGetService<IRepository<Account, Guid>>();
        if (accountRepo == null) return;

        var accountIds = dtos
            .Select(d => d.ClosingAccountId)
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToList();
        if (accountIds.Count == 0) return;

        var accounts = await accountRepo.GetListAsync(a => accountIds.Contains(a.Id));
        var nameMap = accounts.ToDictionary(
            a => a.Id,
            a => string.IsNullOrWhiteSpace(a.AccountCode) ? a.AccountName : $"{a.AccountCode} - {a.AccountName}");

        foreach (var dto in dtos)
        {
            if (nameMap.TryGetValue(dto.ClosingAccountId, out var name))
            {
                dto.ClosingAccountName = name;
            }
        }
    }

    /// <summary>
    /// Per ERPNext Period Closing Voucher validate_previous_year_closed (commit 044510375a):
    /// require every earlier period with GL activity to be closed before closing the current fiscal year.
    /// Handles both partly closed prior years and unclosed years 2+ years back with empty years in between.
    /// </summary>
    private async Task ValidatePreviousYearClosedAsync(PeriodClosingVoucher pcv)
    {
        var fiscalYearRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<FiscalYear, Guid>>();
        var currentFy = await fiscalYearRepo.GetAsync(pcv.FiscalYearId);

        var pcvQuery = await _repository.GetQueryableAsync();
        var lastClosedDate = pcvQuery
            .Where(p => p.CompanyId == pcv.CompanyId
                     && p.Status == DocumentStatus.Submitted
                     && p.PostingDate < currentFy.StartDate)
            .OrderByDescending(p => p.PostingDate)
            .Select(p => (DateTime?)p.PostingDate)
            .FirstOrDefault();

        if (lastClosedDate.HasValue && lastClosedDate.Value.Date.AddDays(1) == currentFy.StartDate.Date)
        {
            return;
        }

        var jeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JournalEntry, Guid>>();
        var jeQuery = await jeRepo.GetQueryableAsync();
        var unclosedGlQuery = jeQuery.Where(je =>
            je.CompanyId == pcv.CompanyId
            && je.Status == DocumentStatus.Posted
            && !je.IsOpening
            && je.ReferenceType != "PeriodClosingVoucher"
            && je.PostingDate < currentFy.StartDate);

        if (lastClosedDate.HasValue)
        {
            unclosedGlQuery = unclosedGlQuery.Where(je => je.PostingDate > lastClosedDate.Value);
        }

        if (unclosedGlQuery.Any())
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Previous Year is not closed, please close it first.");
        }
    }
}

