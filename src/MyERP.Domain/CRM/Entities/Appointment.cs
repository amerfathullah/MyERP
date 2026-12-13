using System;
using System.Collections.Generic;
using System.Linq;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.CRM.Entities;

/// <summary>
/// Appointment — a scheduled meeting, optionally booked by a prospect through the public portal.
/// Portal-created appointments start Unverified and only move to Open once the requester
/// confirms via the emailed verification link. Maps to ERPNext crm/doctype/appointment.
/// </summary>
public class Appointment : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    public string CustomerName { get; set; } = null!;
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public string? Details { get; set; }

    public DateTime ScheduledTime { get; set; }

    public AppointmentStatus Status { get; private set; } = AppointmentStatus.Open;

    public bool CreatedThroughPortal { get; set; }
    public bool EmailVerified { get; private set; }

    /// <summary>Hash of the emailed verification token — never store the raw token.</summary>
    public string? VerificationTokenHash { get; set; }
    public DateTime? VerificationTokenExpiresOn { get; set; }

    /// <summary>"Lead" or "Customer" — resolved or auto-created when no party is supplied.</summary>
    public string? PartyType { get; set; }
    public Guid? PartyId { get; set; }

    /// <summary>Sales agent assigned to this appointment (least-workload assignment).</summary>
    public Guid? AssignedAgentUserId { get; set; }

    protected Appointment() { }

    public Appointment(Guid id, Guid companyId, string customerName, DateTime scheduledTime,
        bool createdThroughPortal = false, Guid? tenantId = null)
        : base(id)
    {
        CompanyId = companyId;
        CustomerName = Check.NotNullOrWhiteSpace(customerName, nameof(customerName), AppointmentConsts.MaxCustomerNameLength);
        ScheduledTime = scheduledTime;
        CreatedThroughPortal = createdThroughPortal;
        Status = createdThroughPortal ? AppointmentStatus.Unverified : AppointmentStatus.Open;
        TenantId = tenantId;
    }

    public void SetVerificationToken(string tokenHash, DateTime expiresOn)
    {
        if (Status != AppointmentStatus.Unverified)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        VerificationTokenHash = tokenHash;
        VerificationTokenExpiresOn = expiresOn;
    }

    /// <summary>Confirms the appointment via the emailed verification link. Only valid for portal-created, Unverified appointments.</summary>
    public void Verify(string tokenHash, DateTime asOfDate)
    {
        if (Status != AppointmentStatus.Unverified)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        if (VerificationTokenHash == null || VerificationTokenHash != tokenHash)
            throw new BusinessException(MyERPDomainErrorCodes.AppointmentNotVerified);

        if (VerificationTokenExpiresOn.HasValue && VerificationTokenExpiresOn.Value < asOfDate)
            throw new BusinessException(MyERPDomainErrorCodes.AppointmentNotVerified)
                .WithData("reason", "TokenExpired");

        EmailVerified = true;
        Status = AppointmentStatus.Open;
    }

    public void AssignAgent(Guid agentUserId)
    {
        AssignedAgentUserId = agentUserId;
    }

    public void LinkParty(string partyType, Guid partyId)
    {
        PartyType = partyType;
        PartyId = partyId;
    }

    public void Close()
    {
        if (Status != AppointmentStatus.Open)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = AppointmentStatus.Closed;
    }

    /// <summary>Cancels an expired, never-verified portal appointment (scheduler cleanup).</summary>
    public void CancelExpiredUnverified(DateTime asOfDate)
    {
        if (Status != AppointmentStatus.Unverified)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        if (!VerificationTokenExpiresOn.HasValue || VerificationTokenExpiresOn.Value >= asOfDate)
            throw new BusinessException(MyERPDomainErrorCodes.AppointmentNotVerified)
                .WithData("reason", "NotYetExpired");
        Status = AppointmentStatus.Closed;
    }

    /// <summary>
    /// Resolves the assignee from the latest permitted Opportunity linked to this Appointment's Lead
    /// (ERPNext PR #69097: <c>Appointment.get_assignee_from_latest_opportunity</c>).
    /// Returns null when the appointment is not linked to a Lead or the caller lacks Opportunity read permission,
    /// and skips opportunities the caller cannot read.
    /// </summary>
    public static Guid? ResolveAssigneeFromLatestOpportunity(
        bool isLinkedLead,
        bool hasOpportunityReadPermission,
        IEnumerable<(Guid? AssignedUserId, DateTime CreationTime, bool IsPermitted)> opportunities)
    {
        if (!isLinkedLead || !hasOpportunityReadPermission || opportunities == null)
            return null;

        foreach (var opp in opportunities.Where(o => o.IsPermitted).OrderByDescending(o => o.CreationTime))
        {
            if (opp.AssignedUserId.HasValue && opp.AssignedUserId.Value != Guid.Empty)
                return opp.AssignedUserId.Value;
        }

        return null;
    }

    /// <summary>
    /// Builds the verification email body for portal-booked appointments without interpolating
    /// guest-supplied text such as <see cref="CustomerName"/> or <see cref="Details"/>
    /// (ERPNext PR #67759: prevents phishing/email-injection via unverified portal bookings).
    /// </summary>
    public string BuildVerificationEmailBody(string verifyUrl)
    {
        Check.NotNullOrWhiteSpace(verifyUrl, nameof(verifyUrl));
        return $"Please confirm your appointment request by visiting: {verifyUrl}";
    }

    /// <summary>
    /// Builds the post-verification confirmation email body, which may safely include
    /// <see cref="CustomerName"/> once the recipient verified ownership of the email address
    /// (ERPNext PR #67759).
    /// </summary>
    public string BuildConfirmedEmailBody()
    {
        return $"Dear {CustomerName}, your appointment scheduled for {ScheduledTime:yyyy-MM-dd HH:mm} has been confirmed.";
    }

    /// <summary>
    /// Guards the appointment's calendar event link against manual assignment
    /// (ERPNext PR #71616: <c>Appointment.validate_calendar_event</c>).
    /// Clearing the link, keeping the previously linked event, or saving the event created by the
    /// appointment itself is permitted; any other value throws a validation error.
    /// </summary>
    public static void ValidateCalendarEventLink(
        string? calendarEvent,
        string? previousCalendarEvent,
        string? createdCalendarEvent = null)
    {
        if (string.IsNullOrWhiteSpace(calendarEvent))
            return;

        if (string.Equals(calendarEvent, previousCalendarEvent, StringComparison.Ordinal))
            return;

        if (!string.IsNullOrWhiteSpace(createdCalendarEvent)
            && string.Equals(calendarEvent, createdCalendarEvent, StringComparison.Ordinal))
            return;

        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
            .WithData("detail", "Calendar Event is set by the appointment and cannot be set by hand.");
    }

    /// <summary>
    /// Determines whether a rescheduled appointment must be reassigned to a free agent using the
    /// persisted assigned-agent set rather than a transient form payload
    /// (ERPNext PR #70168: <c>Appointment.reassign_if_agent_busy</c> + <c>get_assigned_agents</c>).
    /// </summary>
    public static bool ShouldReassignOnReschedule(
        bool scheduledTimeChanged,
        IEnumerable<Guid>? persistedAssignedAgents,
        ISet<Guid>? busyAgents)
    {
        if (!scheduledTimeChanged || persistedAssignedAgents == null || busyAgents == null || busyAgents.Count == 0)
            return false;

        return persistedAssignedAgents.Any(agentId => agentId != Guid.Empty && busyAgents.Contains(agentId));
    }

    /// <summary>
    /// Resolves the agent to auto-assign, skipping auto-assignment whenever persisted assigned agents
    /// already exist (ERPNext PR #70168: <c>Appointment.auto_assign</c>).
    /// </summary>
    public static Guid? ResolveAutoAssignCandidate(
        IEnumerable<Guid>? persistedAssignedAgents,
        Guid? freeAgentUserId)
    {
        if (persistedAssignedAgents != null && persistedAssignedAgents.Any(a => a != Guid.Empty))
            return null;

        return freeAgentUserId.HasValue && freeAgentUserId.Value != Guid.Empty
            ? freeAgentUserId.Value
            : null;
    }

    /// <summary>
    /// Selects the default available time slot (first non-unavailable slot) and checks whether
    /// an async slot response is still the latest active request per ERPNext PR #70570
    /// (<c>book_appointment/index.js: set_default_timeslot / update_time_slots</c>).
    /// </summary>
    public static string? ResolveDefaultAvailableTimeSlot(
        IEnumerable<(string SlotId, bool IsAvailable)> slots,
        long requestId,
        long latestRequestId)
    {
        if (requestId != latestRequestId || slots == null)
            return null;

        foreach (var slot in slots)
        {
            if (slot.IsAvailable && !string.IsNullOrWhiteSpace(slot.SlotId))
            {
                return slot.SlotId;
            }
        }

        return null;
    }
}
