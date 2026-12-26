using System;
using System.Collections.Generic;
using System.Linq;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Manufacturing.Entities;

/// <summary>
/// Job Card — tracks execution of a single operation within a Work Order.
/// Each WO operation gets one or more Job Cards (split by batch_size).
/// Maps to ERPNext manufacturing/doctype/job_card.
/// </summary>
public class JobCard : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    public Guid WorkOrderId { get; set; }
    public Guid OperationId { get; set; }

    /// <summary>
    /// BOM Operation row ID — disambiguates when the same Operation appears
    /// multiple times in a Work Order routing (e.g., "Assembly" at sequence 10 and 30).
    /// Per ERPNext PR #57387: resolved server-side via set_operation_id().
    /// </summary>
    public Guid? BomOperationId { get; set; }

    public Guid? WorkstationId { get; set; }
    public string? WorkstationType { get; set; }

    /// <summary>
    /// Semi-finished good item ID. When set, the JC produces this intermediate item
    /// instead of the WO's final production_item. Per gotcha #497/#813.
    /// </summary>
    public Guid? FinishedGoodItemId { get; set; }

    /// <summary>
    /// Semi-FG BOM override. When set, uses this BOM instead of the WO's main BOM.
    /// Per gotcha #813: `semi_fg_bom ?? bom_no` for correct sub-assembly resolution.
    /// </summary>
    public Guid? SemiFgBomId { get; set; }

    /// <summary>
    /// Whether this is a corrective Job Card (rework/repair operation).
    /// Corrective JCs skip material transfer validation.
    /// </summary>
    public bool IsCorrective { get; set; }

    /// <summary>
    /// On completion of the Job Card, split the consumed batch into one child batch per finished piece.
    /// Maps to ERPNext manufacturing/doctype/job_card/job_card.json (batch_split).
    /// </summary>
    public bool BatchSplit { get; set; }

    /// <summary>
    /// Weight per piece when batch splitting is enabled. Non-negative.
    /// Maps to ERPNext manufacturing/doctype/job_card/job_card.json (weight_per_piece).
    /// </summary>
    public decimal? WeightPerPiece { get; set; }

    public decimal ForQuantity { get; set; }
    public decimal CompletedQty { get; set; }
    public decimal TransferredQty { get; set; }
    public decimal RequestedQty { get; set; }
    public decimal PendingQty { get; set; }
    public decimal ProcessLossQty { get; set; }
    public decimal TotalTimeInMins { get; set; }
    public decimal HourRate { get; set; }

    public Guid? WipWarehouseId { get; set; }
    public int SequenceId { get; set; }

    public JobCardStatus Status { get; private set; } = JobCardStatus.Open;

    /// <summary>Planned operation time (from Routing).</summary>
    public decimal PlannedTimeInMins { get; set; }

    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }

    private readonly List<JobCardTimeLog> _timeLogs = new();
    public IReadOnlyList<JobCardTimeLog> TimeLogs => _timeLogs.AsReadOnly();

    private readonly List<JobCardSecondaryItem> _secondaryItems = new();
    public IReadOnlyList<JobCardSecondaryItem> SecondaryItems => _secondaryItems.AsReadOnly();

    protected JobCard() { }

    public JobCard(Guid id, Guid companyId, Guid workOrderId, Guid operationId,
        decimal forQuantity, int sequenceId, Guid? tenantId = null) : base(id)
    {
        CompanyId = companyId;
        WorkOrderId = workOrderId;
        OperationId = operationId;
        ForQuantity = forQuantity;
        SequenceId = sequenceId;
        TenantId = tenantId;
    }

    public void Start()
    {
        if (Status is not (JobCardStatus.Open or JobCardStatus.PartiallyTransferred or JobCardStatus.MaterialTransferred))
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = JobCardStatus.WorkInProgress;
        StartedAt ??= DateTime.UtcNow;
    }

    public void AddTimeLog(DateTime fromTime, DateTime toTime, decimal completedQty)
    {
        if (Status is JobCardStatus.Completed or JobCardStatus.Cancelled)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        if (toTime <= fromTime)
            throw new ArgumentException("To time must be after from time.");

        // Prevent negative completed quantity (ERPNext commit c30665fda7 / PR #48946)
        if (completedQty < 0)
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", nameof(completedQty));

        var timeInMins = (decimal)(toTime - fromTime).TotalMinutes;
        _timeLogs.Add(new JobCardTimeLog(Guid.NewGuid(), Id, fromTime, toTime, timeInMins, completedQty));
        TotalTimeInMins = GetWorkstationMinutes(_timeLogs);
        CompletedQty = _timeLogs.Sum(t => t.CompletedQty);

        if (Status is JobCardStatus.Open or JobCardStatus.PartiallyTransferred or JobCardStatus.MaterialTransferred)
            Status = JobCardStatus.WorkInProgress;

        ReleaseHoldIfNoQtyLeft();
    }

    /// <summary>
    /// True while completed + process loss quantity is still below the quantity to manufacture.
    /// Per ERPNext job_card.py has_qty_left_to_make (commit 3d254343f2).
    /// </summary>
    public bool HasQtyLeftToMake() =>
        Math.Round(CompletedQty + ProcessLossQty, 4) < Math.Round(ForQuantity, 4);

    /// <summary>
    /// Releases a paused (On Hold) card once it has no time logs or all quantity is made,
    /// so a finished card is never stranded On Hold. Per ERPNext job_card.py validate_on_hold
    /// (commit 3d254343f2). Status falls back to In Progress when time was logged, else Open.
    /// </summary>
    public void ReleaseHoldIfNoQtyLeft()
    {
        if (Status != JobCardStatus.OnHold)
            return;

        if (_timeLogs.Count > 0 && HasQtyLeftToMake())
            return;

        Status = _timeLogs.Count > 0 ? JobCardStatus.WorkInProgress : JobCardStatus.Open;
    }

    /// <summary>
    /// Starts a time log at the workstation (ERPNext PR #60595 / commit da8343617a, PR #59723 / commit 7b2ddd1007).
    /// </summary>
    public JobCardTimeLog StartTimeLog(DateTime fromTime)
    {
        if (Status is JobCardStatus.Completed or JobCardStatus.Cancelled)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        // Per ERPNext PR #70559: paused Job Card must be resumed instead of starting a new timer
        if (Status == JobCardStatus.OnHold)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", $"Job Card {Id} is paused. Resume it instead.");
        }

        if (_timeLogs.Any(tl => tl.FromTime != default && tl.ToTime == default))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Job Card {Id} already has an open time log.");
        }

        var effectiveFromTime = fromTime == default ? DateTime.UtcNow : fromTime;

        if (Status is JobCardStatus.Open or JobCardStatus.PartiallyTransferred or JobCardStatus.MaterialTransferred)
        {
            Status = JobCardStatus.WorkInProgress;
            StartedAt ??= effectiveFromTime;
        }

        var log = new JobCardTimeLog(Guid.NewGuid(), Id, effectiveFromTime, default, 0m, 0m);
        _timeLogs.Add(log);
        return log;
    }

    /// <summary>
    /// Completes open time logs and allocates completed quantity (ERPNext PR #60595 / commit da8343617a).
    /// Per ERPNext commits 09f429f616, ad669c8f48, and 21685f5bc1:
    /// Picks the cycle's time log (the open log started last by (FromTime, Idx)) before closing open logs,
    /// so the cycle's completed quantity goes on exactly that latest row.
    /// When toTime is default (no end time), updates only the latest time log's completed quantity.
    /// </summary>
    public void CompleteTimeLogs(DateTime toTime, decimal completedQty)
    {
        if (Status is JobCardStatus.Completed or JobCardStatus.Cancelled)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        if (completedQty < 0)
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", nameof(completedQty));

        if (toTime == default)
        {
            UpdateCycleTimeLogQty(completedQty);
            return;
        }

        // Pick the cycle's time log before any row is closed: the one started last among open logs
        var openLogs = _timeLogs.Where(tl => tl.ToTime == default).ToList();
        if (openLogs.Count > 0)
        {
            // Per ERPNext PR #67892 (job_card.py: make_time_log -> save runs validate_time_logs):
            // enforce From/To order and reject overlaps against already-closed time logs before mutating.
            var closedLogs = _timeLogs.Where(tl => tl.ToTime != default).ToList();
            foreach (var row in openLogs)
            {
                if (toTime < row.FromTime)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("fromTime", row.FromTime)
                        .WithData("toTime", toTime)
                        .WithData("detail", "To Time cannot be before From Time in Job Card time log.");
                }

                if (closedLogs.Any(existing => row.FromTime < existing.ToTime && existing.FromTime < toTime))
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("fromTime", row.FromTime)
                        .WithData("toTime", toTime)
                        .WithData("detail", "Time log overlaps with an existing time log on this Job Card.");
                }
            }

            var cycleLog = GetCycleTimeLog(closing: true);
            foreach (var row in openLogs)
            {
                row.ToTime = toTime;
                row.CompletedQty = ReferenceEquals(row, cycleLog) ? completedQty : 0m;
                row.TimeInMins = Math.Max(0m, (decimal)(toTime - row.FromTime).TotalMinutes);
            }
        }
        else
        {
            var fromTime = StartedAt ?? toTime.AddMinutes(-30);
            if (fromTime >= toTime) fromTime = toTime.AddMinutes(-1);
            var timeInMins = Math.Max(0m, (decimal)(toTime - fromTime).TotalMinutes);
            _timeLogs.Add(new JobCardTimeLog(Guid.NewGuid(), Id, fromTime, toTime, timeInMins, completedQty));
        }

        TotalTimeInMins = GetWorkstationMinutes(_timeLogs);
        CompletedQty = _timeLogs.Sum(t => t.CompletedQty);

        ReleaseHoldIfNoQtyLeft();
    }

    /// <summary>
    /// Updates the current cycle's time log quantity without closing the time log (ERPNext commit 09f429f616).
    /// </summary>
    public void UpdateCycleTimeLogQty(decimal completedQty)
    {
        if (completedQty < 0)
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", nameof(completedQty));

        var cycleLog = GetCycleTimeLog(closing: false);
        if (cycleLog == null)
            return;

        cycleLog.CompletedQty = completedQty;
        CompletedQty = _timeLogs.Sum(t => t.CompletedQty);
        ReleaseHoldIfNoQtyLeft();
    }

    private JobCardTimeLog? GetCycleTimeLog(bool closing)
    {
        var candidates = _timeLogs
            .Select((row, idx) => (row, idx))
            .Where(x => !(closing && x.row.ToTime != default))
            .ToList();

        if (candidates.Count == 0)
            return null;

        return candidates
            .OrderBy(x => x.row.FromTime)
            .ThenBy(x => x.idx)
            .Last()
            .row;
    }

    /// <summary>
    /// Computes total workstation minutes by merging overlapping intervals.
    /// Per ERPNext PR #60650 (commit f5ae5b18fa):
    /// When multiple operators work simultaneously on the same Job Card, the workstation
    /// time is counted once across the overlapping intervals rather than sum(time_logs).
    /// </summary>
    public static decimal GetWorkstationMinutes(IEnumerable<JobCardTimeLog> timeLogs)
    {
        var intervals = new List<(DateTime start, DateTime end)>();
        decimal extraMinutes = 0m;

        foreach (var row in timeLogs)
        {
            if (row.FromTime != default && row.ToTime != default && row.ToTime > row.FromTime)
            {
                intervals.Add((row.FromTime, row.ToTime));
            }
            else if (row.TimeInMins > 0)
            {
                extraMinutes += row.TimeInMins;
            }
        }

        if (intervals.Count == 0) return extraMinutes;

        intervals.Sort((a, b) => a.start.CompareTo(b.start));

        decimal mergedMinutes = 0m;
        DateTime? currentStart = null;
        DateTime? currentEnd = null;

        foreach (var (start, end) in intervals)
        {
            if (currentEnd.HasValue && start <= currentEnd.Value)
            {
                if (end > currentEnd.Value)
                {
                    currentEnd = end;
                }
                continue;
            }

            if (currentEnd.HasValue && currentStart.HasValue)
            {
                mergedMinutes += (decimal)(currentEnd.Value - currentStart.Value).TotalMinutes;
            }

            currentStart = start;
            currentEnd = end;
        }

        if (currentEnd.HasValue && currentStart.HasValue)
        {
            mergedMinutes += (decimal)(currentEnd.Value - currentStart.Value).TotalMinutes;
        }

        return Math.Round(mergedMinutes + extraMinutes, 2);
    }

    public void SetPendingQty(decimal pendingQty)
    {
        if (Status is JobCardStatus.Completed or JobCardStatus.Cancelled)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        if (pendingQty < 0)
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", nameof(pendingQty));

        var remainingQty = Math.Max(0m, ForQuantity - CompletedQty);
        if (pendingQty > 0 && pendingQty > remainingQty)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Pending Qty {pendingQty} cannot be more than the {remainingQty} left after the Total Completed Qty.");
        }

        PendingQty = pendingQty;
    }

    public void SetProcessLossQty(decimal processLossQty)
    {
        if (processLossQty < 0)
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", nameof(processLossQty));
        ProcessLossQty = processLossQty;
    }

    public JobCardSecondaryItem AddSecondaryItem(
        Guid itemId,
        string itemName,
        decimal stockQty,
        string stockUom,
        SecondaryItemType secondaryItemType,
        string? description = null,
        Guid? bomSecondaryItemId = null,
        int? idx = null)
    {
        if (stockQty < 0)
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", nameof(stockQty));

        var nextIdx = idx ?? (_secondaryItems.Count > 0 ? _secondaryItems.Max(i => i.Idx) + 1 : 1);
        var item = new JobCardSecondaryItem(
            Guid.NewGuid(),
            Id,
            itemId,
            itemName,
            stockQty,
            stockUom,
            secondaryItemType,
            description,
            bomSecondaryItemId,
            nextIdx,
            TenantId);

        _secondaryItems.Add(item);
        return item;
    }

    public void ClearSecondaryItems()
    {
        _secondaryItems.Clear();
    }

    /// <summary>
    /// Computes process loss quantity when completed quantity is less than for_quantity.
    /// Per ERPNext PR #59104 &amp; #58466: applies when completed_qty > 0 or process_loss_qty is already recorded,
    /// deducting both completed_qty and pending_qty from for_quantity.
    /// Per ERPNext PR #64153 (<c>job_card.py: set_process_loss</c>): when any sub-operation is not yet
    /// complete, preserves existing <see cref="ProcessLossQty"/> instead of booking pending sub-operation
    /// quantity as process loss.
    /// </summary>
    public void SetProcessLoss() => SetProcessLoss(hasPendingSubOperations: false);

    public void SetProcessLoss(bool hasPendingSubOperations)
    {
        if (hasPendingSubOperations)
        {
            return;
        }

        var shouldSet = CompletedQty > 0 || ProcessLossQty > 0;
        ProcessLossQty = 0m;
        if (shouldSet && ForQuantity > CompletedQty)
        {
            ProcessLossQty = Math.Max(0m, Math.Round(ForQuantity - CompletedQty - PendingQty, 4));
        }

        ReleaseHoldIfNoQtyLeft();
    }

    /// <summary>
    /// Returns true when any sub-operation status is not Complete/Completed per ERPNext PR #64153.
    /// </summary>
    public static bool HasPendingSubOperations(IEnumerable<string?>? subOperationStatuses)
    {
        if (subOperationStatuses == null)
        {
            return false;
        }

        foreach (var status in subOperationStatuses)
        {
            var trimmed = status?.Trim();
            if (!string.Equals(trimmed, "Complete", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(trimmed, "Completed", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public void Complete()
    {
        ReleaseHoldIfNoQtyLeft();
        if (Status is not (JobCardStatus.WorkInProgress or JobCardStatus.MaterialTransferred or JobCardStatus.PartiallyTransferred))
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        // Validate From Time and To Time are present on all time logs (ERPNext PR #47325 / commit 7499c25a3c)
        foreach (var row in _timeLogs)
        {
            if (row.FromTime == default || row.ToTime == default || row.ToTime <= row.FromTime)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "From Time and To Time fields are required and To Time must be after From Time.");
            }
        }

        SetProcessLoss();

        // Per ERPNext PR #59104: Completed, Process Loss or Pending Qty is required before submission
        if (CompletedQty <= 0 && ProcessLossQty <= 0 && PendingQty <= 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Completed, Process Loss or Pending Qty is required for Job Card {Id}, please start and complete the job card before submission.");
        }

        Status = JobCardStatus.Completed;
        CompletedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Updates status based on raw material transfer progress per ERPNext PR #56187.
    /// </summary>
    public void UpdateTransferStatus(bool allTransferred, bool anyTransferred)
    {
        if (Status is JobCardStatus.Completed or JobCardStatus.Cancelled or JobCardStatus.WorkInProgress or JobCardStatus.OnHold)
            return;

        if (allTransferred)
            Status = JobCardStatus.MaterialTransferred;
        else if (anyTransferred)
            Status = JobCardStatus.PartiallyTransferred;
        else
            Status = JobCardStatus.Open;
    }

    public void Hold()
    {
        if (Status != JobCardStatus.WorkInProgress)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        // Per ERPNext PR #62199 (commits 3d254343f2, f378114bf8):
        // Hold is only permitted if there is quantity left to make. Finished cards must not be put On Hold.
        if (!HasQtyLeftToMake())
            return;

        Status = JobCardStatus.OnHold;
    }

    public void Resume()
    {
        if (Status != JobCardStatus.OnHold)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        // Per ERPNext PR #70559: cannot resume while a time log is still open/running
        if (_timeLogs.Any(tl => tl.FromTime != default && tl.ToTime == default))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Job Card {Id} still has a running time log. Set its To Time, then resume.");
        }

        Status = JobCardStatus.WorkInProgress;
    }

    public void Cancel()
    {
        if (Status == JobCardStatus.Cancelled)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = JobCardStatus.Cancelled;
    }

    /// <summary>
    /// Determines whether any material on this Job Card is short-transferred per ERPNext PR #71141
    /// (<c>job_card.py: has_short_transferred_material</c>):
    /// an item blocks submission ONLY when it is below BOTH the card's Work Order share
    /// (<paramref name="itemsShortOfWorkOrderShare"/>) AND its card row's editable <c>RequiredQty</c>.
    /// Items in <paramref name="itemsShortOfWorkOrderShare"/> with no card row default to short.
    /// </summary>
    public static bool HasShortTransferredMaterial(
        IEnumerable<(Guid ItemId, decimal TransferredQty, decimal RequiredQty)> cardItems,
        IReadOnlySet<Guid> itemsShortOfWorkOrderShare,
        int precision = 4)
    {
        if (itemsShortOfWorkOrderShare == null || itemsShortOfWorkOrderShare.Count == 0)
            return false;

        var shortRows = new Dictionary<Guid, bool>();
        if (cardItems != null)
        {
            foreach (var row in cardItems)
            {
                var isShort = Math.Round(row.TransferredQty, precision, MidpointRounding.AwayFromZero)
                    < Math.Round(row.RequiredQty, precision, MidpointRounding.AwayFromZero);
                shortRows[row.ItemId] = shortRows.GetValueOrDefault(row.ItemId, false) || isShort;
            }
        }

        foreach (var itemId in itemsShortOfWorkOrderShare)
        {
            if (shortRows.GetValueOrDefault(itemId, true))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Computes precision-rounded completion dialog quantities per ERPNext PR #71079
    /// (<c>job_card.js: complete_job_card</c>) so floating/decimal subtraction noise never falsely
    /// flags completed, pending, or process-loss quantities as exceeding <paramref name="forQuantity"/>.
    /// </summary>
    public static (decimal RemainingAfterCompletedAndLoss, decimal MaxCompletedQty, decimal DerivedProcessLossQty)
        ComputeRoundedCompletionQuantities(
            decimal forQuantity,
            decimal completedQty,
            decimal pendingQty,
            decimal processLossQty,
            int precision = 4)
    {
        var remaining = Math.Round(forQuantity - completedQty - processLossQty, precision, MidpointRounding.AwayFromZero);
        var maxCompleted = Math.Round(forQuantity - processLossQty, precision, MidpointRounding.AwayFromZero);
        var derivedLoss = Math.Round(forQuantity - completedQty - pendingQty, precision, MidpointRounding.AwayFromZero);
        return (remaining, maxCompleted, derivedLoss);
    }

    /// <summary>
    /// Clips Job Card time logs to <c>[rangeStart, rangeEnd]</c> and computes workstation minutes
    /// using the union of overlapping intervals so parallel operators count once
    /// per ERPNext PR #67887 (<c>cost_of_poor_quality_report.py: clip_to_date_range</c>).
    /// </summary>
    public static (decimal TotalMinutes, decimal OperatingCost) ClipTimeLogsAndCalculateWorkstationCost(
        IEnumerable<(DateTime FromTime, DateTime ToTime)>? timeLogs,
        decimal hourRate,
        DateTime? rangeStart = null,
        DateTime? rangeEnd = null)
    {
        if (timeLogs == null)
        {
            return (0m, 0m);
        }

        var clipped = new List<(DateTime Start, DateTime End)>();
        foreach (var log in timeLogs)
        {
            var start = rangeStart.HasValue && rangeStart.Value > log.FromTime ? rangeStart.Value : log.FromTime;
            var end = rangeEnd.HasValue && rangeEnd.Value < log.ToTime ? rangeEnd.Value : log.ToTime;
            if (start < end)
            {
                clipped.Add((start, end));
            }
        }

        if (clipped.Count == 0)
        {
            return (0m, 0m);
        }

        clipped.Sort((a, b) => a.Start.CompareTo(b.Start));
        var mergedMinutes = 0m;
        var curStart = clipped[0].Start;
        var curEnd = clipped[0].End;

        for (var i = 1; i < clipped.Count; i++)
        {
            if (clipped[i].Start <= curEnd)
            {
                if (clipped[i].End > curEnd)
                {
                    curEnd = clipped[i].End;
                }
            }
            else
            {
                mergedMinutes += (decimal)(curEnd - curStart).TotalMinutes;
                curStart = clipped[i].Start;
                curEnd = clipped[i].End;
            }
        }

        mergedMinutes += (decimal)(curEnd - curStart).TotalMinutes;
        var roundedMinutes = Math.Round(mergedMinutes, 2, MidpointRounding.AwayFromZero);
        var operatingCost = hourRate * mergedMinutes / 60m;
        return (roundedMinutes, operatingCost);
    }

    /// <summary>
    /// Resolves the item produced (and inspected) by this Job Card per ERPNext PR #72269
    /// (<c>JobCard.produced_item</c>): the semi-finished good when set, otherwise the Work Order's production item.
    /// </summary>
    public Guid ResolveProducedItemId(Guid workOrderItemId) => FinishedGoodItemId ?? workOrderItemId;

    /// <summary>
    /// Refuses a Job Card material transfer return whose <paramref name="fgCompletedQty"/> exceeds
    /// the finished-good quantity covered by its returned components per ERPNext PR #71765
    /// (<c>MaterialTransferForManufactureStockEntry.validate_returned_fg_qty_within_components</c>):
    /// <c>coveredQty = Round(max(jobCardTransferredQty * returnedStockQty / itemTransferredQty), precision)</c>.
    /// </summary>
    public static void ValidateReturnedFgQtyWithinComponents(
        decimal fgCompletedQty,
        decimal jobCardTransferredQty,
        IEnumerable<(Guid JobCardItemId, decimal ReturnedQty, decimal ConversionFactor)>? returnRows,
        IReadOnlyDictionary<Guid, decimal>? jobCardItemTransferredQtyById,
        int precision = 4)
    {
        if (returnRows == null || jobCardItemTransferredQtyById == null || jobCardItemTransferredQtyById.Count == 0)
        {
            return;
        }

        var returnedStockByItem = new Dictionary<Guid, decimal>();
        foreach (var row in returnRows)
        {
            if (jobCardItemTransferredQtyById.TryGetValue(row.JobCardItemId, out var itemTransferred)
                && itemTransferred > 0m)
            {
                var factor = row.ConversionFactor > 0m ? row.ConversionFactor : 1m;
                returnedStockByItem[row.JobCardItemId] =
                    returnedStockByItem.GetValueOrDefault(row.JobCardItemId, 0m) + (row.ReturnedQty * factor);
            }
        }

        if (returnedStockByItem.Count == 0)
        {
            return;
        }

        var coveredQty = Math.Round(
            returnedStockByItem.Max(kv => jobCardTransferredQty * kv.Value / jobCardItemTransferredQtyById[kv.Key]),
            precision,
            MidpointRounding.AwayFromZero);

        var requestedFg = Math.Round(fgCompletedQty, precision, MidpointRounding.AwayFromZero);
        if (requestedFg > coveredQty)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("fgCompletedQty", requestedFg)
                .WithData("coveredQty", coveredQty)
                .WithData("detail",
                    $"Finished Good Quantity {requestedFg} is more than the {coveredQty} that the returned components cover. Set it to {coveredQty} or less.");
        }
    }

    /// <summary>
    /// Returns true only when a time log has been started (<c>FromTime != default</c>) and not yet
    /// stopped (<c>ToTime == default</c>) per ERPNext PR #71764 (<c>JobCard.has_open_time_log</c>).
    /// </summary>
    public bool HasOpenTimeLog => _timeLogs.Any(tl => tl.FromTime != default && tl.ToTime == default);

    /// <summary>
    /// Refuses completing a Job Card with an <c>endTime</c> when the card has sub-operations and no
    /// running time log per ERPNext PR #71764 (<c>JobCard.validate_sub_operation_has_open_time_log</c>),
    /// preventing completed quantity from being silently added onto another sub-operation's latest log.
    /// </summary>
    public void ValidateSubOperationCompletionHasOpenTimeLog(bool hasEndTime, bool hasSubOperations)
    {
        if (!hasEndTime || !hasSubOperations || HasOpenTimeLog)
        {
            return;
        }

        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
            .WithData("jobCardId", Id)
            .WithData("detail",
                $"Job Card {Id} has no running time log. Start the job, or add a time log with a From Time, then complete it.");
    }

    /// <summary>
    /// Computes the updated <c>CompletedQty</c> for an end-time completion when no time log is currently
    /// open per ERPNext PR #71764 (<c>JobCard.get_completion_qty</c>):
    /// adds <paramref name="cycleQty"/> onto the latest time log's existing <c>CompletedQty</c> so
    /// earlier cycles are preserved rather than overwritten.
    /// </summary>
    public decimal ResolveEndTimeCompletionQty(bool hasEndTime, decimal cycleQty, int precision = 4)
    {
        if (!hasEndTime || _timeLogs.Count == 0)
        {
            return Math.Round(cycleQty, precision, MidpointRounding.AwayFromZero);
        }

        var latest = _timeLogs[^1];
        return Math.Round(latest.CompletedQty + cycleQty, precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Validates and rounds Complete Job dialog quantities (<c>CompletedQty</c>, <c>PendingQty</c>,
    /// <c>ProcessLossQty</c>) at <paramref name="qtyPrecision"/> per ERPNext PR #71079
    /// (<c>job_card.js: complete_job_card</c>), preventing floating-point subtraction drift from
    /// raising false over-completion or negative-remaining errors.
    /// </summary>
    public static (decimal CompletedQty, decimal PendingQty, decimal ProcessLossQty)
        ValidateCompleteJobDialogQuantities(
            decimal forQuantity,
            decimal completedQty,
            decimal pendingQty,
            decimal processLossQty,
            int qtyPrecision = 4)
    {
        var maxCompleted = Math.Round(forQuantity - processLossQty, qtyPrecision, MidpointRounding.AwayFromZero);
        var remainingAfterLoss = Math.Round(forQuantity - completedQty - processLossQty, qtyPrecision, MidpointRounding.AwayFromZero);
        if (remainingAfterLoss < 0m)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("maxCompletedQty", maxCompleted)
                .WithData("detail", $"Completed Quantity cannot be greater than {maxCompleted}.");
        }

        var maxPending = Math.Round(forQuantity - completedQty, qtyPrecision, MidpointRounding.AwayFromZero);
        var derivedLoss = Math.Round(forQuantity - completedQty - pendingQty, qtyPrecision, MidpointRounding.AwayFromZero);
        if (derivedLoss < 0m)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("maxPendingQty", maxPending)
                .WithData("detail", $"Pending Quantity cannot be greater than {maxPending}.");
        }

        return (
            Math.Round(completedQty, qtyPrecision, MidpointRounding.AwayFromZero),
            Math.Round(pendingQty, qtyPrecision, MidpointRounding.AwayFromZero),
            Math.Round(processLossQty, qtyPrecision, MidpointRounding.AwayFromZero));
    }

    /// <summary>
    /// Determines whether a Job Card should update its Work Order's produced/operation quantity
    /// per ERPNext PR #71685 (<c>JobCard.update_work_order_qty</c>):
    /// when a Work Order tracks semi-finished goods and the card has no <c>SemiFgBom</c>, skip updating
    /// final Work Order qty if the card's <paramref name="finishedGoodItemId"/> differs from the Work Order's
    /// <paramref name="workOrderProductionItemId"/>.
    /// </summary>
    public static bool ShouldUpdateWorkOrderFinalQty(
        bool hasSemiFgBom,
        bool trackSemiFinishedGoods,
        Guid? finishedGoodItemId,
        Guid? workOrderProductionItemId)
    {
        if (!hasSemiFgBom && trackSemiFinishedGoods && finishedGoodItemId != workOrderProductionItemId)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Returns candidate workstations for auto-scheduling / reassignment, guaranteeing the Job Card's
    /// own <paramref name="primaryWorkstation"/> is included first when absent from the workstation type's
    /// list per ERPNext PR #71685 (<c>JobCard.get_alternative_workstations</c>).
    /// </summary>
    public static IReadOnlyList<string> GetAlternativeWorkstations(
        string? primaryWorkstation,
        IEnumerable<string>? typeWorkstations)
    {
        var list = (typeWorkstations ?? Enumerable.Empty<string>())
            .Where(w => !string.IsNullOrWhiteSpace(w))
            .Select(w => w.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (!string.IsNullOrWhiteSpace(primaryWorkstation)
            && !list.Contains(primaryWorkstation.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            list.Insert(0, primaryWorkstation.Trim());
        }

        return list;
    }

    /// <summary>
    /// Finds workstations with remaining capacity at <paramref name="fromTime"/> across BOTH active
    /// time logs (treating open <c>ToTime == null</c> as still running) and scheduled slots per ERPNext
    /// PR #71685 (<c>JobCard.get_workstations_free_at</c>).
    /// </summary>
    public static HashSet<string> GetWorkstationsFreeAt(
        DateTime fromTime,
        IEnumerable<string> candidateWorkstations,
        IReadOnlyDictionary<string, int> capacityByWorkstation,
        IEnumerable<(string Workstation, DateTime FromTime, DateTime? ToTime)>? occupiedSlots)
    {
        var free = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var slotsByWs = (occupiedSlots ?? Enumerable.Empty<(string, DateTime, DateTime?)>())
            .GroupBy(s => s.Workstation, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        foreach (var ws in candidateWorkstations.Where(w => !string.IsNullOrWhiteSpace(w)))
        {
            var trimmed = ws.Trim();
            var capacity = capacityByWorkstation.TryGetValue(trimmed, out var cap) && cap > 0 ? cap : 1;
            var overlappingCount = 0;

            if (slotsByWs.TryGetValue(trimmed, out var slots))
            {
                foreach (var slot in slots)
                {
                    var end = slot.ToTime ?? DateTime.MaxValue;
                    if (slot.FromTime <= fromTime && fromTime < end)
                    {
                        overlappingCount++;
                    }
                }
            }

            if (overlappingCount < capacity)
            {
                free.Add(trimmed);
            }
        }

        return free;
    }

    /// <summary>
    /// Determines whether <c>ExpectedStartDate</c> and <c>ExpectedEndDate</c> are read-only on a Job Card
    /// per ERPNext PR #71811 (<c>job_card.json: read_only_depends_on</c>): dates are locked whenever
    /// scheduled time logs exist so capacity-planned schedules cannot be overwritten manually.
    /// </summary>
    public static bool AreExpectedDatesReadOnly(int scheduledTimeLogCount) => scheduledTimeLogCount > 0;

    /// <summary>
    /// Determines whether dragging a dependency in Gantt should cascade-reschedule a waiting Task
    /// per ERPNext PR #71811 (<c>task_calendar.js: gantt_moves_waiting</c>):
    /// only <c>Open</c>, <c>Working</c>, or <c>Overdue</c> tasks in the same project move.
    /// </summary>
    public static bool ShouldGanttMoveWaitingTask(string? taskStatus, Guid? taskProjectId, Guid? waitsForProjectId)
    {
        var normalized = taskStatus?.Trim() ?? string.Empty;
        var isMovableStatus = string.Equals(normalized, "Open", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "Working", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "Overdue", StringComparison.OrdinalIgnoreCase);

        return isMovableStatus && taskProjectId == waitsForProjectId;
    }

    /// <summary>
    /// Computes remaining quantity left to manufacture on a Job Card per ERPNext PR #71131
    /// (<c>JobCard.qty_left_to_manufacture</c>): <c>qtyToProduce - manufacturedQty - consumedProcessLoss</c>.
    /// </summary>
    public static decimal GetQtyLeftToManufacture(
        decimal qtyToProduce,
        decimal manufacturedQty,
        decimal consumedProcessLoss)
    {
        return qtyToProduce - manufacturedQty - consumedProcessLoss;
    }

    /// <summary>
    /// Computes unbooked process loss quantity on a Job Card per ERPNext PR #71131
    /// (<c>JobCard.unbooked_process_loss_qty</c>): <c>max(processLossQty - consumedProcessLoss, 0)</c>.
    /// </summary>
    public static decimal GetUnbookedProcessLossQty(
        decimal processLossQty,
        decimal consumedProcessLoss)
    {
        return Math.Max(processLossQty - consumedProcessLoss, 0m);
    }

    /// <summary>
    /// Computes <c>(ActualStartDate, ActualEndDate)</c> from Job Card time logs per ERPNext PR #62862
    /// (<c>job_card.py: set_expected_and_actual_time</c>): clears both dates to <c>null</c> when
    /// no time logs remain instead of leaving stale actual timestamps behind.
    /// </summary>
    public static (DateTime? ActualStartDate, DateTime? ActualEndDate) ResolveActualDatesFromTimeLogs(
        IEnumerable<(DateTime? FromTime, DateTime? ToTime)>? timeLogs)
    {
        if (timeLogs == null)
        {
            return (null, null);
        }

        DateTime? minFrom = null;
        DateTime? maxTo = null;
        var hasAny = false;

        foreach (var (fromTime, toTime) in timeLogs)
        {
            hasAny = true;
            if (fromTime.HasValue && (!minFrom.HasValue || fromTime.Value < minFrom.Value))
            {
                minFrom = fromTime.Value;
            }
            if (toTime.HasValue && (!maxTo.HasValue || toTime.Value > maxTo.Value))
            {
                maxTo = toTime.Value;
            }
        }

        return hasAny ? (minFrom, maxTo) : (null, null);
    }

    /// <summary>
    /// Computes the Workstation's effective operational status from all draft non-completed Job Cards
    /// on that workstation plus the current card's in-memory status per ERPNext PR #61589
    /// (<c>job_card.py: update_workstation_status</c>):
    /// <c>"Production"</c> if any card is <c>WorkInProgress</c>, else <c>"Idle"</c> if any is <c>OnHold</c>,
    /// else <c>"Off"</c>.
    /// </summary>
    public static string ResolveWorkstationStatusFromJobCards(
        Guid currentJobCardId,
        bool currentJobCardIsDraft,
        JobCardStatus currentJobCardStatus,
        IEnumerable<(Guid JobCardId, JobCardStatus Status)>? otherDraftNonCompletedCards)
    {
        var statuses = new HashSet<JobCardStatus>();
        if (otherDraftNonCompletedCards != null)
        {
            foreach (var (cardId, status) in otherDraftNonCompletedCards)
            {
                if (cardId != currentJobCardId && status != JobCardStatus.Completed)
                {
                    statuses.Add(status);
                }
            }
        }

        if (currentJobCardIsDraft && currentJobCardStatus != JobCardStatus.Completed)
        {
            statuses.Add(currentJobCardStatus);
        }

        if (statuses.Contains(JobCardStatus.WorkInProgress))
        {
            return "Production";
        }

        if (statuses.Contains(JobCardStatus.OnHold))
        {
            return "Idle";
        }

        return "Off";
    }

    /// <summary>
    /// Returns true when <paramref name="accountedQty"/> exceeds <paramref name="forQuantity"/>
    /// but remains within the configured Work Order overproduction percentage per ERPNext PR #72741
    /// (<c>JobCard.is_within_overproduction</c>):
    /// disallowed when tracking semi-finished goods or when any <paramref name="pendingQty"/> or
    /// <paramref name="processLossQty"/> is recorded.
    /// </summary>
    public static bool IsWithinOverproduction(
        decimal accountedQty,
        decimal forQuantity,
        decimal pendingQty,
        decimal processLossQty,
        decimal overproductionPercentage,
        bool trackSemiFinishedGoods = false,
        int precision = 4)
    {
        if (trackSemiFinishedGoods || pendingQty != 0m || processLossQty != 0m || overproductionPercentage <= 0m)
        {
            return false;
        }

        var roundedAccounted = Math.Round(accountedQty, precision, MidpointRounding.AwayFromZero);
        var roundedForQty = Math.Round(forQuantity, precision, MidpointRounding.AwayFromZero);
        var allowed = Math.Round(forQuantity + (forQuantity * overproductionPercentage / 100m), precision, MidpointRounding.AwayFromZero);
        return roundedForQty < roundedAccounted && roundedAccounted <= allowed;
    }

    /// <summary>
    /// Validates that <c>CompletedQty + ProcessLossQty + PendingQty</c> equals <c>ForQuantity</c>,
    /// or stays within allowed overproduction when <c>ProcessLossQty == 0</c> and <c>PendingQty == 0</c>
    /// per ERPNext PR #72741 (<c>JobCard.validate_for_qty</c>).
    /// </summary>
    public void ValidateAccountedQuantities(
        decimal overproductionPercentage = 0m,
        bool trackSemiFinishedGoods = false,
        int precision = 4)
    {
        if (ForQuantity <= 0m)
        {
            return;
        }

        var accountedQty = Math.Round(CompletedQty + ProcessLossQty + PendingQty, precision, MidpointRounding.AwayFromZero);
        var targetQty = Math.Round(ForQuantity, precision, MidpointRounding.AwayFromZero);
        if (accountedQty == targetQty)
        {
            return;
        }

        if (IsWithinOverproduction(accountedQty, ForQuantity, PendingQty, ProcessLossQty, overproductionPercentage, trackSemiFinishedGoods, precision))
        {
            return;
        }

        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
            .WithData("completedQty", CompletedQty)
            .WithData("processLossQty", ProcessLossQty)
            .WithData("pendingQty", PendingQty)
            .WithData("forQuantity", ForQuantity)
            .WithData("detail", $"Total Completed Qty ({CompletedQty}), Process Loss Qty ({ProcessLossQty}) and Pending Qty ({PendingQty}) must add up to the Qty to Manufacture ({ForQuantity}).");
    }

    /// <summary>
    /// Applies a Job Card completion cycle while preserving completed and lost quantities from
    /// earlier cycles per ERPNext PR #64082 (<c>job_card.py: complete_job_card</c> / <c>set_for_quantity</c>):
    /// - When <paramref name="cycleForQuantity"/> is positive, sets
    ///   <c>ForQuantity = Round(CompletedQty + ProcessLossQty + cycleForQuantity, precision)</c>
    ///   before updating this cycle's quantities.
    /// - Accumulates <c>ProcessLossQty += cycleProcessLossQty</c> rather than overwriting earlier cycles.
    /// - Accumulates <c>CompletedQty += cycleCompletedQty</c> and sets <c>PendingQty = cyclePendingQty</c>.
    /// </summary>
    public void ApplyCycleCompletion(
        decimal cycleCompletedQty,
        decimal cycleProcessLossQty,
        decimal cyclePendingQty,
        decimal? cycleForQuantity = null,
        int precision = 4)
    {
        if (cycleCompletedQty < 0m || cycleProcessLossQty < 0m || cyclePendingQty < 0m)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("detail", "Completion quantities cannot be negative.");
        }

        if (cycleForQuantity.HasValue && cycleForQuantity.Value > 0m)
        {
            ForQuantity = Math.Round(CompletedQty + ProcessLossQty + cycleForQuantity.Value, precision, MidpointRounding.AwayFromZero);
        }

        PendingQty = cyclePendingQty;
        ProcessLossQty = Math.Round(ProcessLossQty + cycleProcessLossQty, precision, MidpointRounding.AwayFromZero);
        CompletedQty = Math.Round(CompletedQty + cycleCompletedQty, precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Computes the remaining finished-good quantity to order when creating a Subcontracting Purchase
    /// Order from a Job Card per ERPNext PR #71989 (<c>job_card/mapper.py: make_subcontracting_po /
    /// get_qty_to_receive</c>):
    /// subtracts both <paramref name="manufacturedQty"/> AND finished-good qty still open to receive on
    /// non-cancelled, non-closed Purchase Order rows linked to the Job Card (treating a closed
    /// Subcontracting Order as settled for its full ordered qty and an open submitted SCO as settled for
    /// its received qty). Throws when <c>pendingQty &lt;= 0</c>.
    /// </summary>
    public static decimal CalculatePendingSubcontractingPoQty(
        string jobCardName,
        decimal forQuantity,
        decimal manufacturedQty,
        IEnumerable<JobCardSubcontractPoLineSnapshot>? openPoLines,
        int precision = 4)
    {
        decimal qtyToReceive = 0m;
        if (openPoLines != null)
        {
            foreach (var line in openPoLines)
            {
                if (line.IsCancelled || line.IsPoClosed || line.IsRowClosed)
                {
                    continue;
                }

                var settled = line.IsScoClosed ? line.ScoOrderedQty : line.ScoReceivedQty;
                qtyToReceive += Math.Max(line.FgItemQty - settled, 0m);
            }
        }

        var pendingQty = Math.Round(forQuantity - manufacturedQty - qtyToReceive, precision, MidpointRounding.AwayFromZero);
        if (pendingQty <= 0m)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("jobCard", jobCardName)
                .WithData("pendingQty", pendingQty)
                .WithData("detail", $"Purchase Orders already cover the full qty of Job Card {jobCardName}.");
        }

        return pendingQty;
    }

    /// <summary>
    /// Computes the remaining quantity available to this Job Card from previous operations per ERPNext PR #62583
    /// (<c>job_card.py: get_available_qty_from_previous_operations</c>): includes previously booked
    /// <paramref name="priorSubmittedProcessLossQty"/> in used input when not tracking semi-finished goods.
    /// </summary>
    public static decimal CalculateAvailableQtyFromPreviousOperations(
        decimal minPreviousCompletedQty,
        decimal priorSubmittedCompletedQty,
        decimal priorSubmittedProcessLossQty,
        decimal currentCardCompletedQty,
        bool trackSemiFinishedGoods = false,
        int precision = 4)
    {
        var usedQty = trackSemiFinishedGoods
            ? priorSubmittedCompletedQty + currentCardCompletedQty
            : priorSubmittedCompletedQty + priorSubmittedProcessLossQty + currentCardCompletedQty;

        return Math.Round(minPreviousCompletedQty - usedQty, precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Validates that <c>CompletedQty + ProcessLossQty</c> of this operation (across submitted Job Cards
    /// plus this card) does not exceed what the bottleneck previous operation completed per ERPNext PR #62583
    /// (<c>job_card.py: validate_input_from_previous_operations</c>).
    /// </summary>
    public static void ValidateInputFromPreviousOperations(
        string jobCardName,
        string operationName,
        decimal forQuantity,
        decimal currentCardCompletedQty,
        decimal currentCardProcessLossQty,
        decimal priorSubmittedCompletedQty,
        decimal priorSubmittedProcessLossQty,
        IEnumerable<(string OperationName, decimal CompletedQty)>? previousOperations,
        bool isCorrectiveJobCard = false,
        bool trackSemiFinishedGoods = false,
        int sequenceId = 1,
        int precision = 4)
    {
        if (isCorrectiveJobCard || trackSemiFinishedGoods || sequenceId <= 0 || previousOperations == null)
        {
            return;
        }

        var prevList = previousOperations.ToList();
        if (prevList.Count == 0)
        {
            return;
        }

        var bottleneck = prevList.OrderBy(p => p.CompletedQty).First();
        var inputQty = Math.Round(
            priorSubmittedCompletedQty + priorSubmittedProcessLossQty + currentCardCompletedQty + currentCardProcessLossQty,
            precision,
            MidpointRounding.AwayFromZero);
        var prevCompleted = Math.Round(bottleneck.CompletedQty, precision, MidpointRounding.AwayFromZero);

        if (inputQty <= prevCompleted)
        {
            return;
        }

        var suggestedForQty = Math.Round(forQuantity - inputQty + prevCompleted, precision, MidpointRounding.AwayFromZero);
        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
            .WithData("jobCard", jobCardName)
            .WithData("operation", operationName)
            .WithData("previousOperation", bottleneck.OperationName)
            .WithData("suggestedForQuantity", suggestedForQty)
            .WithData("detail", $"Job Card {jobCardName}: Completed Qty and Process Loss of operation {operationName} add up to {inputQty}, but the previous operation {bottleneck.OperationName} completed only {prevCompleted}. Reduce For Quantity to {suggestedForQty}.");
    }

    /// <summary>
    /// Rejects incoming Material Request quantities that exceed a Job Card item's remaining required
    /// quantity (<c>requiredQty - alreadyRequestedQty</c>) per ERPNext PR #63248
    /// (<c>job_card.py: validate_incoming_material_demand</c> &amp; <c>material_request.py: before_submit</c>).
    /// </summary>
    public static void ValidateIncomingMaterialRequestDemand(
        string jobCardName,
        IEnumerable<(Guid JobCardItemId, string ItemCode, string StockUom, decimal RequiredQty)>? jobCardItems,
        IReadOnlyDictionary<Guid, decimal>? alreadyRequestedStockQtyByItemId,
        IEnumerable<(Guid JobCardItemId, decimal StockQty)>? incomingRequestItems,
        int precision = 4)
    {
        if (jobCardItems == null || incomingRequestItems == null)
        {
            return;
        }

        var incomingByItem = new Dictionary<Guid, decimal>();
        foreach (var row in incomingRequestItems)
        {
            incomingByItem[row.JobCardItemId] = incomingByItem.GetValueOrDefault(row.JobCardItemId) + row.StockQty;
        }

        foreach (var item in jobCardItems)
        {
            if (!incomingByItem.TryGetValue(item.JobCardItemId, out var incomingQty))
            {
                continue;
            }

            var requested = alreadyRequestedStockQtyByItemId != null
                && alreadyRequestedStockQtyByItemId.TryGetValue(item.JobCardItemId, out var req)
                ? req
                : 0m;
            var pending = item.RequiredQty - requested;
            if (Math.Round(incomingQty - pending, precision, MidpointRounding.AwayFromZero) > 0m)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("jobCard", jobCardName)
                    .WithData("itemCode", item.ItemCode)
                    .WithData("pendingQty", Math.Max(pending, 0m))
                    .WithData("detail", $"Only {Math.Max(pending, 0m)} {item.StockUom} of {item.ItemCode} is pending to request in Job Card {jobCardName}.");
            }
        }
    }

    /// <summary>
    /// Sums Job Card transferred or consumed material quantities from submitted Stock Entry rows
    /// in stock UOM (<c>TransferQty</c>, not transaction-UOM <c>Qty</c>) per ERPNext PR #63134
    /// (<c>job_card.py: get_transferred_qty / get_consumed_qty</c>).
    /// </summary>
    public static decimal SumJobCardStockEntryTransferQty(
        IEnumerable<(bool IsSubmitted, string Purpose, Guid? JobCardItemId, decimal Qty, decimal TransferQty)>? stockEntryItems,
        Guid targetJobCardItemId,
        string expectedPurpose)
    {
        if (stockEntryItems == null || targetJobCardItemId == Guid.Empty || string.IsNullOrWhiteSpace(expectedPurpose))
        {
            return 0m;
        }

        var normalizedPurpose = expectedPurpose.Trim();
        decimal total = 0m;
        foreach (var row in stockEntryItems)
        {
            if (row.IsSubmitted
                && row.JobCardItemId == targetJobCardItemId
                && string.Equals(row.Purpose?.Trim(), normalizedPurpose, StringComparison.OrdinalIgnoreCase))
            {
                total += row.TransferQty;
            }
        }

        return total;
    }
}

public readonly record struct JobCardSubcontractPoLineSnapshot(
    decimal FgItemQty,
    decimal ScoOrderedQty = 0m,
    decimal ScoReceivedQty = 0m,
    bool IsScoClosed = false,
    bool IsPoClosed = false,
    bool IsRowClosed = false,
    bool IsCancelled = false);

public class JobCardTimeLog : FullAuditedEntity<Guid>
{
    public Guid JobCardId { get; set; }
    public DateTime FromTime { get; set; }
    public DateTime ToTime { get; set; }
    public decimal TimeInMins { get; set; }
    public decimal CompletedQty { get; set; }

    protected JobCardTimeLog() { }

    public JobCardTimeLog(Guid id, Guid jobCardId, DateTime fromTime, DateTime toTime,
        decimal timeInMins, decimal completedQty) : base(id)
    {
        // Prevent negative values (ERPNext PR #48946 / #48948)
        if (timeInMins < 0)
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", nameof(timeInMins));

        if (completedQty < 0)
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", nameof(completedQty));

        JobCardId = jobCardId;
        FromTime = fromTime;
        ToTime = toTime;
        TimeInMins = timeInMins;
        CompletedQty = completedQty;
    }
}
