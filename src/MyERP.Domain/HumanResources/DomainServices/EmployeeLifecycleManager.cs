using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.HumanResources.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.HumanResources.DomainServices;

/// <summary>
/// Domain service for Employee lifecycle rules.
/// Handles onboarding, status transitions, and validation of linked documents before deletion.
/// Per SKILL employee: Cannot delete with linked transactions (leave, salary, attendance)
/// </summary>
public class EmployeeLifecycleManager : DomainService
{
    private readonly IRepository<Employee, Guid> _employeeRepository;
    private readonly IRepository<LeaveApplication, Guid> _leaveRepository;
    private readonly IRepository<PayrollEntryLine, Guid> _payrollLineRepository;
    private readonly IRepository<Attendance, Guid> _attendanceRepository;

    public EmployeeLifecycleManager(
        IRepository<Employee, Guid> employeeRepository,
        IRepository<LeaveApplication, Guid> leaveRepository,
        IRepository<PayrollEntryLine, Guid> payrollLineRepository,
        IRepository<Attendance, Guid> attendanceRepository)
    {
        _employeeRepository = employeeRepository;
        _leaveRepository = leaveRepository;
        _payrollLineRepository = payrollLineRepository;
        _attendanceRepository = attendanceRepository;
    }

    /// <summary>
    /// Changes the status of an employee.
    /// Example: Active -> Left (requires DateOfResignation)
    /// </summary>
    public async Task ChangeStatusAsync(Employee employee, EmploymentStatus newStatus, DateTime? dateOfResignation = null)
    {
        if (employee.Status == newStatus)
        {
            return;
        }

        // Per ERPNext employee.validate_duplicate_user_id() & commit 56c70014af:
        // Cannot reactivate a Resigned/Terminated employee if their UserId is already linked to another Active employee (e.g. rehire).
        if (newStatus == EmploymentStatus.Active && employee.UserId.HasValue)
        {
            var hasActiveDuplicateUser = await _employeeRepository.AnyAsync(e =>
                e.UserId == employee.UserId.Value &&
                e.Status == EmploymentStatus.Active &&
                e.Id != employee.Id);

            if (hasActiveDuplicateUser)
            {
                throw new BusinessException("MyERP:HR:008", "This user account is already linked to another employee.");
            }
        }

        if (newStatus == EmploymentStatus.Resigned)
        {
            if (!dateOfResignation.HasValue)
            {
                throw new BusinessException("MyERP:HR:001", "Date of Resignation is required when marking employee as Resigned.");
            }
            employee.DateOfResignation = dateOfResignation.Value;
        }

        // Per ERPNext employee.validate_status(): cannot relieve (Resigned/Terminated) an employee
        // while other active employees still report to them — reassign subordinates first.
        if (newStatus == EmploymentStatus.Resigned || newStatus == EmploymentStatus.Terminated)
        {
            var hasActiveSubordinates = await _employeeRepository.AnyAsync(e =>
                e.ReportsToEmployeeId == employee.Id &&
                e.Status != EmploymentStatus.Resigned &&
                e.Status != EmploymentStatus.Terminated);

            if (hasActiveSubordinates)
            {
                throw new BusinessException("MyERP:HR:005",
                    "Cannot relieve this employee — one or more active employees still report to them. Reassign their reports first.");
            }
        }

        employee.Status = newStatus;
        await _employeeRepository.UpdateAsync(employee);
    }

    /// <summary>
    /// Validates if an employee can be deleted.
    /// An employee cannot be deleted if they have linked transactions such as Leaves, Salary slips, or Attendance.
    /// </summary>
    public async Task CheckDeletionRulesAsync(Guid employeeId)
    {
        var hasLeaves = await _leaveRepository.AnyAsync(l => l.EmployeeId == employeeId);
        if (hasLeaves)
        {
            throw new BusinessException("MyERP:HR:002", "Cannot delete Employee because there are linked Leave Applications.");
        }

        var hasPayroll = await _payrollLineRepository.AnyAsync(p => p.EmployeeId == employeeId);
        if (hasPayroll)
        {
            throw new BusinessException("MyERP:HR:003", "Cannot delete Employee because there are linked Payroll entries.");
        }

        var hasAttendance = await _attendanceRepository.AnyAsync(a => a.EmployeeId == employeeId);
        if (hasAttendance)
        {
            throw new BusinessException("MyERP:HR:004", "Cannot delete Employee because there are linked Attendance records.");
        }
    }

    /// <summary>
    /// Resolves the active Holiday List for an employee as on a given date.
    /// Per ERPNext setup/doctype/employee/employee.py::get_holiday_list_for_employee (commits e17d3aac93 & 44d935b8f2):
    /// 1. Invokes optional holidayListOverride (passing employeeId, raiseException, asOnDate) if provided.
    /// 2. Checks active ShiftAssignment covering asOnDate whose ShiftType specifies a HolidayListId.
    /// 3. Falls back to the company's HolidayList for asOnDate.Year (preferring IsDefault), or company default HolidayList.
    /// </summary>
    public async Task<HolidayList?> GetHolidayListForEmployeeAsync(
        Guid employeeId,
        bool raiseException = true,
        DateTime? asOn = null,
        Func<Guid, bool, DateTime, Task<Guid?>>? holidayListOverride = null)
    {
        var targetDate = (asOn ?? DateTime.UtcNow.Date).Date;
        var holidayListRepo = LazyServiceProvider?.LazyGetService<IRepository<HolidayList, Guid>>();

        if (holidayListOverride != null)
        {
            var overrideListId = await holidayListOverride(employeeId, raiseException, targetDate);
            if (overrideListId.HasValue && holidayListRepo != null)
            {
                var hlQuery = await holidayListRepo.WithDetailsAsync(h => h.Holidays);
                return hlQuery.FirstOrDefault(h => h.Id == overrideListId.Value);
            }
            return null;
        }

        if (holidayListRepo == null)
            return null;

        var employee = await _employeeRepository.FindAsync(employeeId);
        if (employee == null)
        {
            if (raiseException)
            {
                throw new BusinessException(MyERPDomainErrorCodes.EntityNotFound)
                    .WithData("entityType", "Employee")
                    .WithData("id", employeeId);
            }
            return null;
        }

        var holidayListsQuery = await holidayListRepo.WithDetailsAsync(h => h.Holidays);

        // Check ShiftAssignment active on targetDate -> ShiftType.HolidayListId
        var shiftAssignmentRepo = LazyServiceProvider?.LazyGetService<IRepository<ShiftAssignment, Guid>>();
        var shiftTypeRepo = LazyServiceProvider?.LazyGetService<IRepository<ShiftType, Guid>>();
        if (shiftAssignmentRepo != null && shiftTypeRepo != null)
        {
            var targetDay = targetDate.Date;
            var targetNextDay = targetDay == DateTime.MaxValue.Date ? DateTime.MaxValue : targetDay.AddDays(1);
            var saQuery = await shiftAssignmentRepo.GetQueryableAsync();
            var activeShift = saQuery
                .Where(sa => sa.EmployeeId == employeeId
                          && sa.Status == ShiftAssignmentStatus.Active
                          && sa.StartDate < targetNextDay
                          && (!sa.EndDate.HasValue || sa.EndDate.Value >= targetDay))
                .OrderByDescending(sa => sa.StartDate)
                .FirstOrDefault();

            if (activeShift != null)
            {
                var shiftType = await shiftTypeRepo.FindAsync(activeShift.ShiftTypeId);
                if (shiftType?.HolidayListId != null)
                {
                    var shiftHolidayList = holidayListsQuery.FirstOrDefault(h => h.Id == shiftType.HolidayListId.Value);
                    if (shiftHolidayList != null)
                        return shiftHolidayList;
                }
            }
        }

        // Fall back to Company HolidayList matching targetDate.Year (preferring IsDefault), then any company default
        var companyLists = holidayListsQuery
            .Where(h => h.CompanyId == employee.CompanyId)
            .ToList();

        var resolved = companyLists
            .Where(h => h.Year == targetDate.Year)
            .OrderByDescending(h => h.IsDefault)
            .FirstOrDefault()
            ?? companyLists.FirstOrDefault(h => h.IsDefault);

        if (resolved == null && raiseException)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Please set a default Holiday List for Employee {employee.EmployeeId} or Company {employee.CompanyId}.");
        }

        return resolved;
    }

    /// <summary>
    /// Checks whether a given date (defaults to today) is a holiday for the specified employee.
    /// Per ERPNext commits e17d3aac93 & 44d935b8f2: resolves `date = today()` BEFORE calling
    /// GetHolidayListForEmployeeAsync(..., asOn: date) so the date is passed to the holiday list lookup.
    /// </summary>
    public async Task<bool> IsHolidayAsync(
        Guid employeeId,
        DateTime? date = null,
        bool raiseException = true,
        bool onlyNonWeekly = false,
        Func<Guid, bool, DateTime, Task<Guid?>>? holidayListOverride = null)
    {
        var checkDate = (date ?? DateTime.UtcNow.Date).Date;
        var holidayList = await GetHolidayListForEmployeeAsync(
            employeeId,
            raiseException,
            asOn: checkDate,
            holidayListOverride: holidayListOverride);

        if (holidayList == null)
            return false;

        return holidayList.Holidays.Any(h =>
            h.HolidayDate.Date == checkDate
            && (!onlyNonWeekly || !h.IsWeeklyOff));
    }

    /// <summary>
    /// Resolves which User Permissions and Employee Role should be cleaned up when an Employee's
    /// <c>CreateUserPermission</c> flag is unticked, its linked <c>UserId</c> changes, or the Employee is deleted
    /// per ERPNext PR #64319 (<c>employee.py: remove_user_access</c> / <c>remove_user_permissions</c> / <c>after_delete</c>):
    /// - Always removes the Employee User Permission when <paramref name="includeEmployeePermission"/> is true.
    /// - Removes the Company User Permission ONLY when <paramref name="hadAddedCompanyPermission"/> is true,
    ///   <paramref name="createUserPermissionWasEnabled"/> is true, AND no other Employee for the same
    ///   <c>(UserId, CompanyId)</c> still has <c>CreateUserPermission</c> enabled.
    /// - Removes the Employee role on the User ONLY when no other Employee remains linked to that User.
    /// </summary>
    public static (bool RemoveEmployeePermission, bool RemoveCompanyPermission, bool RemoveEmployeeRole)
        ResolveEmployeeUserPermissionCleanup(
            bool createUserPermissionWasEnabled,
            bool hadAddedCompanyPermission,
            bool otherEmployeeSameUserAndCompanyHasPermission,
            bool otherEmployeeStillLinkedToUser,
            bool includeEmployeePermission = true)
    {
        var removeCompany = createUserPermissionWasEnabled
            && hadAddedCompanyPermission
            && !otherEmployeeSameUserAndCompanyHasPermission;
        var removeRole = !otherEmployeeStillLinkedToUser;

        return (includeEmployeePermission, removeCompany, removeRole);
    }

    /// <summary>
    /// Resolves permission flags for <c>employee_query</c> per ERPNext PR #65936
    /// (<c>controllers/queries.py: employee_query</c>):
    /// ALWAYS keeps <c>IgnoreRolePermissions = false</c> (never disables Employee role checks), and sets
    /// <c>IgnoreUserPermissions = true</c> only when a reference doctype is provided, the caller requests
    /// ignoring user permissions, AND the reference doctype has a Link field to Employee with
    /// <c>ignore_user_permissions</c> enabled.
    /// </summary>
    public static (bool IgnoreRolePermissions, bool IgnoreUserPermissions) ResolveEmployeeQueryPermissionFlags(
        bool hasReferenceDocType,
        bool callerIgnoreUserPermissions,
        bool referenceFieldIgnoresUserPermissions)
    {
        var ignoreUserPerms = hasReferenceDocType
            && callerIgnoreUserPermissions
            && referenceFieldIgnoresUserPermissions;

        return (IgnoreRolePermissions: false, IgnoreUserPermissions: ignoreUserPerms);
    }

    /// <summary>
    /// Maps an Employee's Preferred Contact Email option to its backing field name
    /// per ERPNext PR #70640 (<c>employee.py: PREFERRED_EMAIL_FIELDS</c>).
    /// Accepts both the updated <c>"User Email"</c> label and legacy <c>"User ID"</c>.
    /// </summary>
    public static string? ResolvePreferredEmailField(string? preferredContactEmail)
    {
        if (string.IsNullOrWhiteSpace(preferredContactEmail))
        {
            return null;
        }

        return preferredContactEmail.Trim() switch
        {
            "Company Email" => "CompanyEmail",
            "Personal Email" => "PersonalEmail",
            "User Email" or "User ID" => "UserId",
            _ => null
        };
    }

    /// <summary>
    /// Resolves the Employee's effective preferred email address from the selected option
    /// per ERPNext PR #70640 (<c>employee.py: set_preferred_email</c>).
    /// When <c>"User Email"</c> (or legacy <c>"User ID"</c>) is chosen, resolves the linked User's email.
    /// </summary>
    public static string? ResolvePreferredEmail(
        string? preferredContactEmail,
        string? companyEmail,
        string? personalEmail,
        string? userEmail)
    {
        return ResolvePreferredEmailField(preferredContactEmail) switch
        {
            "CompanyEmail" => string.IsNullOrWhiteSpace(companyEmail) ? null : companyEmail.Trim(),
            "PersonalEmail" => string.IsNullOrWhiteSpace(personalEmail) ? null : personalEmail.Trim(),
            "UserId" => string.IsNullOrWhiteSpace(userEmail) ? null : userEmail.Trim(),
            _ => null
        };
    }

    /// <summary>
    /// Returns true when a linked User's email update should synchronize onto the Employee's
    /// preferred email per ERPNext PR #70640 (<c>employee.py: update_preferred_email</c>):
    /// only when the User's email actually changed and the Employee uses <c>"User Email"</c>
    /// (or legacy <c>"User ID"</c>).
    /// </summary>
    public static bool ShouldSyncUserEmailToEmployee(
        string? preferredContactEmail,
        bool userEmailChanged)
    {
        return userEmailChanged && ResolvePreferredEmailField(preferredContactEmail) == "UserId";
    }

    /// <summary>
    /// Returns the email of a linked User excluding standard system accounts (<c>Administrator</c>, <c>Guest</c>)
    /// per ERPNext PR #69638 (<c>employee.py: get_linked_user_email</c>).
    /// </summary>
    public static string? ResolveLinkedUserEmail(string? userId, string? userEmail)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return null;
        }

        var trimmedUser = userId.Trim();
        if (string.Equals(trimmedUser, "Administrator", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmedUser, "Guest", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(userEmail) ? null : userEmail.Trim();
    }

    /// <summary>
    /// Resolves an Employee's contact email in priority order: linked User email (excluding standard users),
    /// personal email, then company email per ERPNext PR #69638 (<c>employee.py: get_employee_email</c>).
    /// </summary>
    public static string? ResolveEmployeeEmail(
        string? userId,
        string? userEmail,
        string? personalEmail,
        string? companyEmail)
    {
        return ResolveLinkedUserEmail(userId, userEmail)
            ?? (string.IsNullOrWhiteSpace(personalEmail) ? null : personalEmail.Trim())
            ?? (string.IsNullOrWhiteSpace(companyEmail) ? null : companyEmail.Trim());
    }

    /// <summary>
    /// Determines whether changing an Employee's status back to <c>Active</c> may re-enable its
    /// disabled linked User per ERPNext PR #62548 (<c>employee.py: can_reenable_user</c>):
    /// allowed if the caller can write Users, OR if the last <c>enabled</c> version change was
    /// made by a user without role-level User write permission (meaning an Employee status change disabled it).
    /// </summary>
    public static bool CanReenableUserFromEmployeeStatus(
        bool callerHasUserWritePermission,
        bool hasLastEnabledVersionChange,
        bool lastModifierHadRoleUserWritePermission)
    {
        if (callerHasUserWritePermission)
        {
            return true;
        }

        return hasLastEnabledVersionChange && !lastModifierHadRoleUserWritePermission;
    }
}
