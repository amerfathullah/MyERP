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
/// Manages Cost Center Allocations with DAG validation, valid_from enforcement,
/// and GL distribution logic.
/// 
/// Per ERPNext (gotchas #418, DO-NOT rules):
/// - Main CC cannot be a child in any other allocation
/// - Child CC cannot be a main in any other allocation
/// - valid_from cannot be before the last GL Entry posting_date for that cost center
/// - Only distributes: debit, credit, debit_in_account_currency, credit_in_account_currency
/// - Round-off remainder goes to FIRST sub-cost-center
/// </summary>
public class CostCenterAllocationService : DomainService
{
    private readonly IRepository<CostCenterAllocation, Guid> _allocationRepository;
    private readonly IRepository<JournalEntry, Guid> _journalEntryRepository;
    private readonly IRepository<CostCenter, Guid>? _costCenterRepository;

    public CostCenterAllocationService(
        IRepository<CostCenterAllocation, Guid> allocationRepository,
        IRepository<JournalEntry, Guid> journalEntryRepository,
        IRepository<CostCenter, Guid>? costCenterRepository = null)
    {
        _allocationRepository = allocationRepository;
        _journalEntryRepository = journalEntryRepository;
        _costCenterRepository = costCenterRepository;
    }

    private IRepository<CostCenter, Guid>? GetCostCenterRepository()
        => _costCenterRepository ?? LazyServiceProvider?.LazyGetService<IRepository<CostCenter, Guid>>();

    /// <summary>
    /// Validates main and child cost centers belong to the company, are not group cost centers,
    /// and are not disabled. Per ERPNext commit 674a548db7.
    /// </summary>
    public async Task ValidateCostCentersAsync(
        Guid companyId,
        Guid mainCostCenterId,
        IEnumerable<Guid> childCostCenterIds)
    {
        var ccRepo = GetCostCenterRepository();
        if (ccRepo == null) return;

        var allIds = new List<Guid> { mainCostCenterId };
        allIds.AddRange(childCostCenterIds);
        var distinctIds = allIds.Where(id => id != Guid.Empty).Distinct().ToList();
        if (distinctIds.Count == 0) return;

        var query = await ccRepo.GetQueryableAsync();
        var costCenters = query.Where(c => distinctIds.Contains(c.Id)).ToDictionary(c => c.Id);

        foreach (var ccId in distinctIds)
        {
            if (!costCenters.TryGetValue(ccId, out var cc) || cc.CompanyId != companyId)
            {
                var ccName = costCenters.TryGetValue(ccId, out var found) ? found.Name : ccId.ToString();
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("costCenter", ccName)
                    .WithData("detail", $"Cost Center {ccName} does not belong to Company.");
            }

            if (cc.IsGroup)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("costCenter", cc.Name)
                    .WithData("detail", $"Cost Center {cc.Name} is a group cost center and cannot be used in a Cost Center Allocation.");
            }

            if (!cc.IsActive)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("costCenter", cc.Name)
                    .WithData("detail", $"Cost Center {cc.Name} is disabled and cannot be used in a Cost Center Allocation.");
            }
        }
    }

    /// <summary>
    /// Rejects duplicate active Cost Center Allocations with the same MainCostCenterId and ValidFrom date.
    /// Per ERPNext commit 2683d487a6.
    /// </summary>
    public async Task ValidateNoDuplicateAllocationAsync(
        Guid mainCostCenterId,
        DateTime validFrom,
        Guid? excludeAllocationId = null)
    {
        var queryable = await _allocationRepository.GetQueryableAsync();
        if (excludeAllocationId.HasValue)
            queryable = queryable.Where(a => a.Id != excludeAllocationId.Value);

        var targetDate = validFrom.Date;
        var existing = queryable
            .Where(a => a.MainCostCenterId == mainCostCenterId && a.IsActive)
            .ToList()
            .FirstOrDefault(a => a.ValidFrom.Date == targetDate);

        if (existing != null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("mainCostCenterId", mainCostCenterId.ToString())
                .WithData("validFrom", targetDate.ToString("yyyy-MM-dd"))
                .WithData("detail", $"An active Cost Center Allocation already exists for this Main Cost Center with Valid From date {targetDate:yyyy-MM-dd}.");
        }
    }

    /// <summary>
    /// Validates no DAG cycles exist when creating/updating an allocation.
    /// Per DO-NOT: "Allow Cost Center Allocation cycles (A→B and B→A)"
    /// 
    /// Rules:
    /// 1. Main CC cannot appear as a child in ANY other allocation
    /// 2. Child CCs cannot appear as main in ANY other allocation
    /// </summary>
    public async Task ValidateNoCycleAsync(
        Guid mainCostCenterId,
        IEnumerable<Guid> childCostCenterIds,
        Guid? excludeAllocationId = null)
    {
        var queryable = await _allocationRepository.GetQueryableAsync();

        // Exclude current allocation from checks (for updates)
        if (excludeAllocationId.HasValue)
            queryable = queryable.Where(a => a.Id != excludeAllocationId.Value);

        var activeAllocations = queryable.Where(a => a.IsActive).ToList();

        // Rule 1: Main CC cannot be a child in any other allocation
        foreach (var alloc in activeAllocations)
        {
            if (alloc.Entries.Any(e => e.ChildCostCenterId == mainCostCenterId))
            {
                throw new BusinessException("MyERP:02043")
                    .WithData("costCenter", mainCostCenterId.ToString())
                    .WithData("reason", "Main cost center is already used as a child in another allocation");
            }
        }

        // Rule 2: Child CCs cannot be main in any other allocation
        var childIds = childCostCenterIds.ToHashSet();
        foreach (var alloc in activeAllocations)
        {
            if (childIds.Contains(alloc.MainCostCenterId))
            {
                throw new BusinessException("MyERP:02043")
                    .WithData("costCenter", alloc.MainCostCenterId.ToString())
                    .WithData("reason", "Child cost center is already used as a main in another allocation");
            }
        }
    }

    /// <summary>
    /// Validates that valid_from is not before the last GL posting date for the main cost center.
    /// Per DO-NOT: "Set CCA valid_from date before the last GL Entry posting_date"
    /// </summary>
    public async Task ValidateValidFromAsync(Guid mainCostCenterId, DateTime validFrom, Guid companyId)
    {
        var jeQueryable = await _journalEntryRepository.GetQueryableAsync();

        var lastPostingDate = jeQueryable
            .Where(je => je.CompanyId == companyId && je.Status == DocumentStatus.Posted)
            .SelectMany(je => je.Lines)
            .Where(line => line.CostCenterId == mainCostCenterId)
            .OrderByDescending(line => line.CreationTime)
            .Select(line => line.CreationTime)
            .FirstOrDefault();

        if (lastPostingDate != default && validFrom < lastPostingDate.Date)
        {
            throw new BusinessException("MyERP:02044")
                .WithData("validFrom", validFrom.ToString("yyyy-MM-dd"))
                .WithData("lastGlDate", lastPostingDate.ToString("yyyy-MM-dd"));
        }
    }

    /// <summary>
    /// Gets the active allocation for a cost center as of a given date.
    /// Returns null if no allocation exists (GL posts directly to the cost center).
    /// </summary>
    public async Task<CostCenterAllocation?> GetActiveAllocationAsync(Guid costCenterId, DateTime asOfDate)
    {
        var asOfNextDay = asOfDate.Date == DateTime.MaxValue.Date ? DateTime.MaxValue : asOfDate.Date.AddDays(1);
        var queryable = await _allocationRepository.GetQueryableAsync();

        return queryable
            .Where(a => a.MainCostCenterId == costCenterId
                     && a.IsActive
                     && a.ValidFrom < asOfNextDay)
            .OrderByDescending(a => a.ValidFrom)
            .ThenByDescending(a => a.CreationTime)
            .FirstOrDefault();
    }

    /// <summary>
    /// Distributes GL amounts for a cost center based on active allocation.
    /// Returns null if no allocation exists (post directly to original CC).
    /// Per gotcha #418: only distributes debit, credit, debit_in_account_currency, credit_in_account_currency.
    /// </summary>
    public async Task<List<(Guid CostCenterId, decimal Debit, decimal Credit)>?> DistributeGlAmountsAsync(
        Guid costCenterId,
        decimal debit,
        decimal credit,
        DateTime postingDate)
    {
        var allocation = await GetActiveAllocationAsync(costCenterId, postingDate);
        if (allocation == null) return null; // No distribution needed

        var result = new List<(Guid CostCenterId, decimal Debit, decimal Credit)>();
        var entries = allocation.Entries.OrderBy(e => e.ChildCostCenterId).ToList();

        decimal totalDebitDistributed = 0, totalCreditDistributed = 0;

        for (int i = 0; i < entries.Count; i++)
        {
            var pct = entries[i].Percentage / 100m;
            var entryDebit = Math.Round(debit * pct, 4);
            var entryCredit = Math.Round(credit * pct, 4);

            totalDebitDistributed += entryDebit;
            totalCreditDistributed += entryCredit;

            result.Add((entries[i].ChildCostCenterId, entryDebit, entryCredit));
        }

        // Round-off remainder to FIRST entry
        if (result.Count > 0)
        {
            var debitRemainder = debit - totalDebitDistributed;
            var creditRemainder = credit - totalCreditDistributed;
            if (debitRemainder != 0 || creditRemainder != 0)
            {
                result[0] = (result[0].CostCenterId, result[0].Debit + debitRemainder, result[0].Credit + creditRemainder);
            }
        }

        return result;
    }

    /// <summary>
    /// Resolves standard ISO 4217 currency precision for GL transaction-currency allocation.
    /// Per ERPNext commit 4a66be27ac (get_transaction_currency_precision):
    /// zero-decimal currencies (e.g. JPY) round to 0 decimals; three-decimal currencies (e.g. KWD) round to 3;
    /// standard currencies round to defaultPrecision (2).
    /// </summary>
    public static int GetCurrencyPrecision(string? currencyCode, int defaultPrecision = 2)
    {
        if (string.IsNullOrWhiteSpace(currencyCode))
            return defaultPrecision;

        return currencyCode.Trim().ToUpperInvariant() switch
        {
            "BIF" or "CLP" or "DJF" or "GNF" or "ISK" or "JPY" or "KMF" or "KRW"
                or "PYG" or "RWF" or "UGX" or "VND" or "VUV" or "XAF" or "XOF" or "XPF" => 0,
            "BHD" or "IQD" or "JOD" or "KWD" or "LYD" or "OMR" or "TND" => 3,
            _ => defaultPrecision
        };
    }

    /// <summary>
    /// Distributes an amount across cost center allocation percentages using cumulative rounding
    /// so each sub-cost-center carries forward the rounding remainder and the distributed slices
    /// sum to the exact rounded total. Per ERPNext commit 4a66be27ac.
    /// </summary>
    public static List<(Guid CostCenterId, decimal Amount)> DistributeAmountByPercentages(
        decimal amount,
        IReadOnlyList<(Guid ChildCostCenterId, decimal Percentage)> entries,
        int precision = 2,
        MidpointRounding rounding = MidpointRounding.AwayFromZero)
    {
        var result = new List<(Guid CostCenterId, decimal Amount)>(entries.Count);
        if (entries.Count == 0)
            return result;

        decimal allocatedPercentage = 0m;
        decimal allocatedAmount = 0m;

        for (int i = 0; i < entries.Count; i++)
        {
            var (childCcId, percentage) = entries[i];
            allocatedPercentage += percentage;
            var cumulativeAmount = i == entries.Count - 1 && Math.Abs(allocatedPercentage - 100m) < 0.0001m
                ? Math.Round(amount, precision, rounding)
                : Math.Round(amount * allocatedPercentage / 100m, precision, rounding);
            var sliceAmount = Math.Round(cumulativeAmount - allocatedAmount, precision, rounding);
            allocatedAmount = cumulativeAmount;
            result.Add((childCcId, sliceAmount));
        }

        return result;
    }

    /// <summary>
    /// Validates every child cost center row in a Cost Center Allocation belongs to the allocation's
    /// company with row-indexed error details per ERPNext PR #62649 (<c>cost_center_allocation.py</c>).
    /// </summary>
    public static void ValidateAllocationChildCostCenterCompanies(
        Guid allocationCompanyId,
        string allocationCompanyName,
        IEnumerable<(int RowIdx, string CostCenterName, Guid CostCenterCompanyId)>? childRows)
    {
        if (childRows == null)
        {
            return;
        }

        foreach (var (rowIdx, costCenterName, costCenterCompanyId) in childRows)
        {
            if (costCenterCompanyId != allocationCompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("rowIdx", rowIdx)
                    .WithData("costCenter", costCenterName)
                    .WithData("company", allocationCompanyName)
                    .WithData("detail", $"Row {rowIdx}: Cost Center {costCenterName} does not belong to Company {allocationCompanyName}");
            }
        }
    }

    /// <summary>
    /// Splits a GL entry across Cost Center Allocation rows using cumulative rounding on all 6 amount fields
    /// (<c>debit</c>, <c>credit</c>, <c>debit_in_account_currency</c>, <c>credit_in_account_currency</c>,
    /// <c>debit_in_transaction_currency</c>, <c>credit_in_transaction_currency</c>) per ERPNext PR #62462
    /// (<c>general_ledger.py: split_gl_entry_by_cost_center_allocation</c>), ensuring every currency column
    /// carries forward its rounding remainder and sums exactly to the original GL entry.
    /// </summary>
    public static List<CostCenterGlAllocationSlice> SplitGlEntryByCostCenterAllocation(
        CostCenterGlAllocationInput entry,
        IReadOnlyList<(Guid ChildCostCenterId, decimal Percentage)> allocations,
        int companyPrecision = 2)
    {
        var result = new List<CostCenterGlAllocationSlice>(allocations?.Count ?? 0);
        if (allocations == null || allocations.Count == 0)
        {
            return result;
        }

        var txPrecision = GetCurrencyPrecision(entry.TransactionCurrency, companyPrecision);
        decimal cumulativePct = 0m;
        decimal allocDebit = 0m, allocCredit = 0m;
        decimal allocDebitAcc = 0m, allocCreditAcc = 0m;
        decimal allocDebitTx = 0m, allocCreditTx = 0m;

        foreach (var (childCcId, percentage) in allocations)
        {
            cumulativePct += percentage;

            var cumDebit = Math.Round(entry.Debit * cumulativePct / 100m, companyPrecision, MidpointRounding.AwayFromZero);
            var sliceDebit = Math.Round(cumDebit - allocDebit, companyPrecision, MidpointRounding.AwayFromZero);
            allocDebit = cumDebit;

            var cumCredit = Math.Round(entry.Credit * cumulativePct / 100m, companyPrecision, MidpointRounding.AwayFromZero);
            var sliceCredit = Math.Round(cumCredit - allocCredit, companyPrecision, MidpointRounding.AwayFromZero);
            allocCredit = cumCredit;

            var cumDebitAcc = Math.Round(entry.DebitInAccountCurrency * cumulativePct / 100m, companyPrecision, MidpointRounding.AwayFromZero);
            var sliceDebitAcc = Math.Round(cumDebitAcc - allocDebitAcc, companyPrecision, MidpointRounding.AwayFromZero);
            allocDebitAcc = cumDebitAcc;

            var cumCreditAcc = Math.Round(entry.CreditInAccountCurrency * cumulativePct / 100m, companyPrecision, MidpointRounding.AwayFromZero);
            var sliceCreditAcc = Math.Round(cumCreditAcc - allocCreditAcc, companyPrecision, MidpointRounding.AwayFromZero);
            allocCreditAcc = cumCreditAcc;

            var cumDebitTx = Math.Round(entry.DebitInTransactionCurrency * cumulativePct / 100m, txPrecision, MidpointRounding.AwayFromZero);
            var sliceDebitTx = Math.Round(cumDebitTx - allocDebitTx, txPrecision, MidpointRounding.AwayFromZero);
            allocDebitTx = cumDebitTx;

            var cumCreditTx = Math.Round(entry.CreditInTransactionCurrency * cumulativePct / 100m, txPrecision, MidpointRounding.AwayFromZero);
            var sliceCreditTx = Math.Round(cumCreditTx - allocCreditTx, txPrecision, MidpointRounding.AwayFromZero);
            allocCreditTx = cumCreditTx;

            result.Add(new CostCenterGlAllocationSlice(
                childCcId,
                sliceDebit,
                sliceCredit,
                sliceDebitAcc,
                sliceCreditAcc,
                sliceDebitTx,
                sliceCreditTx));
        }

        return result;
    }
}

public sealed record CostCenterGlAllocationInput(
    decimal Debit,
    decimal Credit,
    decimal DebitInAccountCurrency,
    decimal CreditInAccountCurrency,
    decimal DebitInTransactionCurrency,
    decimal CreditInTransactionCurrency,
    string? TransactionCurrency = null);

public sealed record CostCenterGlAllocationSlice(
    Guid CostCenterId,
    decimal Debit,
    decimal Credit,
    decimal DebitInAccountCurrency,
    decimal CreditInAccountCurrency,
    decimal DebitInTransactionCurrency,
    decimal CreditInTransactionCurrency);
