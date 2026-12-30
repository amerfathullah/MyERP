using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Inventory.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Inventory.DomainServices;

/// <summary>
/// Stock Repost Guard — validates stock document cancellation against active Repost Item Valuation jobs.
/// Per ERPNext validate_cancellation() (gotcha #6183 &amp; commit 80bedf1791):
/// - If voucher has no Stock Ledger Entries (e.g. non-stock service receipt or update_stock=false):
///   do not block cancellation on active reposts, and auto-skip any queued repost.
/// - If Repost is InProgress: blocks cancellation (data corruption guard).
/// - If Repost is Queued: auto-skips and cancels the queued repost to allow cancellation to proceed.
/// </summary>
public class StockRepostGuardService : DomainService
{
    private readonly IRepository<RepostItemValuation, Guid> _repostRepository;
    private readonly IRepository<StockLedgerEntry, Guid>? _sleRepository;

    public StockRepostGuardService(
        IRepository<RepostItemValuation, Guid> repostRepository,
        IRepository<StockLedgerEntry, Guid>? sleRepository = null)
    {
        _repostRepository = repostRepository;
        _sleRepository = sleRepository;
    }

    /// <summary>
    /// Validates cancellation of a stock-affecting voucher.
    /// Throws BusinessException if an active repost is InProgress and the voucher posted SLEs.
    /// Auto-skips any Queued repost for this voucher so cancellation can proceed cleanly.
    /// </summary>
    public async Task ValidateCanCancelVoucherAsync(string voucherType, Guid voucherId)
    {
        var sleRepo = _sleRepository ?? LazyServiceProvider?.LazyGetService<IRepository<StockLedgerEntry, Guid>>();
        var hasSle = true;
        if (sleRepo != null)
        {
            var sleQuery = await sleRepo.GetQueryableAsync();
            hasSle = sleQuery.Any(s => s.VoucherType == voucherType && s.VoucherId == voucherId);
        }

        var query = await _repostRepository.GetQueryableAsync();
        var matchingReposts = query
            .Where(r => r.VoucherType == voucherType && r.VoucherId == voucherId)
            .ToList();

        foreach (var repost in matchingReposts)
        {
            // Per ERPNext commit 80bedf1791: skip voucher repost block on cancel when no SLEs exist
            if (!hasSle)
            {
                if (repost.Status == RepostStatus.Queued)
                {
                    repost.MarkSkipped($"Auto-skipped on cancellation of non-SLE voucher {voucherType} ({voucherId})");
                    await _repostRepository.UpdateAsync(repost, autoSave: true);
                }
                continue;
            }

            if (repost.Status == RepostStatus.InProgress)
            {
                throw new BusinessException(MyERPDomainErrorCodes.RepostAlreadyInProgress)
                    .WithData("voucherType", voucherType)
                    .WithData("voucherId", voucherId)
                    .WithData("detail", $"Cannot cancel {voucherType} while an active valuation repost is in progress.");
            }

            if (repost.Status == RepostStatus.Queued)
            {
                repost.MarkSkipped($"Auto-skipped on cancellation of source voucher {voucherType} ({voucherId})");
                await _repostRepository.UpdateAsync(repost, autoSave: true);
            }
        }
    }

    /// <summary>
    /// Determines whether a candidate Stock Ledger Entry occurs strictly later than a voucher in
    /// <c>(PostingDate, CreationTime)</c> order per ERPNext PR #68732 (<c>future_sle_exists</c>):
    /// same-timestamp entries created BEFORE the voucher's first SLE are NOT later and do not require reposting.
    /// </summary>
    public static bool IsLaterStockLedgerEntry(
        DateTime candidatePostingDate,
        DateTime candidateCreationTime,
        DateTime voucherPostingDate,
        DateTime? voucherFirstSleCreationTime)
    {
        if (candidatePostingDate > voucherPostingDate)
            return true;

        if (candidatePostingDate == voucherPostingDate
            && voucherFirstSleCreationTime.HasValue
            && candidateCreationTime > voucherFirstSleCreationTime.Value)
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Checks whether any active (non-cancelled) future Stock Ledger Entry exists for another voucher
    /// on the given <paramref name="itemWarehouses"/> after <paramref name="postingDate"/> (tie-broken by
    /// the voucher's earliest SLE <c>CreationTime</c>, including cancelled SLEs).
    /// Per ERPNext PR #68732 (<c>stock_controller.py: future_sle_exists</c>).
    /// </summary>
    public async Task<bool> HasFutureStockLedgerEntriesAsync(
        string voucherType,
        Guid voucherId,
        DateTime postingDate,
        System.Collections.Generic.IEnumerable<(Guid ItemId, Guid WarehouseId)> itemWarehouses)
    {
        var sleRepo = _sleRepository ?? LazyServiceProvider?.LazyGetService<IRepository<StockLedgerEntry, Guid>>();
        if (sleRepo == null)
            return false;

        var targets = itemWarehouses?.ToHashSet();
        if (targets == null || targets.Count == 0)
            return false;

        var sleQuery = await sleRepo.GetQueryableAsync();
        var voucherFirstCreation = sleQuery
            .Where(s => s.VoucherType == voucherType && s.VoucherId == voucherId)
            .OrderBy(s => s.CreationTime)
            .Select(s => (DateTime?)s.CreationTime)
            .FirstOrDefault();

        var candidates = sleQuery
            .Where(s => !s.IsCancelled
                && s.VoucherId != voucherId
                && s.PostingDate >= postingDate)
            .ToList();

        return candidates.Any(s =>
            targets.Contains((s.ItemId, s.WarehouseId))
            && IsLaterStockLedgerEntry(s.PostingDate, s.CreationTime, postingDate, voucherFirstCreation));
    }

    /// <summary>
    /// Partitions stock valuation comparison repost-preview rows into actionable <c>ToRepost</c>,
    /// already-queued <c>Pending</c>, and refused <c>Blocked</c> lists
    /// (ERPNext PR #71340: <c>stock_valuation_comparison.py:get_repost_preview</c>).
    /// Entries with a non-empty <c>BlockedReason</c> (e.g., closed accounting period) or an existing
    /// <c>PendingRepostId</c> are excluded from <c>ToRepost</c>.
    /// </summary>
    public static RepostPreviewPartition PartitionRepostPreviewEntries(
        IReadOnlyList<RepostPreviewCandidate>? candidates)
    {
        if (candidates == null || candidates.Count == 0)
        {
            return new RepostPreviewPartition(
                Array.Empty<RepostPreviewCandidate>(),
                Array.Empty<RepostPreviewCandidate>(),
                Array.Empty<RepostPreviewCandidate>());
        }

        var toRepost = new List<RepostPreviewCandidate>();
        var pending = new List<RepostPreviewCandidate>();
        var blocked = new List<RepostPreviewCandidate>();

        foreach (var row in candidates)
        {
            var hasPending = !string.IsNullOrWhiteSpace(row.PendingRepostRef);
            var hasBlocked = !string.IsNullOrWhiteSpace(row.BlockedReason);
            if (hasPending)
                pending.Add(row);
            if (hasBlocked)
                blocked.Add(row);
            if (!hasPending && !hasBlocked)
                toRepost.Add(row);
        }

        return new RepostPreviewPartition(toRepost, pending, blocked);
    }

    /// <summary>
    /// Collects submitted Sales Invoice IDs billed against <paramref name="deliveryNoteIds"/> via the
    /// deduplicated union of direct <c>DeliveryNoteId</c> links and indirect <c>DeliveryNoteItemId</c> links
    /// (ERPNext PR #71545: <c>_update_post_delivery_billed_vouchers</c>), excluding invoices already present
    /// in <paramref name="existingInvoiceIds"/>.
    /// </summary>
    public static IReadOnlyList<Guid> CollectPostDeliveryBilledInvoiceIds(
        ISet<Guid>? deliveryNoteIds,
        IEnumerable<PostDeliveryBilledItemLink>? invoiceItems,
        IReadOnlyDictionary<Guid, Guid>? deliveryNoteItemToParentDnId,
        ISet<Guid>? existingInvoiceIds = null)
    {
        if (deliveryNoteIds == null || deliveryNoteIds.Count == 0 || invoiceItems == null)
            return Array.Empty<Guid>();

        var directMatched = new HashSet<Guid>();
        var itemMatched = new HashSet<Guid>();

        foreach (var row in invoiceItems)
        {
            if (!row.IsSubmitted || row.SalesInvoiceId == Guid.Empty)
                continue;

            if (row.DeliveryNoteId.HasValue && deliveryNoteIds.Contains(row.DeliveryNoteId.Value))
            {
                directMatched.Add(row.SalesInvoiceId);
            }

            if (row.DeliveryNoteItemId.HasValue
                && deliveryNoteItemToParentDnId != null
                && deliveryNoteItemToParentDnId.TryGetValue(row.DeliveryNoteItemId.Value, out var parentDnId)
                && deliveryNoteIds.Contains(parentDnId))
            {
                itemMatched.Add(row.SalesInvoiceId);
            }
        }

        directMatched.UnionWith(itemMatched);
        if (existingInvoiceIds != null && existingInvoiceIds.Count > 0)
        {
            directMatched.ExceptWith(existingInvoiceIds);
        }

        return directMatched.ToList();
    }

    /// <summary>
    /// Validates that a Repost Item Valuation posting date does not fall on or before the Company's
    /// <c>AccountsFrozenTillDate</c> (unless the caller holds the frozen-accounts edit role), naming
    /// both the setting field and override role per ERPNext PR #72504
    /// (<c>RepostItemValuation.validate_accounts_freeze</c>).
    /// </summary>
    public static void ValidateAccountsFreezeForRepost(
        DateTime postingDate,
        DateTime? accountsFrozenTillDate,
        string companyName,
        bool userHasFrozenAccountEditRole = false)
    {
        if (!accountsFrozenTillDate.HasValue || userHasFrozenAccountEditRole)
            return;

        if (postingDate.Date <= accountsFrozenTillDate.Value.Date)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AccountingPeriodClosed)
                .WithData("title", "Accounts Frozen")
                .WithData("frozenTill", accountsFrozenTillDate.Value.ToString("yyyy-MM-dd"))
                .WithData("postingDate", postingDate.ToString("yyyy-MM-dd"))
                .WithData("detail", $"You cannot repost item valuation on or before {accountsFrozenTillDate.Value:yyyy-MM-dd} because Accounts Frozen Till Date in Company {companyName} is set to this date. Change the date, or ask a user with the role set in Roles Allowed to Set and Edit Frozen Account Entries to repost.");
        }
    }

    /// <summary>
    /// Validates Stock Settings freeze constraints (<c>StockFrozenUpto</c> and <c>StockFrozenUptoDays</c>)
    /// for a stock posting or valuation repost, naming the Stock Settings freeze fields and override role
    /// per ERPNext PR #72504 (<c>stock_ledger_entry.py: check_stock_frozen_date</c>).
    /// </summary>
    public static void ValidateStockFreezeForRepost(
        DateTime postingDate,
        DateTime? stockFrozenUpto,
        int stockFrozenUptoDays = 0,
        DateTime? today = null,
        bool userHasStockAuthRole = false)
    {
        if (userHasStockAuthRole)
            return;

        if (stockFrozenUpto.HasValue && postingDate.Date <= stockFrozenUpto.Value.Date)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("title", "Stock Frozen")
                .WithData("frozenUpto", stockFrozenUpto.Value.ToString("yyyy-MM-dd"))
                .WithData("detail", $"Stock transactions on or before {stockFrozenUpto.Value:yyyy-MM-dd} are frozen because Stock Frozen Upto in Stock Settings is set to this date. Change the date, or ask a user with the role set in Role Allowed to Edit Frozen Stock to post this transaction.");
        }

        if (stockFrozenUptoDays > 0)
        {
            var referenceToday = (today ?? MalaysiaTime.Now).Date;
            if (postingDate.Date.AddDays(stockFrozenUptoDays) <= referenceToday)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("title", "Stock Frozen")
                    .WithData("frozenDays", stockFrozenUptoDays)
                    .WithData("detail", $"Stock transactions that are {stockFrozenUptoDays} or more days old are frozen because of Freeze Stocks Older Than [Days] in Stock Settings. Change the number of days, or ask a user with the role set in Role Allowed to Edit Frozen Stock to post this transaction.");
            }
        }
    }

    /// <summary>
    /// Rejects a negative parallel reposting count in Stock Reposting Settings per ERPNext PR #72684
    /// (<c>stock_reposting_settings.json: non_negative = 1</c>). Zero is allowed (serial mode).
    /// </summary>
    public static void ValidateParallelRepostingCount(int parallelRepostingCount)
    {
        if (parallelRepostingCount < 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", "ParallelRepostingCount")
                .WithData("value", parallelRepostingCount)
                .WithData("detail", "Parallel Reposting Count cannot be negative.");
        }
    }

    /// <summary>
    /// Returns true when a Stock Reconciliation SLE is batch-scoped (either via <c>has_batch_no</c>
    /// or a non-empty <c>batch_no</c>) per ERPNext PR #65702 (<c>stock_ledger.py: is_batch_reco</c>).
    /// </summary>
    public static bool IsBatchStockReconciliation(bool hasBatchNo, string? batchNo)
        => hasBatchNo || !string.IsNullOrWhiteSpace(batchNo);

    /// <summary>
    /// Determines whether a later Stock Reconciliation SLE resets the running balance for a backdated
    /// stock entry per ERPNext PR #65702 (<c>stock_ledger.py: get_balance_setting_reco_condition</c>):
    /// - A non-batch Stock Reconciliation resets the entire item-warehouse balance (returns <c>true</c>).
    /// - A batch Stock Reconciliation only resets the balance when it counts at least one batch belonging
    ///   to the entry (<paramref name="entryBatchNo"/> or <paramref name="entryBundleBatchNos"/>);
    ///   entries for unrelated batches continue shifting their balances across the batch reconciliation.
    /// </summary>
    public static bool DoesStockReconciliationResetEntryBalance(
        bool recoHasBatchNo,
        string? recoBatchNo,
        IEnumerable<string>? recoBundleBatchNos,
        string? entryBatchNo,
        IEnumerable<string>? entryBundleBatchNos)
    {
        if (!IsBatchStockReconciliation(recoHasBatchNo, recoBatchNo))
        {
            return true;
        }

        var entryBatches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(entryBatchNo))
        {
            entryBatches.Add(entryBatchNo.Trim());
        }
        if (entryBundleBatchNos != null)
        {
            foreach (var b in entryBundleBatchNos)
            {
                if (!string.IsNullOrWhiteSpace(b))
                {
                    entryBatches.Add(b.Trim());
                }
            }
        }

        if (entryBatches.Count == 0)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(recoBatchNo) && entryBatches.Contains(recoBatchNo.Trim()))
        {
            return true;
        }

        if (recoBundleBatchNos != null)
        {
            foreach (var b in recoBundleBatchNos)
            {
                if (!string.IsNullOrWhiteSpace(b) && entryBatches.Contains(b.Trim()))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Computes the stock value shift to apply to later SLEs after a backdated entry or cancellation
    /// per ERPNext PR #63525 (<c>stock_ledger.py: get_value_shift_for_future_sle</c>): returns 0 when
    /// no future SLE exists, the entry's <c>stock_value_difference</c> on submit, or the negated
    /// original cancelled entry's <c>stock_value_difference</c> on cancellation.
    /// </summary>
    public static decimal ResolveFutureSleValueShift(
        bool futureSleExists,
        bool isCancelled,
        decimal entryStockValueDifference,
        decimal cancelledOriginalStockValueDifference = 0m)
    {
        if (!futureSleExists)
        {
            return 0m;
        }

        return isCancelled ? -cancelledOriginalStockValueDifference : entryStockValueDifference;
    }

    /// <summary>
    /// Shifts a future SLE's running quantity, stock value, valuation rate, and FIFO/LIFO queue in
    /// tandem until the full background repost runs per ERPNext PR #63525
    /// (<c>stock_ledger.py: set_value_shift_in_future_sle</c>).
    /// </summary>
    public static FutureSleValueShiftResult ApplyFutureSleValueShift(
        decimal existingQty,
        decimal existingStockValue,
        decimal existingValuationRate,
        decimal qtyShift,
        decimal valueShift,
        string? valuationMethod,
        bool hasSerialNo,
        bool hasBatchNo,
        string? existingStockQueue = null)
    {
        var newQty = existingQty + qtyShift;
        if (valueShift == 0m)
        {
            return new FutureSleValueShiftResult(newQty, existingStockValue, existingValuationRate, existingStockQueue);
        }

        var newValue = existingStockValue + valueShift;
        var newRate = newQty != 0m ? newValue / newQty : existingValuationRate;

        var newQueue = existingStockQueue;
        var isFifoOrLifo = string.Equals(valuationMethod?.Trim(), "FIFO", StringComparison.OrdinalIgnoreCase)
            || string.Equals(valuationMethod?.Trim(), "LIFO", StringComparison.OrdinalIgnoreCase);
        if (isFifoOrLifo && !hasSerialNo && !hasBatchNo)
        {
            newQueue = $"[[{newQty.ToString(CultureInfo.InvariantCulture)}, {newRate.ToString(CultureInfo.InvariantCulture)}]]";
        }

        return new FutureSleValueShiftResult(newQty, newValue, newRate, newQueue);
    }
}

public readonly record struct FutureSleValueShiftResult(
    decimal NewQty,
    decimal NewStockValue,
    decimal NewValuationRate,
    string? NewStockQueue);

public sealed record PostDeliveryBilledItemLink(
    Guid SalesInvoiceId,
    Guid? DeliveryNoteId,
    Guid? DeliveryNoteItemId,
    bool IsSubmitted);

public sealed record RepostPreviewCandidate(
    Guid ItemId,
    Guid WarehouseId,
    DateTime PostingDate,
    string? PendingRepostRef = null,
    string? BlockedReason = null);

public sealed record RepostPreviewPartition(
    IReadOnlyList<RepostPreviewCandidate> ToRepost,
    IReadOnlyList<RepostPreviewCandidate> Pending,
    IReadOnlyList<RepostPreviewCandidate> Blocked);
