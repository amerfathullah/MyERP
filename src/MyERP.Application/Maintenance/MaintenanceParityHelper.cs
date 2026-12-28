using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Inventory.Entities;
using MyERP.Maintenance.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Maintenance;

/// <summary>
/// Shared ERPNext maintenance parity helpers used by both MyERP.Maintenance and MyERP.Assets
/// maintenance application services so business rules never drift across endpoints.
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
                .WithData("detail", $"A submitted Maintenance Schedule ({duplicate.Id.ToString("N")[..8].ToUpper()}) already exists for this Sales Order.");
        }
    }

    /// <summary>
    /// Validates Serial No eligibility on Maintenance Schedule submit and updates SerialNo.AmcExpiryDate
    /// per ERPNext maintenance_schedule.py (validate_serial_no + update_amc_date).
    /// Returns an optional non-blocking ownership warning if the serial was sold to a different customer.
    /// </summary>
    public static async Task<string?> ValidateAndApplySerialNoOnScheduleSubmitAsync(
        IRepository<SerialNo, Guid>? serialNoRepo,
        MaintenanceSchedule schedule)
    {
        if (!schedule.SerialNoId.HasValue || serialNoRepo == null)
        {
            return null;
        }

        var serial = await serialNoRepo.FindAsync(schedule.SerialNoId.Value);
        if (serial == null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.SerialNoNotFound)
                .WithData("detail", "Selected Serial No no longer exists. Please select it again.");
        }

        var warning = MaintenanceSchedule.ValidateSerialNoForSchedule(
            serial.SerialNumber,
            serial.ItemId,
            serial.WarehouseId,
            serial.CustomerId,
            serial.WarrantyExpiryDate,
            serial.AmcExpiryDate,
            schedule.ItemId,
            schedule.CustomerId,
            schedule.StartDate);

        serial.AmcExpiryDate = schedule.EndDate.Date;
        serial.UpdateMaintenanceStatus();
        await serialNoRepo.UpdateAsync(serial);

        return warning;
    }

    /// <summary>
    /// Restores SerialNo.AmcExpiryDate when cancelling a Maintenance Schedule per ERPNext
    /// maintenance_schedule.py (on_cancel + get_other_amc_expiry_dates).
    /// </summary>
    public static async Task RestoreSerialNoAmcOnScheduleCancelAsync(
        IRepository<SerialNo, Guid>? serialNoRepo,
        IRepository<MaintenanceSchedule, Guid> scheduleRepo,
        MaintenanceSchedule schedule)
    {
        if (!schedule.SerialNoId.HasValue || serialNoRepo == null)
        {
            return;
        }

        var serial = await serialNoRepo.FindAsync(schedule.SerialNoId.Value);
        if (serial == null || !serial.AmcExpiryDate.HasValue || serial.AmcExpiryDate.Value.Date != schedule.EndDate.Date)
        {
            return;
        }

        DateTime? latestOtherEndDate = null;
        var query = await scheduleRepo.GetQueryableAsync();
        if (query != null)
        {
            latestOtherEndDate = query
                .Where(s => s.Id != schedule.Id
                    && s.SerialNoId == schedule.SerialNoId.Value
                    && s.Status == MaintenanceScheduleStatus.Submitted)
                .Select(s => (DateTime?)s.EndDate)
                .OrderByDescending(d => d)
                .FirstOrDefault();
        }

        serial.AmcExpiryDate = latestOtherEndDate?.Date;
        serial.UpdateMaintenanceStatus();
        await serialNoRepo.UpdateAsync(serial);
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
        IEnumerable<Guid?> purposeScheduleDetailIds)
    {
        var detailIds = new List<Guid>();
        if (headerScheduleDetailId.HasValue && headerScheduleDetailId.Value != Guid.Empty)
        {
            detailIds.Add(headerScheduleDetailId.Value);
        }

        foreach (var detailId in purposeScheduleDetailIds)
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

            var validDetailIds = schedule.Details.Select(d => d.Id).ToHashSet();
            var missing = detailIds.Where(id => !validDetailIds.Contains(id)).ToList();
            if (missing.Count > 0)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "One or more schedule rows do not belong to the selected Maintenance Schedule.");
            }

            if (visitDate.Date < schedule.StartDate.Date || visitDate.Date > schedule.EndDate.Date)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Visit Date must be between {schedule.StartDate:yyyy-MM-dd} and {schedule.EndDate:yyyy-MM-dd}.");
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
                    .WithData("reason", $"Cannot cancel Maintenance Visit {visit.Id.ToString()[..8]} because later active visit(s) exist for the same schedule. Cancel later visits first.");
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
                    .WithData("reason", $"Cannot cancel Maintenance Visit {visit.Id.ToString()[..8]} because later active visit(s) exist for the same Warranty Claim. Cancel later visits first.");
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
                ?? $"Completed via Maintenance Visit {visit.Id.ToString()[..8]}";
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
