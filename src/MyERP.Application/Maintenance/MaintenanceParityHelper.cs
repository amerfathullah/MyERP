using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using MyERP.Inventory.Entities;
using MyERP.Maintenance.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Entities;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Maintenance;

/// <summary>
/// ERPNext maintenance rules shared by the Maintenance Schedule and Maintenance Visit services.
/// </summary>
internal static class MaintenanceParityHelper
{
    public static async Task ValidateNoDuplicateSubmittedScheduleForSalesOrderAsync(
        IRepository<MaintenanceSchedule, Guid> scheduleRepo,
        Guid? salesOrderId,
        Guid? excludeScheduleId = null)
    {
        if (!salesOrderId.HasValue || salesOrderId.Value == Guid.Empty)
        {
            return;
        }

        var query = await scheduleRepo.GetQueryableAsync();
        if (query == null)
        {
            return;
        }

        var duplicate = query.FirstOrDefault(s =>
            s.SalesOrderId == salesOrderId.Value
            && s.Status == MaintenanceScheduleStatus.Submitted
            && (!excludeScheduleId.HasValue || s.Id != excludeScheduleId.Value));

        if (duplicate != null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"A submitted Maintenance Schedule ({MaintenanceScheduleAppService.GetScheduleNumber(duplicate.Id)}) already exists for this Sales Order.");
        }
    }

    /// <summary>
    /// Validates every item row's Serial No on Maintenance Schedule submit and updates SerialNo.AmcExpiryDate
    /// per ERPNext maintenance_schedule.py (validate_serial_no + update_amc_date).
    /// Returns a non-blocking ownership warning when a serial was sold to a different customer.
    /// </summary>
    public static async Task<string?> ValidateAndApplySerialNosOnScheduleSubmitAsync(
        IRepository<SerialNo, Guid>? serialNoRepo,
        MaintenanceSchedule schedule)
    {
        if (serialNoRepo == null)
        {
            return null;
        }

        var warnings = new List<string>();
        foreach (var item in schedule.Items.Where(i => i.SerialNoId.HasValue).OrderBy(i => i.RowNo))
        {
            var serial = await serialNoRepo.FindAsync(item.SerialNoId!.Value);
            if (serial == null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.SerialNoNotFound)
                    .WithData("detail", $"Row {item.RowNo}: selected Serial No no longer exists. Please select it again.");
            }

            var warning = MaintenanceSchedule.ValidateSerialNoForSchedule(
                serial.SerialNumber,
                serial.ItemId,
                serial.WarehouseId,
                serial.CustomerId,
                serial.WarrantyExpiryDate,
                serial.AmcExpiryDate,
                item.ItemId,
                schedule.CustomerId,
                item.StartDate);
            if (warning != null)
            {
                warnings.Add(warning);
            }

            serial.AmcExpiryDate = item.EndDate.Date;
            serial.UpdateMaintenanceStatus();
            await serialNoRepo.UpdateAsync(serial);
        }

        return warnings.Count > 0 ? string.Join(" ", warnings) : null;
    }

    /// <summary>
    /// Restores SerialNo.AmcExpiryDate for every item row when cancelling a Maintenance Schedule per ERPNext
    /// maintenance_schedule.py (on_cancel + get_other_amc_expiry_dates).
    /// </summary>
    public static async Task RestoreSerialNoAmcOnScheduleCancelAsync(
        IRepository<SerialNo, Guid>? serialNoRepo,
        IRepository<MaintenanceSchedule, Guid> scheduleRepo,
        MaintenanceSchedule schedule)
    {
        if (serialNoRepo == null)
        {
            return;
        }

        // A serial may be on several rows with consecutive dates; the last end date is the one in force.
        var endDates = schedule.Items
            .Where(i => i.SerialNoId.HasValue)
            .GroupBy(i => i.SerialNoId!.Value)
            .ToDictionary(g => g.Key, g => g.Max(i => i.EndDate.Date));

        foreach (var (serialNoId, endDate) in endDates)
        {
            var serial = await serialNoRepo.FindAsync(serialNoId);
            if (serial == null || !serial.AmcExpiryDate.HasValue || serial.AmcExpiryDate.Value.Date != endDate)
            {
                continue;
            }

            var query = await scheduleRepo.GetQueryableAsync();
            var latestOtherEndDate = query
                .Where(s => s.Id != schedule.Id && s.Status == MaintenanceScheduleStatus.Submitted)
                .SelectMany(s => s.Items)
                .Where(i => i.SerialNoId == serialNoId)
                .Select(i => (DateTime?)i.EndDate)
                .OrderByDescending(d => d)
                .FirstOrDefault();

            serial.AmcExpiryDate = latestOtherEndDate?.Date;
            serial.UpdateMaintenanceStatus();
            await serialNoRepo.UpdateAsync(serial);
        }
    }

    /// <summary>
    /// A schedule with partially or fully completed visits cannot be cancelled until those visits are,
    /// as Frappe refuses to cancel a document that submitted documents link to.
    /// </summary>
    public static async Task EnsureNoSubmittedVisitsBeforeScheduleCancelAsync(
        IRepository<MaintenanceVisit, Guid>? visitRepo,
        Guid scheduleId)
    {
        if (visitRepo == null)
        {
            return;
        }

        var query = await visitRepo.GetQueryableAsync();
        var count = query.Count(v => v.MaintenanceScheduleId == scheduleId
            && (v.CompletionStatus == MaintenanceVisitStatus.Completed
                || v.CompletionStatus == MaintenanceVisitStatus.PartiallyCompleted));
        if (count > 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cannot cancel: {count} completed or partially completed Maintenance Visit(s) are linked to this schedule. Cancel those visits first.");
        }
    }

    /// <summary>Loads display values for a set of ids in one query.</summary>
    public static async Task<Dictionary<Guid, TValue>> LoadLookupAsync<TEntity, TValue>(
        IRepository<TEntity, Guid>? repo,
        IEnumerable<Guid?> ids,
        Expression<Func<TEntity, LookupRow<TValue>>> selector)
        where TEntity : class, IEntity<Guid>
    {
        var wanted = ids.Where(id => id.HasValue && id.Value != Guid.Empty).Select(id => id!.Value).Distinct().ToList();
        if (repo == null || wanted.Count == 0)
        {
            return new Dictionary<Guid, TValue>();
        }

        var query = await repo.GetQueryableAsync();
        return query.Where(e => wanted.Contains(e.Id)).Select(selector).ToList()
            .ToDictionary(r => r.Id, r => r.Value);
    }

    public sealed class LookupRow<TValue>
    {
        public Guid Id { get; init; }
        public TValue Value { get; init; } = default!;
    }

    /// <summary>
    /// Validates Serial No rows on a Maintenance Visit per ERPNext maintenance_visit.py validate_serial_no().
    /// </summary>
    public static async Task ValidateVisitSerialNosAsync(
        IRepository<SerialNo, Guid>? serialNoRepo,
        Guid? customerId,
        IEnumerable<(Guid? ItemId, Guid? SerialNoId)> purposes)
    {
        if (serialNoRepo == null)
        {
            return;
        }

        foreach (var (itemId, serialNoId) in purposes)
        {
            if (!serialNoId.HasValue || serialNoId.Value == Guid.Empty)
            {
                continue;
            }

            var serial = await serialNoRepo.FindAsync(serialNoId.Value);
            if (serial == null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.SerialNoNotFound)
                    .WithData("detail", "Selected Serial No no longer exists.");
            }

            if (itemId.HasValue && itemId.Value != Guid.Empty && serial.ItemId != itemId.Value)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Serial No {serial.SerialNumber} does not belong to the selected Item.");
            }

            // Refuse a serial still in stock unless it was already associated/delivered to this customer.
            if (serial.WarehouseId.HasValue
                && (!customerId.HasValue || customerId.Value == Guid.Empty || serial.CustomerId != customerId.Value))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Serial No {serial.SerialNumber} is still in stock in a warehouse.");
            }
        }
    }

    /// <summary>
    /// Validates linked Maintenance Schedule, Schedule Detail rows, and Visit Date window
    /// per ERPNext maintenance_visit.py (validate_schedule_details + validate_maintenance_date).
    /// </summary>
    public static async Task ValidateVisitScheduleLinkAsync(
        IRepository<MaintenanceSchedule, Guid>? scheduleRepo,
        Guid companyId,
        Guid? customerId,
        Guid? scheduleId,
        Guid? headerScheduleDetailId,
        DateTime visitDate,
        IEnumerable<(Guid? ScheduleDetailId, Guid? ItemId)> purposes)
    {
        var purposeRows = purposes.ToList();
        var detailIds = new List<Guid>();
        if (headerScheduleDetailId.HasValue && headerScheduleDetailId.Value != Guid.Empty)
        {
            detailIds.Add(headerScheduleDetailId.Value);
        }

        foreach (var detailId in purposeRows.Select(p => p.ScheduleDetailId))
        {
            if (detailId.HasValue && detailId.Value != Guid.Empty && !detailIds.Contains(detailId.Value))
            {
                detailIds.Add(detailId.Value);
            }
        }

        if (!scheduleId.HasValue || scheduleId.Value == Guid.Empty)
        {
            if (detailIds.Count > 0)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Select a Maintenance Schedule when referencing scheduled visit rows.");
            }
            return;
        }

        if (scheduleRepo == null)
        {
            return;
        }

        var schedule = await scheduleRepo.FindAsync(scheduleId.Value);
        if (schedule == null)
        {
            return;
        }

        if (schedule.CompanyId != companyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("scheduleCompany", schedule.CompanyId)
                .WithData("visitCompany", companyId);
        }

        if (schedule.CustomerId.HasValue && customerId.HasValue && customerId.Value != Guid.Empty
            && schedule.CustomerId.Value != customerId.Value)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Customer does not match the Maintenance Schedule customer.");
        }

        if (schedule.Status == MaintenanceScheduleStatus.Cancelled)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Cannot link a Maintenance Visit to a cancelled Maintenance Schedule.");
        }

        if (detailIds.Count > 0)
        {
            if (schedule.Status != MaintenanceScheduleStatus.Submitted)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Select a submitted Maintenance Schedule for scheduled visits.");
            }

            var details = schedule.Details.ToDictionary(d => d.Id);
            if (detailIds.Any(id => !details.ContainsKey(id)))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "One or more schedule rows do not belong to the selected Maintenance Schedule.");
            }

            foreach (var purpose in purposeRows)
            {
                if (purpose.ScheduleDetailId is { } purposeDetailId && purposeDetailId != Guid.Empty
                    && purpose.ItemId is { } purposeItemId && purposeItemId != Guid.Empty
                    && details[purposeDetailId].ItemId is { } scheduledItemId && scheduledItemId != purposeItemId)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Item does not match the item scheduled for {details[purposeDetailId].ScheduledDate:yyyy-MM-dd}.");
                }
            }

            // Each item row has its own contract dates; the visit must fall inside those.
            foreach (var detailId in detailIds)
            {
                var item = schedule.Items.FirstOrDefault(i => i.Id == details[detailId].MaintenanceScheduleItemId);
                var start = (item?.StartDate ?? schedule.StartDate).Date;
                var end = (item?.EndDate ?? schedule.EndDate).Date;
                if (visitDate.Date < start || visitDate.Date > end)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Visit Date must be between {start:yyyy-MM-dd} and {end:yyyy-MM-dd}.");
                }
            }
        }
    }

    /// <summary>
    /// Enforces ERPNext check_if_last_visit() before cancelling a visit linked to a Maintenance Schedule or Warranty Claim.
    /// </summary>
    public static async Task EnsureNoLaterActiveVisitsBeforeCancelAsync(
        IRepository<MaintenanceVisit, Guid> visitRepo,
        MaintenanceVisit visit)
    {
        if (!visit.MaintenanceScheduleId.HasValue && !visit.WarrantyClaimId.HasValue)
        {
            return;
        }

        var query = await visitRepo.GetQueryableAsync();
        if (query == null)
        {
            return;
        }

        if (visit.MaintenanceScheduleId.HasValue)
        {
            var sameScheduleVisits = query
                .Where(v => v.MaintenanceScheduleId == visit.MaintenanceScheduleId.Value
                    && v.Id != visit.Id
                    && v.CompletionStatus != MaintenanceVisitStatus.Cancelled)
                .ToList();

            if (sameScheduleVisits.Any(v => visit.IsEarlierThan(v)))
            {
                throw new BusinessException("MyERP:14002")
                    .WithData("reason", $"Cannot cancel Maintenance Visit {MaintenanceVisitAppService.GetVisitNumber(visit.Id)} because later active visit(s) exist for the same schedule. Cancel later visits first.");
            }
        }

        if (visit.WarrantyClaimId.HasValue)
        {
            var sameClaimVisits = query
                .Where(v => v.WarrantyClaimId == visit.WarrantyClaimId.Value
                    && v.Id != visit.Id
                    && v.CompletionStatus != MaintenanceVisitStatus.Cancelled)
                .ToList();

            if (sameClaimVisits.Any(v => visit.IsEarlierThan(v)))
            {
                throw new BusinessException("MyERP:14003")
                    .WithData("reason", $"Cannot cancel Maintenance Visit {MaintenanceVisitAppService.GetVisitNumber(visit.Id)} because later active visit(s) exist for the same Warranty Claim. Cancel later visits first.");
            }
        }
    }

    /// <summary>
    /// Synchronizes linked MaintenanceScheduleDetail completion_status and actual_date on visit submit/partial/cancel
    /// per ERPNext maintenance_visit.py update_status_and_actual_date().
    /// </summary>
    public static async Task SyncScheduleDetailsForVisitAsync(
        IRepository<MaintenanceSchedule, Guid>? scheduleRepo,
        IRepository<MaintenanceVisit, Guid> visitRepo,
        MaintenanceVisit visit)
    {
        if (!visit.MaintenanceScheduleId.HasValue || scheduleRepo == null)
        {
            return;
        }

        var schedule = await scheduleRepo.FindAsync(visit.MaintenanceScheduleId.Value);
        if (schedule == null || schedule.Details.Count == 0)
        {
            return;
        }

        var detailIds = visit.GetReferencedScheduleDetailIds();
        if (detailIds.Count == 0)
        {
            // Fallback for visits linked only at schedule level without a specific MaintenanceScheduleDetailId.
            if (visit.CompletionStatus == MaintenanceVisitStatus.Completed)
            {
                var nextDetail = schedule.Details
                    .Where(d => !d.IsCompleted)
                    .OrderBy(d => d.ScheduledDate)
                    .FirstOrDefault();
                if (nextDetail != null)
                {
                    nextDetail.SetCompletionStatus("Fully Completed", visit.VisitDate);
                    await scheduleRepo.UpdateAsync(schedule);
                }
            }
            else if (visit.CompletionStatus == MaintenanceVisitStatus.PartiallyCompleted)
            {
                var nextDetail = schedule.Details
                    .Where(d => !d.IsCompleted)
                    .OrderBy(d => d.ScheduledDate)
                    .FirstOrDefault();
                if (nextDetail != null)
                {
                    nextDetail.SetCompletionStatus("Partially Completed", visit.VisitDate);
                    await scheduleRepo.UpdateAsync(schedule);
                }
            }
            else if (visit.CompletionStatus == MaintenanceVisitStatus.Cancelled)
            {
                var matchedDetail = schedule.Details
                    .Where(d => d.ActualDate.HasValue && d.ActualDate.Value.Date == visit.VisitDate.Date)
                    .OrderByDescending(d => d.ScheduledDate)
                    .FirstOrDefault();
                if (matchedDetail != null)
                {
                    matchedDetail.SetCompletionStatus("Pending", null);
                    await scheduleRepo.UpdateAsync(schedule);
                }
            }
            return;
        }

        var query = await visitRepo.GetQueryableAsync();
        var scheduleVisits = query != null
            ? query.Where(v => v.MaintenanceScheduleId == schedule.Id).ToList()
            : new List<MaintenanceVisit>();

        // Ensure the current visit's updated in-memory status is reflected even before DB flush.
        var existingIdx = scheduleVisits.FindIndex(v => v.Id == visit.Id);
        if (existingIdx >= 0)
        {
            scheduleVisits[existingIdx] = visit;
        }
        else
        {
            scheduleVisits.Add(visit);
        }

        var changed = false;
        foreach (var detailId in detailIds)
        {
            var detail = schedule.Details.FirstOrDefault(d => d.Id == detailId);
            if (detail == null)
            {
                continue;
            }

            var referencing = scheduleVisits.Where(v =>
                v.MaintenanceScheduleDetailId == detailId
                || v.Purposes.Any(p => p.MaintenanceScheduleDetailId == detailId));

            var (newStatus, actualDate) = MaintenanceVisit.ComputeScheduleDetailStatus(referencing);
            detail.SetCompletionStatus(newStatus, actualDate);
            changed = true;
        }

        if (changed)
        {
            await scheduleRepo.UpdateAsync(schedule);
        }
    }

    /// <summary>
    /// Synchronizes linked Warranty Claim status and resolution fields on visit submit, partial completion, or cancel
    /// per ERPNext maintenance_visit.py update_customer_issue() &amp; is_superseded_by_completed_visit().
    /// </summary>
    public static async Task SyncWarrantyClaimForVisitAsync(
        IRepository<WarrantyClaim, Guid>? claimRepo,
        IRepository<MaintenanceVisit, Guid> visitRepo,
        MaintenanceVisit visit)
    {
        if (!visit.WarrantyClaimId.HasValue || claimRepo == null)
        {
            return;
        }

        var claim = await claimRepo.FindAsync(visit.WarrantyClaimId.Value);
        if (claim == null || claim.Status == WarrantyClaimStatus.Cancelled)
        {
            return;
        }

        if (visit.CompletionStatus == MaintenanceVisitStatus.Completed)
        {
            var resolutionText = visit.Purposes.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.WorkDone))?.WorkDone
                ?? $"Completed via Maintenance Visit {MaintenanceVisitAppService.GetVisitNumber(visit.Id)}";
            if (claim.Status != WarrantyClaimStatus.Closed)
            {
                claim.Close(resolutionText);
            }
            else
            {
                claim.Resolution = resolutionText;
            }
            claim.ResolutionDate = visit.VisitDate;
            await claimRepo.UpdateAsync(claim);
            return;
        }

        var query = await visitRepo.GetQueryableAsync();
        var otherActiveVisits = query != null
            ? query.Where(v => v.WarrantyClaimId == visit.WarrantyClaimId.Value
                    && v.Id != visit.Id
                    && v.CompletionStatus != MaintenanceVisitStatus.Cancelled)
                .ToList()
            : new List<MaintenanceVisit>();

        // Submitting or cancelling a non-final visit must not reopen a claim closed by a completed visit.
        var otherCompleted = otherActiveVisits
            .Where(v => v.CompletionStatus == MaintenanceVisitStatus.Completed)
            .OrderByDescending(v => v.VisitDate.Date)
            .ThenByDescending(v => v.VisitTime ?? string.Empty, StringComparer.Ordinal)
            .ThenByDescending(v => v.CreationTime)
            .FirstOrDefault();

        if (otherCompleted != null)
        {
            return;
        }

        if (visit.CompletionStatus == MaintenanceVisitStatus.PartiallyCompleted)
        {
            if (claim.Status == WarrantyClaimStatus.Open)
            {
                claim.StartWork();
                await claimRepo.UpdateAsync(claim);
            }
            return;
        }

        if (visit.CompletionStatus == MaintenanceVisitStatus.Cancelled)
        {
            if (otherActiveVisits.Count > 0)
            {
                claim.SetWorkInProgress();
            }
            else
            {
                claim.Reopen();
                claim.Resolution = null;
            }
            await claimRepo.UpdateAsync(claim);
        }
    }

    public static int ParsePeriodicityEnumValue(string? periodicity) => periodicity switch
    {
        "Daily" => (int)MaintenancePeriodicity.Daily,
        "Weekly" => (int)MaintenancePeriodicity.Weekly,
        "Monthly" => (int)MaintenancePeriodicity.Monthly,
        "Quarterly" => (int)MaintenancePeriodicity.Quarterly,
        "HalfYearly" or "Half Yearly" => (int)MaintenancePeriodicity.HalfYearly,
        "Yearly" => (int)MaintenancePeriodicity.Yearly,
        "TwoYearly" => (int)MaintenancePeriodicity.TwoYearly,
        "ThreeYearly" => (int)MaintenancePeriodicity.ThreeYearly,
        "Random" => (int)MaintenancePeriodicity.Random,
        _ => (int)MaintenancePeriodicity.Quarterly,
    };
}
