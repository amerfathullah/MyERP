using System;
using System.Collections.Generic;
using System.Linq;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;

namespace MyERP.Projects.Entities;

public class ProjectTask : FullAuditedEntity<Guid>
{
    public Guid ProjectId { get; set; }
    public string TaskNumber { get; set; } = null!;
    public string Subject { get; set; } = null!;
    public ProjectTaskStatus Status { get; private set; }
    public ProjectPriority Priority { get; set; }

    public Guid? ParentTaskId { get; set; }
    public Guid? TaskTypeId { get; set; }
    public bool IsGroup { get; set; }
    public bool IsMilestone { get; set; }
    public decimal TaskWeight { get; set; } = 1;
    public decimal Progress { get; set; }

    public DateTime? ExpectedStartDate { get; set; }
    public DateTime? ExpectedEndDate { get; set; }
    public DateTime? ActualStartDate { get; set; }
    public DateTime? ActualEndDate { get; set; }

    public decimal ExpectedHours { get; set; }
    public decimal ActualHours { get; set; }

    public Guid? AssignedUserId { get; set; }
    public string? Description { get; set; }

    // Dependencies (stored as IDs, resolved at application layer)
    public List<TaskDependency> Dependencies { get; set; } = new();

    protected ProjectTask() { }

    public ProjectTask(Guid id, Guid projectId, string taskNumber, string subject)
        : base(id)
    {
        ProjectId = projectId;
        TaskNumber = taskNumber;
        Subject = subject;
        Status = ProjectTaskStatus.Open;
        Priority = ProjectPriority.Medium;
    }

    /// <summary>
    /// Adds a task dependency. Validates self-reference at entity level.
    /// Full cycle detection requires TaskDependencyValidationService.
    /// </summary>
    public void AddDependency(Guid dependsOnTaskId)
    {
        if (dependsOnTaskId == Id)
            throw new BusinessException(MyERPDomainErrorCodes.CircularDependencyDetected)
                .WithData("taskId", Id);

        Dependencies.Add(new TaskDependency(Guid.NewGuid(), Id, dependsOnTaskId));
    }

    /// <summary>
    /// Sets default weight from Task Type if missing or when only type changes (per ERPNext PR #60635 / commit ba5e28ebee).
    /// </summary>
    public void SetDefaultWeight(decimal defaultWeight)
    {
        TaskWeight = defaultWeight;
    }

    /// <summary>
    /// Calculates default ExpectedEndDate if missing and ExpectedHours > 0 (per ERPNext PR #51224 / commit 820ccba9a4).
    /// </summary>
    public void SetDefaultEndDateIfMissing()
    {
        if (ExpectedStartDate.HasValue && ExpectedHours > 0 && !ExpectedEndDate.HasValue)
        {
            ExpectedEndDate = ExpectedStartDate.Value.AddHours((double)ExpectedHours);
        }
    }

    /// <summary>
    /// Returns the later of ExpectedEndDate and ActualEndDate, as a task that overruns still blocks its dependents.
    /// Per ERPNext PR #69135 (<c>task.py: get_schedule_end_date</c>).
    /// </summary>
    public DateTime? GetScheduleEndDate()
    {
        if (ExpectedEndDate.HasValue && ActualEndDate.HasValue)
            return ExpectedEndDate.Value >= ActualEndDate.Value ? ExpectedEndDate.Value : ActualEndDate.Value;
        return ExpectedEndDate ?? ActualEndDate;
    }

    /// <summary>
    /// Moves this task to start on the day after <paramref name="endDate"/>, preserving time-of-day
    /// and duration (works even when <see cref="ExpectedEndDate"/> is unset).
    /// Per ERPNext PR #69135 (<c>task.py: move_to_start_after</c>).
    /// </summary>
    public void MoveToStartAfter(DateTime endDate)
    {
        if (!ExpectedStartDate.HasValue) return;
        var startDate = ExpectedStartDate.Value;
        var newStartDate = endDate.Date.AddDays(1).Add(startDate.TimeOfDay);
        var shift = newStartDate - startDate;
        ExpectedStartDate = newStartDate;
        if (ExpectedEndDate.HasValue)
        {
            ExpectedEndDate = ExpectedEndDate.Value + shift;
        }
    }

    public void Start()
    {
        if (Status is not (ProjectTaskStatus.Open or ProjectTaskStatus.Overdue or ProjectTaskStatus.PendingReview))
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = ProjectTaskStatus.Working;
        ActualStartDate ??= MalaysiaTime.Now;
    }

    public void SendForReview()
    {
        if (Status is ProjectTaskStatus.Completed or ProjectTaskStatus.Cancelled)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = ProjectTaskStatus.PendingReview;
        ActualStartDate ??= MalaysiaTime.Now;
    }

    public void Complete()
    {
        if (Status is ProjectTaskStatus.Completed or ProjectTaskStatus.Cancelled)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = ProjectTaskStatus.Completed;
        Progress = 100;
        ActualEndDate = MalaysiaTime.Now;
    }

    /// <summary>
    /// Marks this task completed from a submitted Timesheet per ERPNext PR #69632
    /// (<c>timesheet.py: update_task</c>): when transitioning into Completed and no completion date
    /// is recorded yet, sets <see cref="ActualEndDate"/> to the earlier of the last completed time
    /// log's date and today (rather than the later timesheet submission date).
    /// </summary>
    public void CompleteFromTimesheet(DateTime? lastCompletedLogTime, DateTime? asOfDate = null)
    {
        if (Status is ProjectTaskStatus.Completed or ProjectTaskStatus.Cancelled)
            return;

        var today = (asOfDate ?? MalaysiaTime.Now).Date;
        if (!ActualEndDate.HasValue)
        {
            ActualEndDate = lastCompletedLogTime.HasValue && lastCompletedLogTime.Value.Date < today
                ? lastCompletedLogTime.Value.Date
                : today;
        }

        Status = ProjectTaskStatus.Completed;
        Progress = 100;
    }

    /// <summary>
    /// Refreshes actual hours, dates and status from all submitted time logs of this task
    /// (ERPNext task.py update_time_and_costing and timesheet.py get_task_status): any log marked completed
    /// finishes the task, other logs put it in progress, none reopens it. A task already Completed or
    /// Cancelled keeps its status and end date.
    /// </summary>
    public void ApplyTimeLogs(IReadOnlyCollection<TimesheetDetail> logs)
    {
        ActualHours = logs.Sum(l => l.Hours);
        if (logs.Count > 0) ActualStartDate = logs.Min(l => l.FromTime);

        if (Status is ProjectTaskStatus.Completed or ProjectTaskStatus.Cancelled) return;

        var completed = logs.Where(l => l.IsCompleted).ToList();
        if (completed.Count > 0)
        {
            ActualEndDate = null;
            CompleteFromTimesheet(completed.Max(l => l.ToTime));
            return;
        }

        ActualEndDate = logs.Count > 0 ? logs.Max(l => l.ToTime) : null;
        if (logs.Count == 0) ActualStartDate = null;
        Status = logs.Count > 0 ? ProjectTaskStatus.Working : ProjectTaskStatus.Open;
    }

    public void Cancel()
    {
        if (Status == ProjectTaskStatus.Completed)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = ProjectTaskStatus.Cancelled;
    }

    public void Reopen()
    {
        if (Status is not (ProjectTaskStatus.Completed or ProjectTaskStatus.Cancelled or ProjectTaskStatus.PendingReview))
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = ProjectTaskStatus.Open;
        Progress = 0;
        ActualEndDate = null;
    }

    public void MarkOverdue()
    {
        if (Status is ProjectTaskStatus.Open or ProjectTaskStatus.Working or ProjectTaskStatus.PendingReview)
            Status = ProjectTaskStatus.Overdue;
    }

    /// <summary>
    /// Updates the task workflow status with validation.
    /// Supports Kanban board movements across lifecycle states.
    /// </summary>
    public void SetStatus(ProjectTaskStatus newStatus)
    {
        if (Status == newStatus) return;

        switch (newStatus)
        {
            case ProjectTaskStatus.Open:
                Reopen();
                break;
            case ProjectTaskStatus.Working:
                Start();
                break;
            case ProjectTaskStatus.PendingReview:
                SendForReview();
                break;
            case ProjectTaskStatus.Completed:
                Complete();
                break;
            case ProjectTaskStatus.Cancelled:
                Cancel();
                break;
            case ProjectTaskStatus.Overdue:
                MarkOverdue();
                break;
            default:
                throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        }
    }
}
