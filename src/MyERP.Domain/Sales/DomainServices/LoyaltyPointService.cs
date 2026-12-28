using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core.Entities;
using MyERP.Sales.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Entities;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Sales.DomainServices;

/// <summary>
/// Loyalty Point Service — manages earning and redemption of loyalty points.
/// 
/// Per ERPNext:
/// - Points earned on SI submit: FLOOR(eligible_amount / conversion_factor) × collection_factor
/// - Eligible amount = grand_total - loyalty_amount - returned_amount
/// - Redemption uses FIFO (oldest non-expired points consumed first)
/// - Cancel guard: can't cancel earning SI if points already redeemed
/// - Tier re-evaluation after earn/delete can demote customers
/// 
/// Source: erpnext/accounts/doctype/loyalty_program/loyalty_program.py
/// </summary>
public class LoyaltyPointService : DomainService
{
    private readonly IRepository<LoyaltyProgram, Guid> _programRepository;
    private readonly IRepository<LoyaltyPointEntry, Guid> _entryRepository;

    public LoyaltyPointService(
        IRepository<LoyaltyProgram, Guid> programRepository,
        IRepository<LoyaltyPointEntry, Guid> entryRepository)
    {
        _programRepository = programRepository;
        _entryRepository = entryRepository;
    }

    /// <summary>
    /// Earn loyalty points for a transaction.
    /// </summary>
    public async Task<LoyaltyPointEntry?> EarnPointsAsync(
        Guid loyaltyProgramId,
        Guid customerId,
        Guid companyId,
        decimal eligibleAmount,
        decimal totalSpent,
        DateTime postingDate,
        string? invoiceType = null,
        Guid? invoiceId = null,
        Guid? tenantId = null)
    {
        var program = await _programRepository.GetAsync(loyaltyProgramId);
        if (!program.IsActiveOn(postingDate)) return null;
        if (companyId != Guid.Empty && program.CompanyId != Guid.Empty && program.CompanyId != companyId)
            return null;

        var tier = program.DetermineTier(totalSpent, eligibleAmount);
        var points = program.CalculatePointsEarned(eligibleAmount, tier);

        // A purchase too small to earn a point still counts towards the tier (ERPNext books it with 0 points)
        if (eligibleAmount <= 0m) return null;

        DateTime? expiryDate = program.ExpiryDurationDays > 0
            ? postingDate.AddDays(program.ExpiryDurationDays)
            : null;

        var entry = new LoyaltyPointEntry(
            Guid.NewGuid(), companyId, customerId, loyaltyProgramId,
            points, postingDate, expiryDate, tenantId)
        {
            InvoiceType = invoiceType,
            InvoiceId = invoiceId,
            TierName = tier.TierName,
            PurchaseAmount = eligibleAmount
        };

        await _entryRepository.InsertAsync(entry, autoSave: true);
        return entry;
    }

    /// <summary>
    /// Redeem loyalty points. Uses FIFO (oldest non-expired earn entry first), splitting the
    /// redemption across as many earn entries as needed and stamping each split's RedeemAgainstId —
    /// this is what lets <see cref="HasPointsBeenRedeemedAsync"/> actually find a match; a single
    /// unlinked redemption entry (the previous behavior) left that cancel-guard permanently dead.
    /// Returns the total currency value of redeemed points.
    /// </summary>
    public async Task<LoyaltyRedemptionResult> RedeemPointsAsync(
        Guid loyaltyProgramId,
        Guid customerId,
        int pointsToRedeem,
        DateTime postingDate,
        Guid companyId,
        string? invoiceType = null,
        Guid? invoiceId = null,
        Guid? tenantId = null)
    {
        // Per ERPNext PR #62561 (loyalty_program.py: validate_loyalty_points):
        // reject negative or zero point redemptions before balance lookup.
        if (pointsToRedeem <= 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("requested", pointsToRedeem)
                .WithData("detail", "Loyalty Points to redeem must be greater than 0.");
        }

        var program = await _programRepository.GetAsync(loyaltyProgramId);
        if (!program.IsEnabled)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Loyalty Program '{program.Name}' is disabled.");
        }
        if (companyId != Guid.Empty && program.CompanyId != Guid.Empty && program.CompanyId != companyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("programCompany", program.CompanyId)
                .WithData("transactionCompany", companyId)
                .WithData("detail", "The Loyalty Program isn't valid for the selected company.");
        }
        // Per ERPNext PR #62208 / commit 25d099ca26: cross-doctype redemption allowed, but skip points earned by current invoice
        var availablePoints = await GetAvailablePointsAsync(customerId, loyaltyProgramId, postingDate, invoiceId);

        if (pointsToRedeem > availablePoints)
        {
            throw new BusinessException("MyERP:03011")
                .WithData("requested", pointsToRedeem)
                .WithData("available", availablePoints);
        }

        // Determine tier for redemption value
        var totalSpent = await GetTotalSpentAsync(customerId, loyaltyProgramId);
        var tier = program.DetermineTier(totalSpent, 0);

        var postingDay = postingDate.Date;
        var postingNextDay = postingDay == DateTime.MaxValue.Date ? DateTime.MaxValue : postingDay.AddDays(1);
        var query = await _entryRepository.GetQueryableAsync();
        // Per ERPNext get_loyalty_point_entries: consume soonest-expiring points first, breaking ties by posting_date.
        var earnEntries = query
            .Where(e => e.CustomerId == customerId
                && e.LoyaltyProgramId == loyaltyProgramId
                && e.Points > 0
                && e.PostingDate < postingNextDay
                && (!e.ExpiryDate.HasValue || e.ExpiryDate.Value >= postingDay))
            .OrderBy(e => e.ExpiryDate ?? DateTime.MaxValue)
            .ThenBy(e => e.PostingDate)
            .ToList();

        var remaining = pointsToRedeem;
        Guid lastEntryId = Guid.Empty;

        foreach (var earnEntry in earnEntries)
        {
            // Per ERPNext PR #62208 / commit 25d099ca26: cannot redeem against the invoice's own earning entry
            if (invoiceId.HasValue && earnEntry.InvoiceId == invoiceId.Value)
                continue;

            if (remaining <= 0) break;

            var alreadyRedeemed = query
                .Where(e => e.RedeemAgainstId == earnEntry.Id && e.Points < 0)
                .Sum(e => -e.Points);
            var availableFromEntry = earnEntry.Points - alreadyRedeemed;
            if (availableFromEntry <= 0) continue;

            var redeemFromEntry = Math.Min(availableFromEntry, remaining);

            var redemptionEntry = new LoyaltyPointEntry(
                Guid.NewGuid(), companyId, customerId, loyaltyProgramId,
                -redeemFromEntry, postingDate, earnEntry.ExpiryDate, tenantId)
            {
                InvoiceType = invoiceType,
                InvoiceId = invoiceId,
                TierName = earnEntry.TierName,
                RedeemAgainstId = earnEntry.Id
            };

            await _entryRepository.InsertAsync(redemptionEntry, autoSave: true);
            lastEntryId = redemptionEntry.Id;
            remaining -= redeemFromEntry;
        }

        var redemptionValue = program.CalculateRedemptionValue(pointsToRedeem, tier);

        return new LoyaltyRedemptionResult
        {
            PointsRedeemed = pointsToRedeem,
            RedemptionValue = redemptionValue,
            EntryId = lastEntryId
        };
    }

    /// <summary>
    /// Get available (non-expired, non-redeemed) points for a customer.
    /// Optionally excludes points earned by a specific invoice (ERPNext PR #62208 / commit 25d099ca26).
    /// </summary>
    public async Task<int> GetAvailablePointsAsync(
        Guid customerId, Guid loyaltyProgramId, DateTime asOfDate, Guid? excludeInvoiceId = null)
    {
        var asOfDay = asOfDate.Date;
        var asOfNextDay = asOfDay == DateTime.MaxValue.Date ? DateTime.MaxValue : asOfDay.AddDays(1);
        var query = await _entryRepository.GetQueryableAsync();
        var earnQuery = query
            .Where(e => e.CustomerId == customerId
                && e.LoyaltyProgramId == loyaltyProgramId
                && e.Points > 0
                && e.PostingDate < asOfNextDay
                && (!e.ExpiryDate.HasValue || e.ExpiryDate.Value >= asOfDay));

        if (excludeInvoiceId.HasValue)
        {
            earnQuery = earnQuery.Where(e => e.InvoiceId != excludeInvoiceId.Value);
        }

        var totalEarned = earnQuery.Sum(e => e.Points);

        // Per ERPNext loyalty_program.py (get_loyalty_details): apply posting_date & expiry_date filters
        // uniformly to both earn and redemption entries so expired earn+redemption pairs drop out together.
        var totalRedeemed = query
            .Where(e => e.CustomerId == customerId
                && e.LoyaltyProgramId == loyaltyProgramId
                && e.Points < 0
                && e.PostingDate < asOfNextDay
                && (!e.ExpiryDate.HasValue || e.ExpiryDate.Value >= asOfDay))
            .Sum(e => Math.Abs(e.Points));

        return Math.Max(0, totalEarned - totalRedeemed);
    }

    /// <summary>
    /// Check if an earning entry's points have been redeemed (cancel guard).
    /// </summary>
    public async Task<bool> HasPointsBeenRedeemedAsync(Guid invoiceId, string invoiceType)
    {
        var query = await _entryRepository.GetQueryableAsync();

        // Find the earning entry for this invoice
        var earnEntry = query.FirstOrDefault(e =>
            e.InvoiceId == invoiceId && e.InvoiceType == invoiceType && e.Points > 0);

        if (earnEntry == null) return false;

        // Check if any redemption references this entry
        var hasRedemption = query.Any(e =>
            e.RedeemAgainstId == earnEntry.Id && e.Points < 0);

        return hasRedemption;
    }

    /// <summary>
    /// Deletes all loyalty point entries (earned and redeemed) linked to a cancelled invoice,
    /// after verifying none of its earned points were already redeemed elsewhere.
    /// Per ERPNext sales_invoice/services/loyalty.py delete_loyalty_point_entry.
    /// </summary>
    public virtual async Task<int> DeleteEntriesForInvoiceAsync(
        Guid invoiceId, string invoiceType = "SalesInvoice", string? invoiceNumber = null)
    {
        if (await HasPointsBeenRedeemedAsync(invoiceId, invoiceType))
        {
            var ex = new BusinessException("MyERP:03014");
            if (!string.IsNullOrEmpty(invoiceNumber))
            {
                ex.WithData("invoiceNumber", invoiceNumber);
            }
            throw ex;
        }

        var query = await _entryRepository.GetQueryableAsync();
        var entries = query
            .Where(e => e.InvoiceId == invoiceId && e.InvoiceType == invoiceType)
            .ToList();

        foreach (var entry in entries)
        {
            await _entryRepository.DeleteAsync(entry, autoSave: true);
        }

        return entries.Count;
    }

    /// <summary>
    /// Get the customer's current tier name.
    /// </summary>
    public async Task<string?> GetCurrentTierAsync(Guid customerId, Guid loyaltyProgramId)
    {
        var program = await _programRepository.GetAsync(loyaltyProgramId);
        var totalSpent = await GetTotalSpentAsync(customerId, loyaltyProgramId);
        var tier = program.DetermineTier(totalSpent, 0);
        return tier.TierName;
    }

    public virtual async Task<decimal> GetTotalSpentAsync(Guid customerId, Guid loyaltyProgramId)
    {
        // Per ERPNext get_loyalty_details (include_expired_entry=True): sum actual purchase_amount
        // across all earning entries (including expired entries) for cumulative tier spend.
        // Legacy rows without PurchaseAmount fall back to Points * ConversionFactor.
        var query = await _entryRepository.GetQueryableAsync();
        var earnRows = query
            .Where(e => e.CustomerId == customerId
                && e.LoyaltyProgramId == loyaltyProgramId
                && e.Points >= 0)
            .Select(e => new { e.Points, e.PurchaseAmount })
            .ToList();

        if (earnRows.Count == 0) return 0m;

        var needsFallback = earnRows.Any(r => r.PurchaseAmount <= 0m);
        var conversionFactor = needsFallback
            ? (await _programRepository.GetAsync(loyaltyProgramId)).ConversionFactor
            : 0m;

        return earnRows.Sum(r => r.PurchaseAmount > 0m ? r.PurchaseAmount : r.Points * conversionFactor);
    }

    /// <summary>
    /// Resolves the active Loyalty Program for a customer on <paramref name="postingDate"/>.
    /// Uses <see cref="Customer.LoyaltyProgramId"/> when set; otherwise checks active <c>AutoOptIn</c>
    /// programs matching company, date range, and optional customer group/territory, returning the
    /// program only when exactly one matches (per ERPNext <c>get_loyalty_programs</c>).
    /// </summary>
    public virtual async Task<(LoyaltyProgram? Program, bool WasAutoMatched)> ResolveProgramForCustomerAsync(
        Customer customer,
        Guid companyId,
        DateTime postingDate)
    {
        if (customer.LoyaltyProgramId.HasValue)
        {
            var enrolled = await _programRepository.FindAsync(customer.LoyaltyProgramId.Value);
            return (enrolled, false);
        }

        var query = await _programRepository.GetQueryableAsync();
        var active = query
            .Where(p => p.CompanyId == companyId && p.IsEnabled && p.AutoOptIn)
            .ToList()
            .Where(p => p.IsActiveOn(postingDate))
            .ToList();
        if (active.Count == 0) return (null, false);

        // A program set on a group or territory also covers everything below it (get_nested_links)
        var groupIds = active.Any(p => p.CustomerGroupId.HasValue)
            ? await GetSelfAndAncestorIdsAsync<CustomerGroup>(customer.CustomerGroupId, g => g.ParentId)
            : [];
        var territoryIds = active.Any(p => p.CustomerTerritoryId.HasValue)
            ? await GetSelfAndAncestorIdsAsync<Territory>(customer.TerritoryId, t => t.ParentId)
            : [];

        var candidates = active
            .Where(p => (!p.CustomerGroupId.HasValue || groupIds.Contains(p.CustomerGroupId.Value))
                && (!p.CustomerTerritoryId.HasValue || territoryIds.Contains(p.CustomerTerritoryId.Value)))
            .ToList();

        if (candidates.Count == 1)
        {
            return (candidates[0], true);
        }

        return (null, false);
    }

    private async Task<HashSet<Guid>> GetSelfAndAncestorIdsAsync<TNode>(Guid? nodeId, Func<TNode, Guid?> parentOf)
        where TNode : class, IEntity<Guid>
    {
        var ids = new HashSet<Guid>();
        var repository = LazyServiceProvider?.LazyGetService<IRepository<TNode, Guid>>();

        // Add() stops the walk if bad data makes the tree loop
        while (nodeId.HasValue && ids.Add(nodeId.Value) && repository != null)
        {
            var node = await repository.FindAsync(nodeId.Value);
            nodeId = node == null ? null : parentOf(node);
        }

        return ids;
    }

    /// <summary>
    /// Recalculates and returns the customer's current loyalty tier name based on cumulative spend
    /// (supports both tier promotion on earn and demotion on cancel/return per ERPNext
    /// <c>_set_loyalty_program_tier</c>).
    /// </summary>
    public virtual async Task<string?> RecalculateCustomerTierAsync(Guid customerId, Guid loyaltyProgramId)
    {
        var program = await _programRepository.FindAsync(loyaltyProgramId);
        if (program == null || !program.Tiers.Any())
            return null;

        var totalSpent = await GetTotalSpentAsync(customerId, loyaltyProgramId);
        return program.DetermineTier(totalSpent, 0m).TierName;
    }

    /// <summary>
    /// Determines whether <c>set_loyalty_program</c> should update the Customer's loyalty program
    /// per ERPNext PR #70931 (<c>sales_invoice/services/loyalty.py: set_loyalty_program</c>):
    /// silently skips updating the Customer when the caller lacks Customer write permission instead
    /// of failing invoice submission/save.
    /// </summary>
    public static bool ShouldSilentlyUpdateCustomerLoyaltyProgram(bool hasCustomerWritePermission)
    {
        return hasCustomerWritePermission;
    }

    /// <summary>
    /// Enforces document-level Customer write permission (including user permissions on the specific
    /// Customer record, not only global Customer.Write) before updating a Customer's loyalty program
    /// per ERPNext PR #70749 (<c>sales_invoice/services/loyalty.py: set_loyalty_program</c>).
    /// </summary>
    public static void ValidateCustomerDocumentWritePermissionForLoyaltyProgram(
        Guid customerId,
        bool hasDocumentWritePermission)
    {
        if (!hasDocumentWritePermission)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("customerId", customerId)
                .WithData("permission", "Customer.Write")
                .WithData("detail", $"Write permission on Customer {customerId} is required to update Loyalty Program.");
        }
    }
}

/// <summary>
/// Result of a points redemption operation.
/// </summary>
public class LoyaltyRedemptionResult
{
    public int PointsRedeemed { get; set; }
    public decimal RedemptionValue { get; set; }
    public Guid EntryId { get; set; }
}
