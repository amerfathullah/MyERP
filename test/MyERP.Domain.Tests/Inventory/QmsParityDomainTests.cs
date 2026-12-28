using System;
using MyERP.Inventory.BackgroundJobs;
using MyERP.Inventory.Entities;
using Shouldly;
using Xunit;

namespace MyERP.Inventory;

public class QmsParityDomainTests
{
    [Fact]
    public void QualityReview_EvaluateStatus_StaysOpenWhileAnyObjectiveIsOpen_EvenIfAnotherFailed()
    {
        var review = new QualityReview(Guid.NewGuid(), Guid.NewGuid(), DateTime.UtcNow.Date);

        review.AddObjective(new QualityReviewObjective(Guid.NewGuid(), review.Id, "Yield", 99m, "%")
        {
            Status = QualityReviewStatus.Failed,
        });
        review.Status.ShouldBe(QualityReviewStatus.Failed);

        // Adding an Open objective keeps parent Review Open per ERPNext quality_review.py set_status()
        review.AddObjective(new QualityReviewObjective(Guid.NewGuid(), review.Id, "Visual", 100m, "%")
        {
            Status = QualityReviewStatus.Open,
        });
        review.Status.ShouldBe(QualityReviewStatus.Open);

        review.Objectives[1].Status = QualityReviewStatus.Passed;
        review.EvaluateStatus();
        review.Status.ShouldBe(QualityReviewStatus.Failed);

        review.ClearObjectives();
        review.Status.ShouldBe(QualityReviewStatus.Open);
    }

    [Fact]
    public void QualityAction_EvaluateStatus_RollsBetweenResolvedAndOpen_ButRespectsClosed()
    {
        var action = new QualityAction(Guid.NewGuid(), Guid.NewGuid(), QualityActionType.Corrective, "Defect spike");

        action.AddResolution(new QualityActionResolution(Guid.NewGuid(), action.Id, "P1", "R1")
        {
            Status = QualityActionStatus.Resolved,
        });
        action.Status.ShouldBe(QualityActionStatus.Resolved);

        action.AddResolution(new QualityActionResolution(Guid.NewGuid(), action.Id, "P2", "R2")
        {
            Status = QualityActionStatus.Open,
        });
        action.Status.ShouldBe(QualityActionStatus.Open);

        action.Close();
        action.EvaluateStatus();
        action.Status.ShouldBe(QualityActionStatus.Closed);
    }

    [Fact]
    public void QualityReviewJob_IsGoalDueOnDate_MatchesDailyWeeklyMonthlyQuarterlyAndClamping()
    {
        var daily = new QualityGoal(Guid.NewGuid(), "Daily Goal", "Daily", 99m);
        QualityReviewJob.IsGoalDueOnDate(daily, new DateTime(2026, 2, 15)).ShouldBeTrue();

        var disabled = new QualityGoal(Guid.NewGuid(), "Disabled Goal", "Daily", 99m) { IsEnabled = false };
        QualityReviewJob.IsGoalDueOnDate(disabled, new DateTime(2026, 2, 15)).ShouldBeFalse();

        var weekly = new QualityGoal(Guid.NewGuid(), "Weekly Goal", "Weekly", 99m) { Weekday = "Monday" };
        QualityReviewJob.IsGoalDueOnDate(weekly, new DateTime(2026, 12, 28)).ShouldBeTrue(); // Monday
        QualityReviewJob.IsGoalDueOnDate(weekly, new DateTime(2026, 12, 29)).ShouldBeFalse();

        // DayOfMonth = 30 clamps to Feb 28 in non-leap year (ERPNext is_review_date)
        var monthly = new QualityGoal(Guid.NewGuid(), "Monthly Goal", "Monthly", 99m) { DayOfMonth = 30 };
        QualityReviewJob.IsGoalDueOnDate(monthly, new DateTime(2026, 2, 28)).ShouldBeTrue();
        QualityReviewJob.IsGoalDueOnDate(monthly, new DateTime(2026, 2, 27)).ShouldBeFalse();

        // Quarterly fires only in Jan, Apr, Jul, Oct
        var quarterly = new QualityGoal(Guid.NewGuid(), "Quarterly Goal", "Quarterly", 99m) { DayOfMonth = 15 };
        QualityReviewJob.IsGoalDueOnDate(quarterly, new DateTime(2026, 4, 15)).ShouldBeTrue();
        QualityReviewJob.IsGoalDueOnDate(quarterly, new DateTime(2026, 5, 15)).ShouldBeFalse();
    }
}
