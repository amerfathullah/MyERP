using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Inventory.Entities;
using MyERP.Sales.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Sales.DomainServices;

/// <summary>
/// Domain service managing Sales Team allocations and commission calculations.
/// Enforces upstream ERPNext PR #61835 (commits 6869de7511, 53f265e9c5, 1fe56c013a, 32569b28fb):
/// 1. Reject invalid sales team members and splits:
///    - Sales Person must exist and be enabled (group Sales Persons are allowed per ERPNext PR #72064).
///    - Cannot assign Disabled Sales Person (enabled == false).
///    - Members must be unique (no repeated sales persons).
///    - Allocated percentage per row must be between 0 and 100%.
///    - Total allocated percentage must sum to exactly 100%.
/// 2. Authoritative commission rates:
///    - Explicit rate if specified (0..100%).
///    - Preserve saved assignment commission rate when updating existing member (historical snapshot).
///    - Inherit original transaction commission rate for returns (is_return == true, return_against != null).
///    - Default to active SalesPerson.CommissionRate master rate.
/// 3. Recalculate allocations and incentives (allocated_amount * commission_rate / 100) before saving.
/// 4. Shared validation and post-submit updates across Sales Order, Delivery Note, Sales Invoice, POS Invoice.
/// </summary>
public class SalesTeamService : DomainService
{
    private readonly IRepository<SalesPerson, Guid> _salesPersonRepository;
    private readonly IRepository<SalesTeamEntry, Guid> _salesTeamRepository;
    private readonly IRepository<Item, Guid>? _itemRepository;
    private readonly IRepository<SalesOrder, Guid>? _salesOrderRepository;
    private readonly IRepository<DeliveryNote, Guid>? _deliveryNoteRepository;

    public SalesTeamService(
        IRepository<SalesPerson, Guid> salesPersonRepository,
        IRepository<SalesTeamEntry, Guid> salesTeamRepository,
        IRepository<Item, Guid>? itemRepository = null,
        IRepository<SalesOrder, Guid>? salesOrderRepository = null,
        IRepository<DeliveryNote, Guid>? deliveryNoteRepository = null)
    {
        _salesPersonRepository = salesPersonRepository;
        _salesTeamRepository = salesTeamRepository;
        _itemRepository = itemRepository;
        _salesOrderRepository = salesOrderRepository;
        _deliveryNoteRepository = deliveryNoteRepository;
    }

    private T? ResolveLazyService<T>() where T : class
        => LazyServiceProvider?.LazyGetService<T>();

    /// <summary>
    /// Calculates total eligible amount for commission from document items.
    /// Filters out items where GrantCommission == false (per ERPNext grant_commission flag).
    /// Converts to company currency using the document exchange rate.
    /// </summary>
    public async Task<decimal> CalculateEligibleAmountAsync(
        IEnumerable<(Guid ItemId, decimal LineTotal)> items,
        decimal exchangeRate = 1m)
    {
        var itemList = items.ToList();
        if (itemList.Count == 0) return 0m;

        var itemIds = itemList.Select(i => i.ItemId).Distinct().ToList();
        var itemRepository = _itemRepository ?? ResolveLazyService<IRepository<Item, Guid>>();
        var itemEntities = itemRepository != null
            ? await itemRepository.GetListAsync(i => itemIds.Contains(i.Id))
            : new List<Item>();
        var itemGrantMap = itemEntities.ToDictionary(i => i.Id, i => i.GrantCommission);

        var rate = exchangeRate > 0 ? exchangeRate : 1m;
        var eligible = itemList
            .Where(i => !itemGrantMap.TryGetValue(i.ItemId, out var grant) || grant)
            .Sum(i => i.LineTotal) * rate;

        return Math.Round(eligible, 2);
    }

    /// <summary>
    /// Validates, recalculates, and persists sales team entries for a transaction.
    /// Per ERPNext PR #57964 (<c>selling_controller.py: validate_sales_team</c>), a disabled Sales Person
    /// carried over from a source document (return source, amendment source, or linked Delivery Note on a
    /// Sales Invoice) is allowed as a historical reference, while newly assigning a disabled Sales Person throws.
    /// </summary>
    public async Task<List<SalesTeamEntry>> SetSalesTeamAsync(
        string parentType,
        Guid parentId,
        decimal eligibleAmount,
        IEnumerable<SalesTeamAllocationInput>? inputRows,
        bool isReturn = false,
        Guid? returnAgainstId = null,
        Guid? amendedFromId = null,
        IEnumerable<Guid>? deliveryNoteIds = null)
    {
        Check.NotNullOrWhiteSpace(parentType, nameof(parentType));
        Check.NotDefaultOrNull<Guid>(parentId, nameof(parentId));

        var rows = inputRows?.ToList() ?? new List<SalesTeamAllocationInput>();

        // If team is empty, remove existing entries and return
        if (rows.Count == 0)
        {
            await _salesTeamRepository.DeleteAsync(e => e.ParentType == parentType && e.ParentId == parentId, autoSave: true);
            return new List<SalesTeamEntry>();
        }

        // 1. Validate duplicates and individual percentage bounds (PR #61835 bug 4)
        var seen = new HashSet<Guid>();
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (!seen.Add(row.SalesPersonId))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Sales Person is repeated in the sales team.");
            }
            if (row.AllocatedPercentage < 0m || row.AllocatedPercentage > 100m)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Row #{i + 1}: Contribution (%) must be between 0 and 100.");
            }
        }

        // 2. Total allocation percentage must sum to 100%
        var totalPercentage = rows.Sum(r => r.AllocatedPercentage);
        if (Math.Round(totalPercentage, 2) != 100m)
        {
            throw new BusinessException(MyERPDomainErrorCodes.SalesTeamPercentageMustTotal100)
                .WithData("total", Math.Round(totalPercentage, 2))
                .WithData("detail", $"Sales team allocated percentage must sum to exactly 100%. Current sum: {Math.Round(totalPercentage, 2)}%.");
        }

        // 3. Validate sales persons exist and are enabled (group sales persons allowed per ERPNext PR #72064;
        // disabled sales persons inherited from source documents allowed per ERPNext PR #57964)
        var spIds = rows.Select(r => r.SalesPersonId).Distinct().ToList();
        var spEntities = await _salesPersonRepository.GetListAsync(sp => spIds.Contains(sp.Id));
        var spDict = spEntities.ToDictionary(sp => sp.Id);

        HashSet<Guid>? inheritedSalesPersonIds = null;
        if (spDict.Values.Any(sp => !sp.IsEnabled))
        {
            inheritedSalesPersonIds = await GetInheritedSalesPersonIdsAsync(
                parentType, isReturn, returnAgainstId, amendedFromId, deliveryNoteIds);
        }

        foreach (var row in rows)
        {
            if (!spDict.TryGetValue(row.SalesPersonId, out var sp))
            {
                throw new BusinessException(MyERPDomainErrorCodes.EntityNotFound)
                    .WithData("entity", "SalesPerson")
                    .WithData("id", row.SalesPersonId);
            }
            if (!sp.IsEnabled && (inheritedSalesPersonIds == null || !inheritedSalesPersonIds.Contains(sp.Id)))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Cannot assign Disabled Sales Person '{sp.Name}' to Sales Team.");
            }
        }

        // 4. Resolve authoritative commission rates (PR #61835 bug 2):
        // - Existing entries for this document: preserve previous commission rate if not explicitly specified.
        var existingEntries = await _salesTeamRepository.GetListAsync(e => e.ParentType == parentType && e.ParentId == parentId);
        var existingRates = existingEntries.ToDictionary(e => e.SalesPersonId, e => e.CommissionRate);

        // - Return documents: look up source transaction's sales team rates
        var returnRates = new Dictionary<Guid, decimal>();
        if (isReturn && returnAgainstId.HasValue)
        {
            var returnEntries = await _salesTeamRepository.GetListAsync(e => e.ParentType == parentType && e.ParentId == returnAgainstId.Value);
            returnRates = returnEntries.ToDictionary(e => e.SalesPersonId, e => e.CommissionRate);
        }

        var newEntries = new List<SalesTeamEntry>();
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            decimal commissionRate;

            if (row.CommissionRate.HasValue)
            {
                commissionRate = row.CommissionRate.Value;
            }
            else if (existingRates.TryGetValue(row.SalesPersonId, out var savedRate))
            {
                commissionRate = savedRate;
            }
            else if (returnRates.TryGetValue(row.SalesPersonId, out var returnRate))
            {
                commissionRate = returnRate;
            }
            else
            {
                commissionRate = spDict[row.SalesPersonId].CommissionRate;
            }

            if (commissionRate < 0m || commissionRate > 100m)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Row #{i + 1}: Commission Rate must be between 0 and 100.");
            }

            var entry = new SalesTeamEntry(
                Guid.NewGuid(),
                row.SalesPersonId,
                parentType,
                parentId,
                row.AllocatedPercentage,
                eligibleAmount,
                commissionRate);

            newEntries.Add(entry);
        }

        // Delete existing and save new rows
        await _salesTeamRepository.DeleteAsync(e => e.ParentType == parentType && e.ParentId == parentId, autoSave: true);
        await _salesTeamRepository.InsertManyAsync(newEntries, autoSave: true);

        return newEntries;
    }

    /// <summary>
    /// Resolves sales person IDs carried over from source documents per ERPNext PR #57964
    /// (<c>get_sales_team_sources</c> / <c>get_inherited_sales_persons</c>):
    /// - Return documents inherit from <paramref name="returnAgainstId"/>.
    /// - Amended documents inherit from <paramref name="amendedFromId"/>.
    /// - Sales Invoices inherit from linked <paramref name="deliveryNoteIds"/> (goods already delivered).
    /// </summary>
    private async Task<HashSet<Guid>> GetInheritedSalesPersonIdsAsync(
        string parentType,
        bool isReturn,
        Guid? returnAgainstId,
        Guid? amendedFromId,
        IEnumerable<Guid>? deliveryNoteIds)
    {
        var inherited = new HashSet<Guid>();
        var sameTypeSourceIds = new HashSet<Guid>();

        if (isReturn && returnAgainstId.HasValue && returnAgainstId.Value != Guid.Empty)
        {
            sameTypeSourceIds.Add(returnAgainstId.Value);
        }
        if (amendedFromId.HasValue && amendedFromId.Value != Guid.Empty)
        {
            sameTypeSourceIds.Add(amendedFromId.Value);
        }

        if (sameTypeSourceIds.Count > 0)
        {
            var sameTypeIdsList = sameTypeSourceIds.ToList();
            var sameTypeEntries = await _salesTeamRepository.GetListAsync(
                e => e.ParentType == parentType && sameTypeIdsList.Contains(e.ParentId));
            foreach (var entry in sameTypeEntries)
            {
                inherited.Add(entry.SalesPersonId);
            }
        }

        if (string.Equals(parentType, "SalesInvoice", StringComparison.OrdinalIgnoreCase) && deliveryNoteIds != null)
        {
            var dnIdList = deliveryNoteIds.Where(id => id != Guid.Empty).Distinct().ToList();
            if (dnIdList.Count > 0)
            {
                var dnEntries = await _salesTeamRepository.GetListAsync(
                    e => e.ParentType == "DeliveryNote" && dnIdList.Contains(e.ParentId));
                foreach (var entry in dnEntries)
                {
                    inherited.Add(entry.SalesPersonId);
                }
            }
        }

        return inherited;
    }

    /// <summary>
    /// Copies sales team from a source document (e.g. Sales Order or original Delivery Note/Invoice)
    /// to a target document, recalculating allocations and incentives with target eligibleAmount.
    /// </summary>
    public async Task<List<SalesTeamEntry>> CopySalesTeamFromSourceAsync(
        string sourceType,
        Guid sourceId,
        string targetType,
        Guid targetId,
        decimal eligibleAmount)
    {
        var sourceEntries = await _salesTeamRepository.GetListAsync(e => e.ParentType == sourceType && e.ParentId == sourceId);
        if (sourceEntries.Count == 0) return new List<SalesTeamEntry>();

        var inputs = sourceEntries.Select(e => new SalesTeamAllocationInput
        {
            SalesPersonId = e.SalesPersonId,
            AllocatedPercentage = e.AllocatedPercentage,
            CommissionRate = e.CommissionRate
        });

        return await SetSalesTeamAsync(targetType, targetId, eligibleAmount, inputs);
    }

    /// <summary>
    /// Checks whether a Sales Person can be disabled, returning the blocking reason if linked
    /// to an unfinished Sales Order or unbilled Delivery Note (per ERPNext PR #61835 / #62749).
    /// </summary>
    public async Task<string?> GetDisableBlockerAsync(SalesPerson sp)
    {
        var teamQuery = await _salesTeamRepository.GetQueryableAsync();
        var linkedTeam = teamQuery.Where(t => t.SalesPersonId == sp.Id).ToList();
        if (linkedTeam.Count == 0) return null;

        var soIds = linkedTeam.Where(t => t.ParentType == "SalesOrder").Select(t => t.ParentId).Distinct().ToList();
        var soRepo = _salesOrderRepository ?? ResolveLazyService<IRepository<SalesOrder, Guid>>();
        if (soIds.Count > 0 && soRepo != null)
        {
            var soQuery = await soRepo.GetQueryableAsync();
            var unfinishedSo = soQuery.FirstOrDefault(so =>
                soIds.Contains(so.Id)
                && so.Status != Core.DocumentStatus.Draft
                && so.Status != Core.DocumentStatus.Cancelled
                && so.Status != Core.DocumentStatus.Completed
                && so.Status != Core.DocumentStatus.Closed);

            if (unfinishedSo != null)
            {
                return $"Sales Person '{sp.Name}' cannot be disabled because Sales Order '{unfinishedSo.OrderNumber}' is unfinished.";
            }
        }

        var dnIds = linkedTeam.Where(t => t.ParentType == "DeliveryNote").Select(t => t.ParentId).Distinct().ToList();
        var dnRepo = _deliveryNoteRepository ?? ResolveLazyService<IRepository<DeliveryNote, Guid>>();
        if (dnIds.Count > 0 && dnRepo != null)
        {
            var dnQuery = await dnRepo.GetQueryableAsync();
            var dnList = dnQuery.Where(dn =>
                dnIds.Contains(dn.Id)
                && dn.Status != Core.DocumentStatus.Draft
                && dn.Status != Core.DocumentStatus.Cancelled
                && dn.Status != Core.DocumentStatus.Closed).ToList();

            var unfinishedDn = dnList.FirstOrDefault(dn =>
                dn.BillingStatus == "To Bill" || dn.BillingStatus == "Partially Billed");
            if (unfinishedDn != null)
            {
                return $"Sales Person '{sp.Name}' cannot be disabled because Delivery Note '{unfinishedDn.DeliveryNumber}' is unfinished.";
            }
        }

        return null;
    }
}
