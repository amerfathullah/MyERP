using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MyERP.Inventory.Entities;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Inventory.BackgroundJobs;

/// <summary>
/// Background job that auto-creates scheduled Quality Reviews for enabled Quality Goals
/// (Daily / Weekly / Monthly / Quarterly) and re-evaluates status for active Quality Reviews.
/// Per ERPNext: quality_review.review() (daily scheduler).
/// </summary>
public class QualityReviewJob : AsyncBackgroundJob<QualityReviewJobArgs>, ITransientDependency
{
    private static readonly HashSet<int> QuarterStartMonths = new() { 1, 4, 7, 10 };

    private readonly IRepository<QualityReview, Guid> _repository;
    private readonly IRepository<QualityGoal, Guid>? _goalRepository;
    private readonly ILogger<QualityReviewJob> _logger;

    public QualityReviewJob(
        IRepository<QualityReview, Guid> repository,
        ILogger<QualityReviewJob> logger)
        : this(repository, logger, null)
    {
    }

    public QualityReviewJob(
        IRepository<QualityReview, Guid> repository,
        ILogger<QualityReviewJob> logger,
        IRepository<QualityGoal, Guid>? goalRepository)
    {
        _repository = repository;
        _logger = logger;
        _goalRepository = goalRepository;
    }

    public override async Task ExecuteAsync(QualityReviewJobArgs args)
    {
        var asOfDate = (args.AsOfDate ?? MalaysiaTime.Now).Date;
        _logger.LogInformation("QualityReviewJob: Running scheduled quality reviews for {Date}", asOfDate);

        var createdCount = 0;
        if (_goalRepository != null)
        {
            var goalQuery = await _goalRepository.GetQueryableAsync();
            var enabledGoals = goalQuery != null
                ? goalQuery.Where(g => g.IsEnabled).ToList()
                : new List<QualityGoal>();

            var reviewQuery = await _repository.GetQueryableAsync();
            var existingGoalIdsOnDate = reviewQuery != null
                ? reviewQuery
                    .Where(r => r.ReviewDate >= asOfDate && r.ReviewDate < asOfDate.AddDays(1))
                    .Select(r => r.QualityGoalId)
                    .ToHashSet()
                : new HashSet<Guid>();

            foreach (var goal in enabledGoals)
            {
                if (!IsGoalDueOnDate(goal, asOfDate) || existingGoalIdsOnDate.Contains(goal.Id))
                {
                    continue;
                }

                var review = new QualityReview(Guid.NewGuid(), goal.Id, asOfDate, goal.TenantId ?? args.TenantId)
                {
                    ProcedureId = goal.ProcedureId,
                };
                foreach (var obj in goal.Objectives)
                {
                    review.AddObjective(new QualityReviewObjective(Guid.NewGuid(), review.Id, obj.Objective, obj.Target, obj.Uom));
                }

                await _repository.InsertAsync(review, autoSave: true);
                existingGoalIdsOnDate.Add(goal.Id);
                createdCount++;
            }
        }

        var query = await _repository.GetQueryableAsync();
        var openReviews = query != null
            ? query.Where(r => r.Status == QualityReviewStatus.Open).ToList()
            : new List<QualityReview>();

        var updatedCount = 0;
        foreach (var review in openReviews)
        {
            var prevStatus = review.Status;
            review.EvaluateStatus();
            if (review.Status != prevStatus)
            {
                await _repository.UpdateAsync(review);
                updatedCount++;
            }
        }

        _logger.LogInformation(
            "QualityReviewJob: Created {Created} scheduled reviews and re-evaluated {Updated} of {Total} open reviews",
            createdCount, updatedCount, openReviews.Count);
    }

    /// <summary>Matches ERPNext quality_review.py review() + is_review_date() + get_quarter().</summary>
    public static bool IsGoalDueOnDate(QualityGoal goal, DateTime date)
    {
        if (!goal.IsEnabled || string.IsNullOrWhiteSpace(goal.Frequency))
        {
            return false;
        }

        if (string.Equals(goal.Frequency, "Daily", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(goal.Frequency, "Weekly", StringComparison.OrdinalIgnoreCase))
        {
            return !string.IsNullOrWhiteSpace(goal.Weekday)
                && string.Equals(goal.Weekday.Trim(), date.DayOfWeek.ToString(), StringComparison.OrdinalIgnoreCase);
        }

        if (string.Equals(goal.Frequency, "Monthly", StringComparison.OrdinalIgnoreCase))
        {
            return IsReviewDayOfMonth(goal.DayOfMonth, date);
        }

        if (string.Equals(goal.Frequency, "Quarterly", StringComparison.OrdinalIgnoreCase))
        {
            return QuarterStartMonths.Contains(date.Month) && IsReviewDayOfMonth(goal.DayOfMonth, date);
        }

        return false;
    }

    private static bool IsReviewDayOfMonth(int? goalDay, DateTime date)
    {
        if (!goalDay.HasValue || goalDay.Value <= 0)
        {
            return false;
        }

        var lastDayOfMonth = DateTime.DaysInMonth(date.Year, date.Month);
        return Math.Min(goalDay.Value, lastDayOfMonth) == date.Day;
    }
}

public class QualityReviewJobArgs
{
    public Guid CompanyId { get; set; }
    public Guid? TenantId { get; set; }
    public DateTime? AsOfDate { get; set; }
}
