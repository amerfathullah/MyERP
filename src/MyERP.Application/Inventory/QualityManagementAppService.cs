using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Permissions;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Inventory;

[Authorize]
public class QualityManagementAppService : MyERPAppService, IQualityManagementAppService
{
    private readonly IRepository<QualityGoal, Guid> _goalRepository;
    private readonly IRepository<QualityAction, Guid> _actionRepository;
    private readonly IRepository<QualityReview, Guid> _reviewRepository;
    private readonly IRepository<QualityProcedure, Guid> _procedureRepository;
    private readonly IRepository<NonConformance, Guid> _nonConformanceRepository;
    private readonly IRepository<QualityMeeting, Guid> _meetingRepository;
    private readonly IRepository<QualityFeedbackTemplate, Guid> _feedbackTemplateRepository;
    private readonly IRepository<QualityFeedback, Guid> _feedbackRepository;
    private readonly QualityGoalTrackingService _goalTrackingService;

    public QualityManagementAppService(
        IRepository<QualityGoal, Guid> goalRepository,
        IRepository<QualityAction, Guid> actionRepository,
        IRepository<QualityReview, Guid> reviewRepository,
        IRepository<QualityProcedure, Guid> procedureRepository,
        IRepository<NonConformance, Guid> nonConformanceRepository,
        IRepository<QualityMeeting, Guid> meetingRepository,
        IRepository<QualityFeedbackTemplate, Guid> feedbackTemplateRepository,
        IRepository<QualityFeedback, Guid> feedbackRepository,
        QualityGoalTrackingService goalTrackingService)
    {
        _goalRepository = goalRepository;
        _actionRepository = actionRepository;
        _reviewRepository = reviewRepository;
        _procedureRepository = procedureRepository;
        _nonConformanceRepository = nonConformanceRepository;
        _meetingRepository = meetingRepository;
        _feedbackTemplateRepository = feedbackTemplateRepository;
        _feedbackRepository = feedbackRepository;
        _goalTrackingService = goalTrackingService;
    }

    // ─── Quality Goal ──────────────────────────────────────────────────
    [Authorize(MyERPPermissions.QualityGoals.Default)]
    public async Task<QualityGoalDto> GetGoalAsync(Guid id)
    {
        var entity = await _goalRepository.GetAsync(id);
        return new QualityGoalMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.QualityGoals.Default)]
    public async Task<PagedResultDto<QualityGoalDto>> GetGoalListAsync(PagedAndSortedResultRequestDto input)
    {
        var query = await _goalRepository.GetQueryableAsync();
        var totalCount = await AsyncExecuter.CountAsync(query);
        var entities = await AsyncExecuter.ToListAsync(
            query.OrderBy(x => x.Name)
                 .Skip(input.SkipCount)
                 .Take(input.MaxResultCount)
        );
        return new PagedResultDto<QualityGoalDto>(
            totalCount,
            entities.Select(e => new QualityGoalMapper().Map(e)).ToList()
        );
    }

    [Authorize(MyERPPermissions.QualityGoals.Create)]
    public async Task<QualityGoalDto> CreateGoalAsync(CreateUpdateQualityGoalDto input)
    {
        var entity = new QualityGoal(GuidGenerator.Create(), input.Name, input.Frequency, input.TargetValue, CurrentTenant.Id)
        {
            Goal = input.Goal,
            Uom = input.Uom,
            ResponsibleUserId = input.ResponsibleUserId,
            ProcedureId = input.ProcedureId,
            Weekday = input.Weekday,
            DayOfMonth = input.DayOfMonth,
            IsEnabled = input.IsEnabled
        };

        if (input.Objectives != null)
        {
            foreach (var obj in input.Objectives)
            {
                entity.AddObjective(new QualityGoalObjective(GuidGenerator.Create(), entity.Id, obj.Objective, obj.Target, obj.Uom));
            }
        }

        await _goalRepository.InsertAsync(entity);
        return new QualityGoalMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.QualityGoals.Edit)]
    public async Task<QualityGoalDto> UpdateGoalAsync(Guid id, CreateUpdateQualityGoalDto input)
    {
        var entity = await _goalRepository.GetAsync(id);
        entity.Name = input.Name;
        entity.Goal = input.Goal;
        entity.Frequency = input.Frequency;
        entity.TargetValue = input.TargetValue;
        entity.Uom = input.Uom;
        entity.ResponsibleUserId = input.ResponsibleUserId;
        entity.ProcedureId = input.ProcedureId;
        entity.Weekday = input.Weekday;
        entity.DayOfMonth = input.DayOfMonth;
        entity.IsEnabled = input.IsEnabled;

        entity.ClearObjectives();
        if (input.Objectives != null)
        {
            foreach (var obj in input.Objectives)
            {
                entity.AddObjective(new QualityGoalObjective(GuidGenerator.Create(), entity.Id, obj.Objective, obj.Target, obj.Uom));
            }
        }

        await _goalRepository.UpdateAsync(entity);
        return new QualityGoalMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.QualityGoals.Delete)]
    public async Task DeleteGoalAsync(Guid id)
    {
        await _goalRepository.DeleteAsync(id);
    }

    /// <summary>
    /// Creates a Quality Review for this Goal and auto-determines Pass/Fail against the Goal's
    /// TargetValue (QualityGoalTrackingService.EvaluateGoalAsync) — an alternative to the manual
    /// CreateReviewAsync + user-judged EvaluateReviewAsync two-step flow.
    /// </summary>
    [Authorize(MyERPPermissions.QualityGoals.Edit)]
    public async Task<QualityReviewDto> EvaluateGoalAsync(Guid id, EvaluateGoalDto input)
    {
        var review = await _goalTrackingService.EvaluateGoalAsync(id, input.ActualValue, input.ReviewDate, input.Notes);
        return new QualityReviewMapper().Map(review);
    }

    // ─── Quality Review ────────────────────────────────────────────────
    [Authorize(MyERPPermissions.QualityReviews.Default)]
    public async Task<QualityReviewDto> GetReviewAsync(Guid id)
    {
        var entity = await _reviewRepository.GetAsync(id);
        return new QualityReviewMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.QualityReviews.Default)]
    public async Task<PagedResultDto<QualityReviewDto>> GetReviewListAsync(PagedAndSortedResultRequestDto input)
    {
        var query = await _reviewRepository.GetQueryableAsync();
        var totalCount = await AsyncExecuter.CountAsync(query);
        var entities = await AsyncExecuter.ToListAsync(
            query.OrderByDescending(x => x.ReviewDate)
                 .Skip(input.SkipCount)
                 .Take(input.MaxResultCount)
        );
        return new PagedResultDto<QualityReviewDto>(
            totalCount,
            entities.Select(e => new QualityReviewMapper().Map(e)).ToList()
        );
    }

    [Authorize(MyERPPermissions.QualityReviews.Create)]
    public async Task<QualityReviewDto> CreateReviewAsync(CreateQualityReviewDto input)
    {
        var goal = await _goalRepository.FindAsync(input.QualityGoalId)
            ?? throw new BusinessException(MyERPDomainErrorCodes.EntityNotFound)
                .WithData("detail", "Selected Quality Goal does not exist.");

        var entity = new QualityReview(GuidGenerator.Create(), input.QualityGoalId, input.ReviewDate, CurrentTenant.Id)
        {
            ProcedureId = input.ProcedureId ?? goal.ProcedureId,
            ActualValue = input.ActualValue,
            Notes = input.Notes,
            ReviewedByUserId = input.ReviewedByUserId
        };

        ApplyReviewObjectives(entity, goal, input.Objectives);

        await _reviewRepository.InsertAsync(entity);
        return new QualityReviewMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.QualityReviews.Edit)]
    public async Task<QualityReviewDto> UpdateReviewAsync(Guid id, CreateQualityReviewDto input)
    {
        var entity = await _reviewRepository.GetAsync(id);
        var goal = await _goalRepository.FindAsync(input.QualityGoalId)
            ?? throw new BusinessException(MyERPDomainErrorCodes.EntityNotFound)
                .WithData("detail", "Selected Quality Goal does not exist.");

        entity.QualityGoalId = input.QualityGoalId;
        entity.ProcedureId = input.ProcedureId ?? goal.ProcedureId;
        entity.ReviewDate = input.ReviewDate;
        entity.ActualValue = input.ActualValue;
        entity.Notes = input.Notes;
        entity.ReviewedByUserId = input.ReviewedByUserId;

        entity.ClearObjectives();
        ApplyReviewObjectives(entity, goal, input.Objectives);

        await _reviewRepository.UpdateAsync(entity);
        return new QualityReviewMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.QualityReviews.Delete)]
    public async Task DeleteReviewAsync(Guid id)
    {
        await _reviewRepository.DeleteAsync(id);
    }

    private void ApplyReviewObjectives(QualityReview entity, QualityGoal goal, List<CreateQualityReviewObjectiveDto>? objectives)
    {
        if (objectives != null && objectives.Count > 0)
        {
            // Per ERPNext quality_review.py validate_objectives(): objective names must belong to parent Goal when defined
            if (goal.Objectives.Count > 0)
            {
                var allowed = goal.Objectives
                    .Select(o => o.Objective.Trim())
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                foreach (var obj in objectives)
                {
                    if (!allowed.Contains((obj.Objective ?? string.Empty).Trim()))
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                            .WithData("detail", $"Objective '{obj.Objective}' is not part of Quality Goal '{goal.Name}'.");
                    }
                }
            }

            foreach (var obj in objectives)
            {
                var reviewObj = new QualityReviewObjective(GuidGenerator.Create(), entity.Id, obj.Objective, obj.Target, obj.Uom)
                {
                    Actual = obj.Actual,
                    Status = obj.Status,
                    Notes = obj.Notes
                };
                entity.AddObjective(reviewObj);
            }
        }
        else if (goal.Objectives.Count > 0)
        {
            foreach (var obj in goal.Objectives)
            {
                entity.AddObjective(new QualityReviewObjective(GuidGenerator.Create(), entity.Id, obj.Objective, obj.Target, obj.Uom));
            }
        }

        entity.EvaluateStatus();
    }

    [Authorize(MyERPPermissions.QualityReviews.Edit)]
    public async Task<QualityReviewDto> EvaluateReviewAsync(Guid id, EvaluateQualityReviewDto input)
    {
        var entity = await _reviewRepository.GetAsync(id);
        if (input.Passed)
        {
            entity.Pass(input.ActualValue, input.Notes);
        }
        else
        {
            entity.Fail(input.ActualValue, input.Notes);
        }
        await _reviewRepository.UpdateAsync(entity);
        return new QualityReviewMapper().Map(entity);
    }

    // ─── Quality Action ────────────────────────────────────────────────
    [Authorize(MyERPPermissions.QualityActions.Default)]
    public async Task<QualityActionDto> GetActionAsync(Guid id)
    {
        var entity = await _actionRepository.GetAsync(id);
        return new QualityActionMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.QualityActions.Default)]
    public async Task<PagedResultDto<QualityActionDto>> GetActionListAsync(PagedAndSortedResultRequestDto input)
    {
        var query = await _actionRepository.GetQueryableAsync();
        var totalCount = await AsyncExecuter.CountAsync(query);
        var entities = await AsyncExecuter.ToListAsync(
            query.OrderByDescending(x => x.CreationTime)
                 .Skip(input.SkipCount)
                 .Take(input.MaxResultCount)
        );
        return new PagedResultDto<QualityActionDto>(
            totalCount,
            entities.Select(e => new QualityActionMapper().Map(e)).ToList()
        );
    }

    [Authorize(MyERPPermissions.QualityActions.Create)]
    public async Task<QualityActionDto> CreateActionAsync(CreateUpdateQualityActionDto input)
    {
        var entity = new QualityAction(GuidGenerator.Create(), input.CompanyId, input.ActionType, input.ProblemDescription, CurrentTenant.Id)
        {
            RelatedQualityGoalId = input.RelatedQualityGoalId,
            RelatedQualityReviewId = input.RelatedQualityReviewId,
            RelatedProcedureId = input.RelatedProcedureId,
            RelatedFeedbackId = input.RelatedFeedbackId,
            AssignedUserId = input.AssignedUserId
        };

        if (input.Resolutions != null)
        {
            foreach (var res in input.Resolutions)
            {
                var item = new QualityActionResolution(GuidGenerator.Create(), entity.Id, res.Problem, res.ResolutionDetails)
                {
                    Status = res.Status
                };
                entity.AddResolution(item);
            }
        }

        await _actionRepository.InsertAsync(entity);
        return new QualityActionMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.QualityActions.Edit)]
    public async Task<QualityActionDto> UpdateActionAsync(Guid id, CreateUpdateQualityActionDto input)
    {
        var entity = await _actionRepository.GetAsync(id);
        entity.CompanyId = input.CompanyId;
        entity.ActionType = input.ActionType;
        entity.ProblemDescription = input.ProblemDescription;
        entity.RelatedQualityGoalId = input.RelatedQualityGoalId;
        entity.RelatedQualityReviewId = input.RelatedQualityReviewId;
        entity.RelatedProcedureId = input.RelatedProcedureId;
        entity.RelatedFeedbackId = input.RelatedFeedbackId;
        entity.AssignedUserId = input.AssignedUserId;

        entity.ClearResolutions();
        if (input.Resolutions != null)
        {
            foreach (var res in input.Resolutions)
            {
                var item = new QualityActionResolution(GuidGenerator.Create(), entity.Id, res.Problem, res.ResolutionDetails)
                {
                    Status = res.Status
                };
                entity.AddResolution(item);
            }
        }

        await _actionRepository.UpdateAsync(entity);
        return new QualityActionMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.QualityActions.Edit)]
    public async Task<QualityActionDto> ResolveActionAsync(Guid id, ResolveQualityActionDto input)
    {
        var entity = await _actionRepository.GetAsync(id);
        entity.Resolve(input.Resolution);
        await _actionRepository.UpdateAsync(entity);
        return new QualityActionMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.QualityActions.Edit)]
    public async Task<QualityActionDto> CloseActionAsync(Guid id)
    {
        var entity = await _actionRepository.GetAsync(id);
        entity.Close();
        await _actionRepository.UpdateAsync(entity);
        return new QualityActionMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.QualityActions.Edit)]
    public async Task<QualityActionDto> ReopenActionAsync(Guid id)
    {
        var entity = await _actionRepository.GetAsync(id);
        entity.Reopen();
        await _actionRepository.UpdateAsync(entity);
        return new QualityActionMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.QualityActions.Delete)]
    public async Task DeleteActionAsync(Guid id)
    {
        await _actionRepository.DeleteAsync(id);
    }

    // ─── Quality Procedure ─────────────────────────────────────────────
    [Authorize(MyERPPermissions.QualityProcedures.Default)]
    public async Task<QualityProcedureDto> GetProcedureAsync(Guid id)
    {
        var entity = await _procedureRepository.GetAsync(id);
        return new QualityProcedureMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.QualityProcedures.Default)]
    public async Task<PagedResultDto<QualityProcedureDto>> GetProcedureListAsync(PagedAndSortedResultRequestDto input)
    {
        var query = await _procedureRepository.GetQueryableAsync();
        var totalCount = await AsyncExecuter.CountAsync(query);
        var entities = await AsyncExecuter.ToListAsync(
            query.OrderBy(x => x.Name)
                 .Skip(input.SkipCount)
                 .Take(input.MaxResultCount)
        );
        return new PagedResultDto<QualityProcedureDto>(
            totalCount,
            entities.Select(e => new QualityProcedureMapper().Map(e)).ToList()
        );
    }

    [Authorize(MyERPPermissions.QualityProcedures.Default)]
    public async Task<List<QualityProcedureDto>> GetProcedureTreeAsync()
    {
        var query = await _procedureRepository.GetQueryableAsync();
        var entities = await AsyncExecuter.ToListAsync(query.OrderBy(x => x.Sequence).ThenBy(x => x.Name));
        return entities.Select(e => new QualityProcedureMapper().Map(e)).ToList();
    }

    [Authorize(MyERPPermissions.QualityProcedures.Create)]
    public async Task<QualityProcedureDto> CreateProcedureAsync(CreateUpdateQualityProcedureDto input)
    {
        var entity = new QualityProcedure(GuidGenerator.Create(), input.Name, input.ParentQualityProcedureId, CurrentTenant.Id)
        {
            IsGroup = input.IsGroup,
            Description = input.Description,
            ProcessOwner = input.ProcessOwner,
            Sequence = input.Sequence
        };

        await SyncProcedureHierarchyAsync(entity, input);

        if (input.Steps != null)
        {
            foreach (var step in input.Steps)
            {
                entity.AddStep(new QualityProcedureStep(GuidGenerator.Create(), entity.Id, step.Description, step.Sequence, step.ChildProcedureId));
            }
        }

        await _procedureRepository.InsertAsync(entity);
        return new QualityProcedureMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.QualityProcedures.Edit)]
    public async Task<QualityProcedureDto> UpdateProcedureAsync(Guid id, CreateUpdateQualityProcedureDto input)
    {
        var entity = await _procedureRepository.GetAsync(id);
        var oldParentId = entity.ParentQualityProcedureId;
        var oldChildProcIds = entity.Steps
            .Where(s => s.ChildProcedureId.HasValue)
            .Select(s => s.ChildProcedureId!.Value)
            .Distinct()
            .ToList();

        entity.Name = input.Name;
        entity.ParentQualityProcedureId = input.ParentQualityProcedureId;
        entity.IsGroup = input.IsGroup;
        entity.Description = input.Description;
        entity.ProcessOwner = input.ProcessOwner;
        entity.Sequence = input.Sequence;

        await SyncProcedureHierarchyAsync(entity, input, oldParentId, oldChildProcIds);

        entity.ClearSteps();
        if (input.Steps != null)
        {
            foreach (var step in input.Steps)
            {
                entity.AddStep(new QualityProcedureStep(GuidGenerator.Create(), entity.Id, step.Description, step.Sequence, step.ChildProcedureId));
            }
        }

        await _procedureRepository.UpdateAsync(entity);
        return new QualityProcedureMapper().Map(entity);
    }

    /// <summary>
    /// Validates procedure parent/child links and auto-promotes non-group parents to group
    /// when adding a child procedure, while keeping parent steps and child parent links in sync
    /// (per ERPNext PR #66953 / commit 4d8f22d4c8).
    /// </summary>
    private async Task SyncProcedureHierarchyAsync(
        QualityProcedure entity,
        CreateUpdateQualityProcedureDto input,
        Guid? oldParentId = null,
        IReadOnlyCollection<Guid>? oldChildProcIds = null)
    {
        if (oldParentId.HasValue && oldParentId != input.ParentQualityProcedureId)
        {
            var oldParent = await _procedureRepository.FindAsync(oldParentId.Value, includeDetails: true);
            if (oldParent != null && oldParent.RemoveStepsByChildProcedureId(entity.Id) > 0)
            {
                await _procedureRepository.UpdateAsync(oldParent);
            }
        }

        if (input.ParentQualityProcedureId.HasValue)
        {
            if (input.ParentQualityProcedureId.Value == entity.Id)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "A quality procedure cannot be its own parent.");
            }

            var parent = await _procedureRepository.FindAsync(input.ParentQualityProcedureId.Value, includeDetails: true);
            if (parent != null)
            {
                var updatedParent = false;
                if (!parent.IsGroup)
                {
                    parent.IsGroup = true;
                    updatedParent = true;
                }

                if (parent.Steps.All(s => s.ChildProcedureId != entity.Id))
                {
                    var nextSequence = parent.Steps.Count > 0 ? parent.Steps.Max(s => s.Sequence) + 1 : 1;
                    parent.AddStep(new QualityProcedureStep(
                        GuidGenerator.Create(), parent.Id, entity.Name, nextSequence, entity.Id));
                    updatedParent = true;
                }

                if (updatedParent)
                {
                    await _procedureRepository.UpdateAsync(parent);
                }
            }
        }

        var currentChildProcIds = input.Steps?
            .Where(s => s.ChildProcedureId.HasValue)
            .Select(s => s.ChildProcedureId!.Value)
            .Distinct()
            .ToList() ?? new List<Guid>();

        if (oldChildProcIds != null && oldChildProcIds.Count > 0)
        {
            var removedChildIds = oldChildProcIds.Except(currentChildProcIds).ToList();
            if (removedChildIds.Count > 0)
            {
                var removedChildren = await _procedureRepository.GetListAsync(
                    p => removedChildIds.Contains(p.Id) && p.ParentQualityProcedureId == entity.Id);
                foreach (var rc in removedChildren)
                {
                    rc.ParentQualityProcedureId = null;
                    await _procedureRepository.UpdateAsync(rc);
                }
            }
        }

        if (currentChildProcIds.Count > 0)
        {
            if (currentChildProcIds.Contains(entity.Id))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "A quality procedure cannot reference itself as a child step.");
            }

            var childProcs = await _procedureRepository.GetListAsync(p => currentChildProcIds.Contains(p.Id));
            foreach (var cp in childProcs)
            {
                if (cp.ParentQualityProcedureId.HasValue && cp.ParentQualityProcedureId.Value != entity.Id)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Quality procedure '{cp.Name}' already belongs to another parent procedure. A procedure can only belong to one parent.");
                }
            }

            entity.IsGroup = true;
            foreach (var cp in childProcs)
            {
                if (cp.ParentQualityProcedureId != entity.Id)
                {
                    cp.ParentQualityProcedureId = entity.Id;
                    await _procedureRepository.UpdateAsync(cp);
                }
            }
        }
    }

    [Authorize(MyERPPermissions.QualityProcedures.Delete)]
    public async Task DeleteProcedureAsync(Guid id)
    {
        // Clear child procedure references from other procedure steps (Gotcha #830 / #831)
        var allProcedures = await _procedureRepository.GetListAsync(includeDetails: true);
        foreach (var proc in allProcedures)
        {
            var hasMatchingStep = proc.Steps.Any(s => s.ChildProcedureId == id);
            if (hasMatchingStep)
            {
                foreach (var step in proc.Steps.Where(s => s.ChildProcedureId == id))
                {
                    step.ChildProcedureId = null;
                }
                await _procedureRepository.UpdateAsync(proc);
            }
        }

        await _procedureRepository.DeleteAsync(id);
    }

    // ─── Non-Conformance ───────────────────────────────────────────────
    [Authorize(MyERPPermissions.NonConformances.Default)]
    public async Task<NonConformanceDto> GetNonConformanceAsync(Guid id)
    {
        var entity = await _nonConformanceRepository.GetAsync(id);
        return new NonConformanceMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.NonConformances.Default)]
    public async Task<PagedResultDto<NonConformanceDto>> GetNonConformanceListAsync(PagedAndSortedResultRequestDto input)
    {
        var query = await _nonConformanceRepository.GetQueryableAsync();
        var totalCount = await AsyncExecuter.CountAsync(query);
        var entities = await AsyncExecuter.ToListAsync(
            query.OrderByDescending(x => x.CreationTime)
                 .Skip(input.SkipCount)
                 .Take(input.MaxResultCount)
        );
        return new PagedResultDto<NonConformanceDto>(
            totalCount,
            entities.Select(e => new NonConformanceMapper().Map(e)).ToList()
        );
    }

    [Authorize(MyERPPermissions.NonConformances.Create)]
    public async Task<NonConformanceDto> CreateNonConformanceAsync(CreateUpdateNonConformanceDto input)
    {
        var entity = new NonConformance(GuidGenerator.Create(), input.CompanyId, input.Subject, input.ProcedureId, CurrentTenant.Id)
        {
            ProcessOwner = input.ProcessOwner,
            Details = input.Details,
            CorrectiveAction = input.CorrectiveAction,
            PreventiveAction = input.PreventiveAction
        };
        await _nonConformanceRepository.InsertAsync(entity);
        return new NonConformanceMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.NonConformances.Edit)]
    public async Task<NonConformanceDto> UpdateNonConformanceAsync(Guid id, CreateUpdateNonConformanceDto input)
    {
        var entity = await _nonConformanceRepository.GetAsync(id);
        entity.Subject = input.Subject;
        entity.ProcedureId = input.ProcedureId;
        entity.ProcessOwner = input.ProcessOwner;
        entity.Details = input.Details;
        entity.CorrectiveAction = input.CorrectiveAction;
        entity.PreventiveAction = input.PreventiveAction;

        await _nonConformanceRepository.UpdateAsync(entity);
        return new NonConformanceMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.NonConformances.Edit)]
    public async Task<NonConformanceDto> ResolveNonConformanceAsync(Guid id, ResolveNonConformanceDto input)
    {
        var entity = await _nonConformanceRepository.GetAsync(id);
        entity.Resolve(input.CorrectiveAction, input.PreventiveAction);
        await _nonConformanceRepository.UpdateAsync(entity);
        return new NonConformanceMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.NonConformances.Edit)]
    public async Task<NonConformanceDto> CancelNonConformanceAsync(Guid id)
    {
        var entity = await _nonConformanceRepository.GetAsync(id);
        entity.Cancel();
        await _nonConformanceRepository.UpdateAsync(entity);
        return new NonConformanceMapper().Map(entity);
    }

    // ─── Quality Meeting ───────────────────────────────────────────────
    [Authorize(MyERPPermissions.QualityMeetings.Default)]
    public async Task<QualityMeetingDto> GetMeetingAsync(Guid id)
    {
        var entity = await _meetingRepository.GetAsync(id);
        return new QualityMeetingMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.QualityMeetings.Default)]
    public async Task<PagedResultDto<QualityMeetingDto>> GetMeetingListAsync(PagedAndSortedResultRequestDto input)
    {
        var query = await _meetingRepository.GetQueryableAsync();
        var totalCount = await AsyncExecuter.CountAsync(query);
        var entities = await AsyncExecuter.ToListAsync(
            query.OrderByDescending(x => x.MeetingDate)
                 .Skip(input.SkipCount)
                 .Take(input.MaxResultCount)
        );
        return new PagedResultDto<QualityMeetingDto>(
            totalCount,
            entities.Select(e => new QualityMeetingMapper().Map(e)).ToList()
        );
    }

    [Authorize(MyERPPermissions.QualityMeetings.Create)]
    public async Task<QualityMeetingDto> CreateMeetingAsync(CreateUpdateQualityMeetingDto input)
    {
        var entity = new QualityMeeting(GuidGenerator.Create(), input.CompanyId, input.MeetingDate, input.Chairperson, CurrentTenant.Id)
        {
            Attendees = input.Attendees
        };

        if (input.Agendas != null)
        {
            foreach (var a in input.Agendas)
            {
                entity.AddAgenda(new QualityMeetingAgenda(GuidGenerator.Create(), entity.Id, a));
            }
        }

        if (input.Minutes != null)
        {
            foreach (var m in input.Minutes)
            {
                entity.AddMinute(new QualityMeetingMinutes(GuidGenerator.Create(), entity.Id, m.Discussion, m.ActionPlan, m.AssignedUserId));
            }
        }

        await _meetingRepository.InsertAsync(entity);
        return new QualityMeetingMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.QualityMeetings.Edit)]
    public async Task<QualityMeetingDto> UpdateMeetingAsync(Guid id, CreateUpdateQualityMeetingDto input)
    {
        var entity = await _meetingRepository.GetAsync(id);
        if (entity.Status == QualityMeetingStatus.Closed)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Closed Quality Meetings cannot be edited. Reopen the meeting first.");
        }

        entity.CompanyId = input.CompanyId;
        entity.MeetingDate = input.MeetingDate;
        entity.Chairperson = input.Chairperson;
        entity.Attendees = input.Attendees;

        entity.ClearAgendas();
        if (input.Agendas != null)
        {
            foreach (var a in input.Agendas)
            {
                entity.AddAgenda(new QualityMeetingAgenda(GuidGenerator.Create(), entity.Id, a));
            }
        }

        entity.ClearMinutes();
        if (input.Minutes != null)
        {
            foreach (var m in input.Minutes)
            {
                entity.AddMinute(new QualityMeetingMinutes(GuidGenerator.Create(), entity.Id, m.Discussion, m.ActionPlan, m.AssignedUserId));
            }
        }

        await _meetingRepository.UpdateAsync(entity);
        return new QualityMeetingMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.QualityMeetings.Edit)]
    public async Task<QualityMeetingDto> CloseMeetingAsync(Guid id)
    {
        var entity = await _meetingRepository.GetAsync(id);
        entity.Close();
        await _meetingRepository.UpdateAsync(entity);
        return new QualityMeetingMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.QualityMeetings.Edit)]
    public async Task<QualityMeetingDto> ReopenMeetingAsync(Guid id)
    {
        var entity = await _meetingRepository.GetAsync(id);
        entity.Reopen();
        await _meetingRepository.UpdateAsync(entity);
        return new QualityMeetingMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.QualityMeetings.Delete)]
    public async Task DeleteMeetingAsync(Guid id)
    {
        await _meetingRepository.DeleteAsync(id);
    }

    // ─── Quality Feedback Template & Feedback ─────────────────────────
    [Authorize(MyERPPermissions.QualityFeedbacks.Default)]
    public async Task<QualityFeedbackTemplateDto> GetFeedbackTemplateAsync(Guid id)
    {
        var entity = await _feedbackTemplateRepository.GetAsync(id);
        return new QualityFeedbackTemplateMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.QualityFeedbacks.Default)]
    public async Task<PagedResultDto<QualityFeedbackTemplateDto>> GetFeedbackTemplateListAsync(PagedAndSortedResultRequestDto input)
    {
        var query = await _feedbackTemplateRepository.GetQueryableAsync();
        var totalCount = await AsyncExecuter.CountAsync(query);
        var entities = await AsyncExecuter.ToListAsync(
            query.OrderBy(x => x.TemplateName)
                 .Skip(input.SkipCount)
                 .Take(input.MaxResultCount)
        );
        return new PagedResultDto<QualityFeedbackTemplateDto>(
            totalCount,
            entities.Select(e => new QualityFeedbackTemplateMapper().Map(e)).ToList()
        );
    }

    [Authorize(MyERPPermissions.QualityFeedbacks.Create)]
    public async Task<QualityFeedbackTemplateDto> CreateFeedbackTemplateAsync(CreateUpdateQualityFeedbackTemplateDto input)
    {
        await GuardUniqueFeedbackTemplateNameAsync(input.TemplateName, null);

        var entity = new QualityFeedbackTemplate(GuidGenerator.Create(), input.TemplateName, CurrentTenant.Id);
        if (input.Parameters != null)
        {
            foreach (var p in input.Parameters)
            {
                entity.AddParameter(new QualityFeedbackTemplateParameter(GuidGenerator.Create(), entity.Id, p));
            }
        }
        await _feedbackTemplateRepository.InsertAsync(entity);
        return new QualityFeedbackTemplateMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.QualityFeedbacks.Edit)]
    public async Task<QualityFeedbackTemplateDto> UpdateFeedbackTemplateAsync(Guid id, CreateUpdateQualityFeedbackTemplateDto input)
    {
        await GuardUniqueFeedbackTemplateNameAsync(input.TemplateName, id);

        var entity = await _feedbackTemplateRepository.GetAsync(id);
        entity.TemplateName = Check.NotNullOrWhiteSpace(input.TemplateName, nameof(input.TemplateName), QualityManagementConsts.MaxNameLength);
        entity.ClearParameters();
        if (input.Parameters != null)
        {
            foreach (var p in input.Parameters)
            {
                entity.AddParameter(new QualityFeedbackTemplateParameter(GuidGenerator.Create(), entity.Id, p));
            }
        }

        await _feedbackTemplateRepository.UpdateAsync(entity);
        return new QualityFeedbackTemplateMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.QualityFeedbacks.Delete)]
    public async Task DeleteFeedbackTemplateAsync(Guid id)
    {
        var fbQuery = await _feedbackRepository.GetQueryableAsync();
        if (fbQuery != null && fbQuery.Any(f => f.TemplateId == id))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Cannot delete a Quality Feedback Template that is referenced by existing Quality Feedback records.");
        }

        await _feedbackTemplateRepository.DeleteAsync(id);
    }

    private async Task GuardUniqueFeedbackTemplateNameAsync(string templateName, Guid? excludeId)
    {
        var trimmed = Check.NotNullOrWhiteSpace(templateName, nameof(templateName), QualityManagementConsts.MaxNameLength).Trim();
        var query = await _feedbackTemplateRepository.GetQueryableAsync();
        if (query == null) return;

        var existingNames = query
            .Where(t => !excludeId.HasValue || t.Id != excludeId.Value)
            .Select(t => t.TemplateName)
            .ToList();

        if (existingNames.Any(n => string.Equals(n?.Trim(), trimmed, StringComparison.OrdinalIgnoreCase)))
        {
            throw new BusinessException(MyERPDomainErrorCodes.DuplicateRecord)
                .WithData("detail", $"Quality Feedback Template '{trimmed}' already exists.");
        }
    }

    [Authorize(MyERPPermissions.QualityFeedbacks.Default)]
    public async Task<QualityFeedbackDto> GetFeedbackAsync(Guid id)
    {
        var entity = await _feedbackRepository.GetAsync(id);
        return new QualityFeedbackMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.QualityFeedbacks.Default)]
    public async Task<PagedResultDto<QualityFeedbackDto>> GetFeedbackListAsync(PagedAndSortedResultRequestDto input)
    {
        var query = await _feedbackRepository.GetQueryableAsync();
        var totalCount = await AsyncExecuter.CountAsync(query);
        var entities = await AsyncExecuter.ToListAsync(
            query.OrderByDescending(x => x.CreationTime)
                 .Skip(input.SkipCount)
                 .Take(input.MaxResultCount)
        );
        return new PagedResultDto<QualityFeedbackDto>(
            totalCount,
            entities.Select(e => new QualityFeedbackMapper().Map(e)).ToList()
        );
    }

    [Authorize(MyERPPermissions.QualityFeedbacks.Create)]
    public async Task<QualityFeedbackDto> CreateFeedbackAsync(CreateQualityFeedbackDto input)
    {
        var template = await _feedbackTemplateRepository.FindAsync(input.TemplateId)
            ?? throw new BusinessException(MyERPDomainErrorCodes.EntityNotFound)
                .WithData("detail", "Selected Quality Feedback Template does not exist.");

        // Per ERPNext quality_feedback.py validate(): default to current user when document_name is blank
        var docType = input.DocumentType;
        var docName = input.DocumentName;
        if (string.IsNullOrWhiteSpace(docName))
        {
            docType = QualityFeedbackDocumentType.User;
            docName = CurrentUser?.UserName ?? "System";
        }

        var entity = new QualityFeedback(GuidGenerator.Create(), input.CompanyId, docType, docName, input.TemplateId, CurrentTenant.Id)
        {
            Remarks = input.Remarks
        };

        ApplyFeedbackParameters(entity, template, input.Parameters);

        await _feedbackRepository.InsertAsync(entity);
        return new QualityFeedbackMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.QualityFeedbacks.Edit)]
    public async Task<QualityFeedbackDto> UpdateFeedbackAsync(Guid id, CreateQualityFeedbackDto input)
    {
        var entity = await _feedbackRepository.GetAsync(id);
        var template = await _feedbackTemplateRepository.FindAsync(input.TemplateId)
            ?? throw new BusinessException(MyERPDomainErrorCodes.EntityNotFound)
                .WithData("detail", "Selected Quality Feedback Template does not exist.");

        var docType = input.DocumentType;
        var docName = input.DocumentName;
        if (string.IsNullOrWhiteSpace(docName))
        {
            docType = QualityFeedbackDocumentType.User;
            docName = CurrentUser?.UserName ?? "System";
        }

        entity.CompanyId = input.CompanyId;
        entity.DocumentType = docType;
        entity.DocumentName = Check.NotNullOrWhiteSpace(docName, nameof(docName), QualityManagementConsts.MaxDocumentNameLength);
        entity.TemplateId = input.TemplateId;
        entity.Remarks = input.Remarks;

        entity.ClearParameters();
        ApplyFeedbackParameters(entity, template, input.Parameters);

        await _feedbackRepository.UpdateAsync(entity);
        return new QualityFeedbackMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.QualityFeedbacks.Delete)]
    public async Task DeleteFeedbackAsync(Guid id)
    {
        await _feedbackRepository.DeleteAsync(id);
    }

    private void ApplyFeedbackParameters(
        QualityFeedback entity,
        QualityFeedbackTemplate template,
        List<CreateQualityFeedbackParameterDto>? parameters)
    {
        if (parameters != null && parameters.Count > 0)
        {
            // Per ERPNext quality_feedback.py validate_parameters(): parameter must belong to selected template
            if (template.Parameters.Count > 0)
            {
                var allowed = template.Parameters
                    .Select(p => p.Parameter.Trim())
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                foreach (var p in parameters)
                {
                    if (!allowed.Contains((p.Parameter ?? string.Empty).Trim()))
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                            .WithData("detail", $"Parameter '{p.Parameter}' is not part of Quality Feedback Template '{template.TemplateName}'.");
                    }
                }
            }

            foreach (var p in parameters)
            {
                entity.AddParameter(new QualityFeedbackParameter(GuidGenerator.Create(), entity.Id, p.Parameter, p.Rating, p.Remarks));
            }
        }
        else if (template.Parameters.Count > 0)
        {
            foreach (var tp in template.Parameters)
            {
                entity.AddParameter(new QualityFeedbackParameter(GuidGenerator.Create(), entity.Id, tp.Parameter, 3));
            }
        }
    }
}
