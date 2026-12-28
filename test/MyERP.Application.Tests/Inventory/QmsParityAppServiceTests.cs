using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core.Entities;
using MyERP.Inventory.BackgroundJobs;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Inventory;

public abstract class QmsParityAppServiceTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    private async Task<Guid> GetOrCreateCompanyIdAsync()
    {
        var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
        var existing = (await companyRepo.GetListAsync()).FirstOrDefault();
        if (existing != null) return existing.Id;

        var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "QMS Parity Co"), autoSave: true);
        return company.Id;
    }

    [Fact]
    public async Task QualityReview_ValidatesObjectivesAgainstGoal_SupportsUpdateDelete_AndScheduledJob()
    {
        var service = GetRequiredService<IQualityManagementAppService>();
        var job = GetRequiredService<QualityReviewJob>();

        Guid goalId = Guid.Empty;
        Guid reviewId = Guid.Empty;
        var scheduledDate = new DateTime(2026, 4, 15, 0, 0, 0, DateTimeKind.Utc);

        await WithUnitOfWorkAsync(async () =>
        {
            var goal = await service.CreateGoalAsync(new CreateUpdateQualityGoalDto
            {
                Name = "QMS_Parity_Quarterly_Goal",
                Frequency = "Quarterly",
                DayOfMonth = 15,
                TargetValue = 98m,
                IsEnabled = true,
                Objectives = new List<CreateUpdateQualityGoalObjectiveDto>
                {
                    new() { Objective = "First Pass Yield", Target = 99m, Uom = "%" },
                    new() { Objective = "Scrap Rate", Target = 1m, Uom = "%" },
                },
            });
            goalId = goal.Id;

            // Rejects objective not in parent Goal (ERPNext validate_objectives)
            var invalidEx = await Should.ThrowAsync<BusinessException>(() => service.CreateReviewAsync(new CreateQualityReviewDto
            {
                QualityGoalId = goalId,
                ReviewDate = scheduledDate.AddDays(-1),
                Objectives = new List<CreateQualityReviewObjectiveDto>
                {
                    new() { Objective = "Invented Objective", Target = 10m, Status = QualityReviewStatus.Passed },
                },
            }));
            invalidEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

            // Auto-populates objectives from Goal when none supplied
            var created = await service.CreateReviewAsync(new CreateQualityReviewDto
            {
                QualityGoalId = goalId,
                ReviewDate = scheduledDate.AddDays(-2),
            });
            reviewId = created.Id;
            created.Status.ShouldBe(QualityReviewStatus.Open);
            created.Objectives.Count.ShouldBe(2);
        });

        await WithUnitOfWorkAsync(async () =>
        {
            // Update objectives: one Failed + one Open stays Open per ERPNext set_status()
            var partial = await service.UpdateReviewAsync(reviewId, new CreateQualityReviewDto
            {
                QualityGoalId = goalId,
                ReviewDate = scheduledDate.AddDays(-2),
                Notes = "Partial review",
                Objectives = new List<CreateQualityReviewObjectiveDto>
                {
                    new() { Objective = "First Pass Yield", Target = 99m, Actual = 95m, Status = QualityReviewStatus.Failed },
                    new() { Objective = "Scrap Rate", Target = 1m, Status = QualityReviewStatus.Open },
                },
            });
            partial.Status.ShouldBe(QualityReviewStatus.Open);

            // Complete remaining objective -> rolls up to Failed
            var completed = await service.UpdateReviewAsync(reviewId, new CreateQualityReviewDto
            {
                QualityGoalId = goalId,
                ReviewDate = scheduledDate.AddDays(-2),
                Notes = "Finalized",
                Objectives = new List<CreateQualityReviewObjectiveDto>
                {
                    new() { Objective = "First Pass Yield", Target = 99m, Actual = 95m, Status = QualityReviewStatus.Failed },
                    new() { Objective = "Scrap Rate", Target = 1m, Actual = 0.5m, Status = QualityReviewStatus.Passed },
                },
            });
            completed.Status.ShouldBe(QualityReviewStatus.Failed);

            await service.DeleteReviewAsync(reviewId);
        });

        // Scheduled job creates review for matching Quarterly goal and stays idempotent on second run
        await WithUnitOfWorkAsync(async () =>
        {
            await job.ExecuteAsync(new QualityReviewJobArgs { AsOfDate = scheduledDate });
            await job.ExecuteAsync(new QualityReviewJobArgs { AsOfDate = scheduledDate });
        });

        await WithUnitOfWorkAsync(async () =>
        {
            var list = await service.GetReviewListAsync(new Volo.Abp.Application.Dtos.PagedAndSortedResultRequestDto { MaxResultCount = 100 });
            var scheduled = list.Items.Where(r => r.QualityGoalId == goalId && r.ReviewDate.Date == scheduledDate.Date).ToList();
            scheduled.Count.ShouldBe(1);
            scheduled[0].Objectives.Count.ShouldBe(2);
        });
    }

    [Fact]
    public async Task QualityAction_ResolutionsStatusRollup_Reopen_AndDelete()
    {
        var service = GetRequiredService<IQualityManagementAppService>();

        await WithUnitOfWorkAsync(async () =>
        {
            var companyId = await GetOrCreateCompanyIdAsync();

            var created = await service.CreateActionAsync(new CreateUpdateQualityActionDto
            {
                CompanyId = companyId,
                ActionType = QualityActionType.Corrective,
                ProblemDescription = "Dimension drift on CNC-2",
                Resolutions = new List<CreateQualityActionResolutionDto>
                {
                    new() { Problem = "Tool wear", ResolutionDetails = "Replace carbide insert", Status = QualityActionStatus.Resolved },
                },
            });
            created.Status.ShouldBe(QualityActionStatus.Resolved);

            var reopenedViaResolution = await service.UpdateActionAsync(created.Id, new CreateUpdateQualityActionDto
            {
                CompanyId = companyId,
                ActionType = QualityActionType.Corrective,
                ProblemDescription = "Dimension drift on CNC-2",
                Resolutions = new List<CreateQualityActionResolutionDto>
                {
                    new() { Problem = "Tool wear", ResolutionDetails = "Replace carbide insert", Status = QualityActionStatus.Resolved },
                    new() { Problem = "Coolant flow", ResolutionDetails = "Inspect pump", Status = QualityActionStatus.Open },
                },
            });
            reopenedViaResolution.Status.ShouldBe(QualityActionStatus.Open);

            var closed = await service.CloseActionAsync(created.Id);
            closed.Status.ShouldBe(QualityActionStatus.Closed);

            var reopened = await service.ReopenActionAsync(created.Id);
            reopened.Status.ShouldBe(QualityActionStatus.Open);

            await service.DeleteActionAsync(created.Id);
        });
    }

    [Fact]
    public async Task QualityMeeting_Update_CloseGuard_Reopen_AndDelete()
    {
        var service = GetRequiredService<IQualityManagementAppService>();

        await WithUnitOfWorkAsync(async () =>
        {
            var companyId = await GetOrCreateCompanyIdAsync();

            var meeting = await service.CreateMeetingAsync(new CreateUpdateQualityMeetingDto
            {
                CompanyId = companyId,
                MeetingDate = DateTime.UtcNow.Date,
                Chairperson = "QA Director",
                Agendas = new List<string> { "Audit prep" },
            });

            var updated = await service.UpdateMeetingAsync(meeting.Id, new CreateUpdateQualityMeetingDto
            {
                CompanyId = companyId,
                MeetingDate = DateTime.UtcNow.Date,
                Chairperson = "QA Director",
                Attendees = "QA, Prod",
                Agendas = new List<string> { "Audit prep", "CAPA review" },
                Minutes = new List<CreateQualityMeetingMinutesDto>
                {
                    new() { Discussion = "Reviewed open CAPAs", ActionPlan = "Close by Friday" },
                },
            });
            updated.Agendas.Count.ShouldBe(2);
            updated.Minutes.Count.ShouldBe(1);

            await service.CloseMeetingAsync(meeting.Id);

            // Editing a Closed meeting is blocked until reopened
            var closedEx = await Should.ThrowAsync<BusinessException>(() => service.UpdateMeetingAsync(meeting.Id, new CreateUpdateQualityMeetingDto
            {
                CompanyId = companyId,
                MeetingDate = DateTime.UtcNow.Date,
                Chairperson = "Changed",
            }));
            closedEx.Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);

            var reopened = await service.ReopenMeetingAsync(meeting.Id);
            reopened.Status.ShouldBe(QualityMeetingStatus.Open);

            await service.DeleteMeetingAsync(meeting.Id);
        });
    }

    [Fact]
    public async Task QualityFeedback_TemplateValidation_DefaultUser_Update_AndDeleteGuard()
    {
        var service = GetRequiredService<IQualityManagementAppService>();

        await WithUnitOfWorkAsync(async () =>
        {
            var companyId = await GetOrCreateCompanyIdAsync();

            var tpl = await service.CreateFeedbackTemplateAsync(new CreateUpdateQualityFeedbackTemplateDto
            {
                TemplateName = "QMS_Post_Delivery_Survey",
                Parameters = new List<string> { "Packaging", "Timeliness" },
            });

            var dupEx = await Should.ThrowAsync<BusinessException>(() => service.CreateFeedbackTemplateAsync(new CreateUpdateQualityFeedbackTemplateDto
            {
                TemplateName = "qms_post_delivery_survey",
            }));
            dupEx.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);

            var updatedTpl = await service.UpdateFeedbackTemplateAsync(tpl.Id, new CreateUpdateQualityFeedbackTemplateDto
            {
                TemplateName = "QMS_Post_Delivery_Survey",
                Parameters = new List<string> { "Packaging", "Timeliness", "Communication" },
            });
            updatedTpl.Parameters.Count.ShouldBe(3);

            // Invalid parameter rejected (ERPNext validate_parameters)
            var badParamEx = await Should.ThrowAsync<BusinessException>(() => service.CreateFeedbackAsync(new CreateQualityFeedbackDto
            {
                CompanyId = companyId,
                DocumentType = QualityFeedbackDocumentType.Customer,
                DocumentName = "CUST-001",
                TemplateId = tpl.Id,
                Parameters = new List<CreateQualityFeedbackParameterDto>
                {
                    new() { Parameter = "Unknown Metric", Rating = 4 },
                },
            }));
            badParamEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

            // Blank DocumentName defaults to User + auto-populates parameters from Template
            var fb = await service.CreateFeedbackAsync(new CreateQualityFeedbackDto
            {
                CompanyId = companyId,
                DocumentType = QualityFeedbackDocumentType.Customer,
                DocumentName = "",
                TemplateId = tpl.Id,
            });
            fb.DocumentType.ShouldBe(QualityFeedbackDocumentType.User);
            fb.DocumentName.ShouldNotBeNullOrWhiteSpace();
            fb.Parameters.Count.ShouldBe(3);

            // Cannot delete template referenced by feedback
            var delTplEx = await Should.ThrowAsync<BusinessException>(() => service.DeleteFeedbackTemplateAsync(tpl.Id));
            delTplEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

            // Update feedback with valid parameter ratings
            var updatedFb = await service.UpdateFeedbackAsync(fb.Id, new CreateQualityFeedbackDto
            {
                CompanyId = companyId,
                DocumentType = QualityFeedbackDocumentType.Customer,
                DocumentName = "Acme Sdn Bhd",
                TemplateId = tpl.Id,
                Remarks = "Great delivery",
                Parameters = new List<CreateQualityFeedbackParameterDto>
                {
                    new() { Parameter = "Packaging", Rating = 5 },
                    new() { Parameter = "Timeliness", Rating = 4 },
                },
            });
            updatedFb.DocumentName.ShouldBe("Acme Sdn Bhd");
            updatedFb.Parameters.Count.ShouldBe(2);

            await service.DeleteFeedbackAsync(fb.Id);
            await service.DeleteFeedbackTemplateAsync(tpl.Id);
        });
    }
}
