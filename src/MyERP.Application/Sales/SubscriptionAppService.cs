using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Purchasing.Entities;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using MyERP.Permissions;
using MyERP.Shared;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Sales;

[Authorize(MyERPPermissions.Subscriptions.Default)]
public class SubscriptionAppService : ApplicationService, ISubscriptionAppService
{
    private readonly IRepository<Subscription, Guid> _repository;
    private readonly IRepository<SalesInvoice, Guid> _salesInvoiceRepository;
    private readonly SubscriptionBillingEngine _billingEngine;

    public SubscriptionAppService(
        IRepository<Subscription, Guid> repository,
        IRepository<SalesInvoice, Guid> salesInvoiceRepository,
        SubscriptionBillingEngine billingEngine)
    {
        _repository = repository;
        _salesInvoiceRepository = salesInvoiceRepository;
        _billingEngine = billingEngine;
    }

    public async Task<PagedResultDto<SubscriptionDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        var query = (await _repository.WithDetailsAsync()).AsQueryable();

        if (input.CompanyId.HasValue)
            query = query.Where(x => x.CompanyId == input.CompanyId.Value);
        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var f = input.Filter;
            query = query.Where(x =>
                (x.SubscriptionNumber != null && x.SubscriptionNumber.Contains(f))
                || (x.PartyName != null && x.PartyName.Contains(f)));
        }

        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<SubscriptionStatus>(input.Status, true, out var status))
            query = query.Where(x => x.Status == status);

        var totalCount = query.Count();
        var items = query.OrderByDescending(s => s.CreationTime)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();
        return new PagedResultDto<SubscriptionDto>(totalCount, items.Select(x => ObjectMapper.Map<Subscription, SubscriptionDto>(x)).ToList());
    }

    private async Task<Subscription> GetWithDetailsOrThrowAsync(Guid id)
    {
        var sub = (await _repository.WithDetailsAsync()).FirstOrDefault(s => s.Id == id);
        if (sub == null)
        {
            throw new Volo.Abp.Domain.Entities.EntityNotFoundException(typeof(Subscription), id);
        }

        return sub;
    }

    public async Task<SubscriptionDto> GetAsync(Guid id)
    {
        var sub = await GetWithDetailsOrThrowAsync(id);
        return ObjectMapper.Map<Subscription, SubscriptionDto>(sub);
    }

    [Authorize(MyERPPermissions.Subscriptions.Create)]
    public async Task<SubscriptionDto> CreateAsync(CreateSubscriptionDto input)
    {
        if (input.EndDate.HasValue && input.EndDate.Value < input.StartDate)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidDateRange);
        }

        if (input.Plans == null || input.Plans.Length == 0)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);
        }

        var itemIds = input.Plans.Select(p => p.ItemId).Distinct().ToArray();
        var itemValidation = LazyServiceProvider?.LazyGetService<MyERP.Inventory.DomainServices.ItemTransactionValidationService>();
        if (itemValidation != null)
        {
            await itemValidation.ValidateItemsForTransactionAsync(itemIds);
        }

        var isSupplier = string.Equals(input.PartyType, "Supplier", StringComparison.OrdinalIgnoreCase);
        var companyRestriction = LazyServiceProvider?.LazyGetService<CompanyRestrictionValidationService>();
        if (companyRestriction != null && input.CompanyId != Guid.Empty)
        {
            await companyRestriction.ValidateTransactionCompanyAsync(
                "Subscription",
                input.CompanyId,
                itemIds: itemIds,
                customerIds: isSupplier || input.PartyId == Guid.Empty ? null : new[] { input.PartyId },
                supplierIds: isSupplier && input.PartyId != Guid.Empty ? new[] { input.PartyId } : null);
        }

        var subscriptionNumber = await GenerateSubscriptionNumberAsync(input.CompanyId);

        var id = LazyServiceProvider != null ? GuidGenerator.Create() : Guid.NewGuid();
        var tenantId = LazyServiceProvider != null ? CurrentTenant.Id : null;
        var sub = new Subscription(id, input.CompanyId, input.PartyId,
            isSupplier ? "Supplier" : "Customer", input.StartDate, input.BillingInterval, tenantId)
        {
            SubscriptionNumber = subscriptionNumber,
            GenerateDocumentType = isSupplier ? "PurchaseInvoice" : "SalesInvoice",
            PartyName = input.PartyName,
            BillingIntervalCount = input.BillingIntervalCount > 0 ? input.BillingIntervalCount : 1,
            FollowCalendarMonths = input.FollowCalendarMonths,
            IsPrepaid = input.IsPrepaid,
            EndDate = input.EndDate,
            DaysUntilDue = Math.Max(0, input.DaysUntilDue),
            CancelAfterGraceDays = Math.Max(0, input.CancelAfterGraceDays),
            TrialPeriodDays = Math.Max(0, input.TrialPeriodDays),
            CancelAtPeriodEnd = input.CancelAtPeriodEnd,
        };
        sub.ComputeTrialEndDate();

        // Per ERPNext subscription.py validate_end_date/validate_to_follow_calendar_months: an
        // end date must clear at least one full billing cycle.
        sub.ValidateSubscriptionPeriod();

        foreach (var p in input.Plans)
        {
            var costCenterId = await ResolvePlanCostCenterAsync(p.ItemId, input.CompanyId, sub.PartyType);
            sub.AddPlan(p.ItemId, p.Qty, p.Rate, p.ItemName, costCenterId);
        }

        // Per PR #57615: fill subscription-level cost center from first plan with a CC
        if (!sub.CostCenterId.HasValue)
        {
            var firstCc = sub.Plans.FirstOrDefault(pl => pl.CostCenterId.HasValue)?.CostCenterId;
            if (firstCc.HasValue) sub.CostCenterId = firstCc;
        }

        sub.AdvancePeriod(); // Set initial billing period
        await _repository.InsertAsync(sub, autoSave: true);
        return ObjectMapper.Map<Subscription, SubscriptionDto>(sub);
    }

    [Authorize(MyERPPermissions.Subscriptions.Edit)]
    public async Task<SubscriptionDto> UpdateAsync(Guid id, UpdateSubscriptionDto input)
    {
        var sub = await GetWithDetailsOrThrowAsync(id);
        if (sub.Status is SubscriptionStatus.Cancelled or SubscriptionStatus.Completed)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        if (input.EndDate.HasValue && input.EndDate.Value < sub.StartDate)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidDateRange);

        sub.EndDate = input.EndDate;
        sub.FollowCalendarMonths = input.FollowCalendarMonths;
        sub.IsPrepaid = input.IsPrepaid;
        sub.DaysUntilDue = Math.Max(0, input.DaysUntilDue);
        sub.CancelAfterGraceDays = Math.Max(0, input.CancelAfterGraceDays);
        sub.TrialPeriodDays = Math.Max(0, input.TrialPeriodDays);
        sub.CancelAtPeriodEnd = input.CancelAtPeriodEnd;
        sub.ComputeTrialEndDate();

        sub.ValidateSubscriptionPeriod();

        if (input.Plans != null)
        {
            if (input.Plans.Length == 0)
                throw new BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);

            var itemIds = input.Plans.Select(p => p.ItemId).Distinct().ToArray();
            var itemValidation = LazyServiceProvider.LazyGetRequiredService<MyERP.Inventory.DomainServices.ItemTransactionValidationService>();
            await itemValidation.ValidateItemsForTransactionAsync(itemIds);

            var resolvedPlans = new List<(Guid ItemId, decimal Qty, decimal Rate, string? ItemName, Guid? CostCenterId)>();
            foreach (var p in input.Plans)
            {
                var ccId = await ResolvePlanCostCenterAsync(p.ItemId, sub.CompanyId, sub.PartyType);
                resolvedPlans.Add((p.ItemId, p.Qty, p.Rate, p.ItemName, ccId));
            }
            sub.ReplacePlans(resolvedPlans);
        }

        await _repository.UpdateAsync(sub, autoSave: true);
        return ObjectMapper.Map<Subscription, SubscriptionDto>(sub);
    }

    /// <summary>
    /// Cancels the subscription. Per loyalty-subscription-dunning-full.md's "Cancellation" rule:
    /// cancelling from Active with postpaid billing generates a prorated final invoice covering
    /// the current period's start date through today, before the status transition.
    /// </summary>
    [Authorize(MyERPPermissions.Subscriptions.Cancel)]
    public async Task<SubscriptionDto> CancelAsync(Guid id)
    {
        var sub = await GetWithDetailsOrThrowAsync(id);
        var previousStatus = sub.Status;
        var wasActive = previousStatus == SubscriptionStatus.Active;
        var today = DateTime.UtcNow.Date;

        GeneratedInvoiceDto? finalInvoice = null;
        if (wasActive && !sub.IsPrepaid && sub.Plans.Any()
            && sub.CurrentInvoiceStart.HasValue && sub.CurrentInvoiceEnd.HasValue
            && today <= sub.CurrentInvoiceEnd.Value)
        {
            var prorationFactor = _billingEngine.CalculateProrationFactor(
                sub, sub.CurrentInvoiceStart.Value, sub.CurrentInvoiceEnd.Value, cancellationDate: today);
            var items = _billingEngine.BuildInvoiceItems(sub, today, prorationFactor, toDate: today);

            if (items.Any(i => i.Rate > 0))
            {
                // Per ERPNext PR #72042: cancellation invoice posts on the cancellation cutoff date (today)
                var issueDate = _billingEngine.ResolveInvoicePostingDate(sub, toDate: today);
                var notes = $"Subscription {sub.SubscriptionNumber} (final, prorated on cancel) — " +
                            $"{sub.CurrentInvoiceStart:dd/MM/yyyy} to {today:dd/MM/yyyy}";
                finalInvoice = await CreateAndPostSubscriptionInvoiceAsync(
                    sub, items, issueDate, sub.CurrentInvoiceStart, today, notes);
            }
        }

        sub.Cancel();
        await _repository.UpdateAsync(sub, autoSave: true);

        var activityMessage = finalInvoice != null
            ? $"Subscription {sub.SubscriptionNumber} cancelled — final prorated invoice {finalInvoice.InvoiceNumber} generated for {finalInvoice.PeriodStart:dd/MM/yyyy} to {finalInvoice.PeriodEnd:dd/MM/yyyy}"
            : $"Subscription {sub.SubscriptionNumber} cancelled";
        await LogActivityAsync(sub, "Cancelled", previousStatus.ToString(), "Cancelled", activityMessage);

        var dto = ObjectMapper.Map<Subscription, SubscriptionDto>(sub);
        dto.FinalProratedInvoice = finalInvoice;
        return dto;
    }

    [Authorize(MyERPPermissions.Subscriptions.Edit)]
    public async Task<SubscriptionDto> PauseAsync(Guid id)
    {
        var sub = await GetWithDetailsOrThrowAsync(id);
        var previousStatus = sub.Status;
        sub.Pause();
        await _repository.UpdateAsync(sub, autoSave: true);
        await LogActivityAsync(sub, "Paused", previousStatus.ToString(), sub.Status.ToString(),
            $"Subscription {sub.SubscriptionNumber} paused");
        return ObjectMapper.Map<Subscription, SubscriptionDto>(sub);
    }

    [Authorize(MyERPPermissions.Subscriptions.Edit)]
    public async Task<SubscriptionDto> ReactivateAsync(Guid id)
    {
        var sub = await GetWithDetailsOrThrowAsync(id);
        var previousStatus = sub.Status;
        sub.Reactivate();
        await _repository.UpdateAsync(sub, autoSave: true);
        await LogActivityAsync(sub, "Reactivated", previousStatus.ToString(), sub.Status.ToString(),
            $"Subscription {sub.SubscriptionNumber} reactivated");
        return ObjectMapper.Map<Subscription, SubscriptionDto>(sub);
    }

    [Authorize(MyERPPermissions.Subscriptions.Edit)]
    public async Task<SubscriptionDto> RestartAsync(Guid id, DateTime? restartDate = null)
    {
        var sub = await GetWithDetailsOrThrowAsync(id);
        var previousStatus = sub.Status;
        sub.Restart(restartDate);
        await _repository.UpdateAsync(sub, autoSave: true);
        await LogActivityAsync(sub, "Restarted", previousStatus.ToString(), sub.Status.ToString(),
            $"Subscription {sub.SubscriptionNumber} restarted from {sub.StartDate:dd/MM/yyyy}");
        return ObjectMapper.Map<Subscription, SubscriptionDto>(sub);
    }

    [Authorize(MyERPPermissions.Subscriptions.Edit)]
    public async Task<SubscriptionDto> SyncStatusAsync(Guid id, DateTime? asOfDate = null)
    {
        var sub = await GetWithDetailsOrThrowAsync(id);
        var checkDate = (asOfDate ?? DateTime.UtcNow).Date;
        var (hasOutstanding, isFullyRefunded, earliestOverdueDueDate) = await EvaluateInvoiceStatusAsync(sub);

        var newStatus = _billingEngine.DetermineStatus(
            sub, checkDate, hasOutstanding, isFullyRefunded,
            earliestOverdueDueDate: earliestOverdueDueDate);

        if (newStatus != sub.Status)
        {
            var previousStatus = sub.Status;
            sub.SetStatus(newStatus);
            await _repository.UpdateAsync(sub, autoSave: true);
            await LogActivityAsync(sub, "StatusSynced", previousStatus.ToString(), newStatus.ToString(),
                $"Subscription {sub.SubscriptionNumber} status synced from {previousStatus} to {newStatus}");
        }

        return ObjectMapper.Map<Subscription, SubscriptionDto>(sub);
    }

    [Authorize(MyERPPermissions.Subscriptions.Edit)]
    public async Task<SubscriptionDto> AdvancePeriodAsync(Guid id)
    {
        var sub = await GetWithDetailsOrThrowAsync(id);
        sub.AdvancePeriod();
        await _repository.UpdateAsync(sub, autoSave: true);
        return ObjectMapper.Map<Subscription, SubscriptionDto>(sub);
    }

    /// <summary>
    /// Generates a Sales or Purchase Invoice for the current billing period.
    /// Delegates to SubscriptionBillingEngine for trial/proration/items logic.
    /// </summary>
    [Authorize(MyERPPermissions.Subscriptions.Create)]
    public async Task<GeneratedInvoiceDto> GenerateInvoiceAsync(Guid id)
    {
        var sub = await GetWithDetailsOrThrowAsync(id);

        if (sub.Status != SubscriptionStatus.Active)
            throw new BusinessException(MyERPDomainErrorCodes.SubscriptionNotActive);

        if (!sub.Plans.Any())
            throw new BusinessException(MyERPDomainErrorCodes.SubscriptionHasNoPlans);

        var billedStart = sub.CurrentInvoiceStart ?? DateTime.UtcNow.Date;
        var billedEnd = sub.CurrentInvoiceEnd;

        // Delegate to engine for items (handles trial period + proration)
        var items = _billingEngine.BuildInvoiceItems(sub, billedStart);

        var notes = $"Subscription {sub.SubscriptionNumber} — " +
                    $"{billedStart:dd/MM/yyyy} to {billedEnd:dd/MM/yyyy}";
        var generated = await CreateAndPostSubscriptionInvoiceAsync(
            sub, items, billedStart, billedStart, billedEnd, notes);

        // Advance period and check completion via engine
        _billingEngine.AdvancePeriodAndCheckCompletion(sub);
        await _repository.UpdateAsync(sub, autoSave: true);

        return generated;
    }

    /// <summary>
    /// Generates catch-up invoices for all elapsed billing periods.
    /// Per ERPNext Subscription 7-state lifecycle: generates invoices for ALL
    /// elapsed periods via while-loop (with 3 breaks: end date, max periods, current date).
    /// </summary>
    [Authorize(MyERPPermissions.Subscriptions.Create)]
    public async Task<List<GeneratedInvoiceDto>> GenerateCatchUpInvoicesAsync(Guid id)
    {
        var sub = await GetWithDetailsOrThrowAsync(id);

        if (sub.Status != SubscriptionStatus.Active)
            throw new BusinessException(MyERPDomainErrorCodes.SubscriptionNotActive);

        if (!sub.Plans.Any())
            throw new BusinessException(MyERPDomainErrorCodes.SubscriptionHasNoPlans);

        var results = new List<GeneratedInvoiceDto>();
        var today = DateTime.UtcNow.Date;
        var maxCatchUp = 24; // Safety: max 24 periods to prevent runaway

        // Generate invoices while current period end is in the past
        while (sub.CurrentInvoiceEnd.HasValue && sub.CurrentInvoiceEnd.Value < today
            && sub.Status == SubscriptionStatus.Active && results.Count < maxCatchUp)
        {
            // Check end date boundary
            if (sub.EndDate.HasValue && sub.CurrentInvoiceStart.HasValue
                && sub.CurrentInvoiceStart.Value > sub.EndDate.Value)
                break;

            var billedStart = sub.CurrentInvoiceStart ?? today;
            var billedEnd = sub.CurrentInvoiceEnd;

            var items = _billingEngine.BuildInvoiceItems(sub, billedStart);
            if (!items.Any()) break;

            var notes = $"Subscription {sub.SubscriptionNumber} (catch-up) — " +
                        $"{billedStart:dd/MM/yyyy} to {billedEnd:dd/MM/yyyy}";
            var generated = await CreateAndPostSubscriptionInvoiceAsync(
                sub, items, billedStart, billedStart, billedEnd, notes);

            results.Add(generated);

            // Advance to next period
            _billingEngine.AdvancePeriodAndCheckCompletion(sub);
        }

        if (results.Any())
            await _repository.UpdateAsync(sub, autoSave: true);

        return results;
    }

    public async Task<List<SubscriptionInvoiceListItemDto>> GetInvoicesAsync(Guid id)
    {
        var sub = await _repository.GetAsync(id);
        if (string.Equals(sub.PartyType, "Supplier", StringComparison.OrdinalIgnoreCase))
        {
            var piRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseInvoice, Guid>>();
            var invoices = (await piRepo.GetQueryableAsync())
                .Where(i => i.SubscriptionId == id)
                .OrderByDescending(i => i.IssueDate)
                .ThenByDescending(i => i.CreationTime)
                .ToList();

            return invoices.Select(i => new SubscriptionInvoiceListItemDto
            {
                Id = i.Id,
                InvoiceNumber = i.InvoiceNumber,
                InvoiceType = "PurchaseInvoice",
                IssueDate = i.IssueDate,
                DueDate = i.DueDate,
                FromDate = i.FromDate,
                ToDate = i.ToDate,
                GrandTotal = i.GrandTotal,
                OutstandingAmount = i.OutstandingAmount,
                Status = (int)i.Status,
                IsReturn = i.IsReturn,
            }).ToList();
        }
        else
        {
            var invoices = (await _salesInvoiceRepository.GetQueryableAsync())
                .Where(i => i.SubscriptionId == id)
                .OrderByDescending(i => i.IssueDate)
                .ThenByDescending(i => i.CreationTime)
                .ToList();

            return invoices.Select(i => new SubscriptionInvoiceListItemDto
            {
                Id = i.Id,
                InvoiceNumber = i.InvoiceNumber,
                InvoiceType = "SalesInvoice",
                IssueDate = i.IssueDate,
                DueDate = i.DueDate,
                FromDate = i.FromDate,
                ToDate = i.ToDate,
                GrandTotal = i.GrandTotal,
                OutstandingAmount = i.OutstandingAmount,
                Status = (int)i.Status,
                IsReturn = i.IsReturn,
            }).ToList();
        }
    }

    /// <summary>
    /// Resolves a plan's accounting dimensions (cost center) with fallback to item defaults.
    /// Per ERPNext PR #57615: plan → item defaults (selling CC for Customer, buying CC for Supplier).
    /// </summary>
    public async Task<PlanDimensionsDto> GetPlanDimensionsAsync(Guid itemId, Guid companyId, string? partyType = null)
    {
        var costCenterId = await ResolvePlanCostCenterAsync(itemId, companyId, partyType);
        return new PlanDimensionsDto { CostCenterId = costCenterId };
    }

    private async Task<GeneratedInvoiceDto> CreateAndPostSubscriptionInvoiceAsync(
        Subscription sub,
        List<SubscriptionInvoiceItem> items,
        DateTime issueDate,
        DateTime? periodStart,
        DateTime? periodEnd,
        string notes)
    {
        var invoiceRef = _billingEngine.GenerateInvoiceReference(sub);
        var dueDate = sub.DaysUntilDue > 0
            ? issueDate.AddDays(sub.DaysUntilDue)
            : (periodEnd ?? issueDate);

        var companyCurrency = "MYR";
        var companyRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.Company, Guid>>();
        if (companyRepo != null)
        {
            var company = await companyRepo.FindAsync(sub.CompanyId);
            if (!string.IsNullOrWhiteSpace(company?.CurrencyCode))
                companyCurrency = company.CurrencyCode;
        }

        if (string.Equals(sub.PartyType, "Supplier", StringComparison.OrdinalIgnoreCase))
        {
            var pi = new PurchaseInvoice(
                GuidGenerator.Create(), sub.CompanyId, sub.PartyId, invoiceRef,
                issueDate, CurrentTenant.Id)
            {
                SubscriptionId = sub.Id,
                CurrencyCode = companyCurrency,
                FromDate = periodStart,
                ToDate = periodEnd,
                DueDate = dueDate,
                CostCenterId = sub.CostCenterId,
                Notes = notes,
            };

            foreach (var item in items)
            {
                pi.AddItem(item.ItemId, item.ItemName ?? "Subscription Item",
                    item.Qty, item.Rate, 0m);
                var added = pi.Items.Last();
                added.ServiceStartDate = item.ServiceStartDate;
                added.ServiceEndDate = item.ServiceEndDate;
            }

            await SubmitAndPostPurchaseInvoiceAsync(pi);

            return new GeneratedInvoiceDto
            {
                InvoiceId = pi.Id,
                InvoiceNumber = pi.InvoiceNumber,
                InvoiceType = "PurchaseInvoice",
                GrandTotal = pi.GrandTotal,
                PeriodStart = periodStart,
                PeriodEnd = periodEnd,
            };
        }
        else
        {
            var invoice = new SalesInvoice(
                GuidGenerator.Create(), sub.CompanyId, sub.PartyId, invoiceRef,
                issueDate, CurrentTenant.Id)
            {
                SubscriptionId = sub.Id,
                CurrencyCode = companyCurrency,
                FromDate = periodStart,
                ToDate = periodEnd,
                DueDate = dueDate,
                CostCenterId = sub.CostCenterId,
                Notes = notes,
            };

            foreach (var item in items)
            {
                invoice.AddItem(item.ItemId, item.ItemName ?? "Subscription Item",
                    item.Qty, item.Rate, 0m);
                var added = invoice.Items.Last();
                added.ServiceStartDate = item.ServiceStartDate;
                added.ServiceEndDate = item.ServiceEndDate;
            }

            await SubmitAndPostInvoiceAsync(invoice);

            return new GeneratedInvoiceDto
            {
                InvoiceId = invoice.Id,
                InvoiceNumber = invoice.InvoiceNumber,
                InvoiceType = "SalesInvoice",
                GrandTotal = invoice.GrandTotal,
                PeriodStart = periodStart,
                PeriodEnd = periodEnd,
            };
        }
    }

    private async Task<(bool HasOutstanding, bool IsFullyRefunded, DateTime? EarliestOverdueDueDate)> EvaluateInvoiceStatusAsync(Subscription sub)
    {
        if (string.Equals(sub.PartyType, "Supplier", StringComparison.OrdinalIgnoreCase))
        {
            var piRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseInvoice, Guid>>();
            var invoices = await piRepo.GetListAsync(i => i.SubscriptionId == sub.Id && i.Status == DocumentStatus.Posted);
            var regular = invoices.Where(i => !i.IsReturn).ToList();
            var returns = invoices.Where(i => i.IsReturn).ToList();
            var unpaid = regular.Where(i => i.OutstandingAmount > 0.01m).ToList();
            var hasOutstanding = unpaid.Any();
            var isFullyRefunded = hasOutstanding && unpaid.All(inv =>
                returns.Where(r => r.ReturnAgainstId == inv.Id).Sum(r => Math.Abs(r.GrandTotal)) >= inv.OutstandingAmount - 0.01m);
            var earliestDue = unpaid.Select(i => i.DueDate ?? i.ToDate ?? i.IssueDate).OrderBy(d => d).FirstOrDefault();
            return (hasOutstanding, isFullyRefunded, hasOutstanding ? earliestDue : null);
        }
        else
        {
            var invoices = await _salesInvoiceRepository.GetListAsync(i => i.SubscriptionId == sub.Id && i.Status == DocumentStatus.Posted);
            var regular = invoices.Where(i => !i.IsReturn).ToList();
            var returns = invoices.Where(i => i.IsReturn).ToList();
            var unpaid = regular.Where(i => i.OutstandingAmount > 0.01m).ToList();
            var hasOutstanding = unpaid.Any();
            var isFullyRefunded = hasOutstanding && unpaid.All(inv =>
                returns.Where(r => r.ReturnAgainstId == inv.Id).Sum(r => Math.Abs(r.GrandTotal)) >= inv.OutstandingAmount - 0.01m);
            var earliestDue = unpaid.Select(i => i.DueDate ?? i.ToDate ?? i.IssueDate).OrderBy(d => d).FirstOrDefault();
            return (hasOutstanding, isFullyRefunded, hasOutstanding ? earliestDue : null);
        }
    }

    private async Task<string> GenerateSubscriptionNumberAsync(Guid companyId)
    {
        try
        {
            var generator = LazyServiceProvider?.LazyGetService<IDocumentNumberGenerator>();
            if (generator != null)
                return await generator.GenerateAsync("Subscription", companyId);
        }
        catch (BusinessException ex) when (ex.Code == MyERPDomainErrorCodes.DocumentSeriesNotConfigured)
        {
            // Fall through to unique fallback when no Subscription naming series is seeded
        }

        return $"SUB-{DateTime.UtcNow:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}";
    }

    private async Task LogActivityAsync(Subscription sub, string action, string fromStatus, string toStatus, string message)
    {
        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo == null) return;

        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "Subscription", sub.Id,
            action, sub.CompanyId,
            sub.SubscriptionNumber ?? sub.Id.ToString()[..8], fromStatus, toStatus, CurrentUser.Id,
            message, CurrentTenant.Id));
    }

    /// <summary>
    /// Submits and posts a subscription-generated Sales Invoice so it hits GL/PLE.
    /// Zero-amount trial invoices post without creating empty GL journal entries.
    /// </summary>
    private async Task SubmitAndPostInvoiceAsync(SalesInvoice invoice)
    {
        invoice.Submit();
        await _salesInvoiceRepository.InsertAsync(invoice, autoSave: true);

        invoice.Post();
        if (invoice.GrandTotal != 0m)
        {
            var glService = LazyServiceProvider.LazyGetRequiredService<Accounting.DomainServices.GlRepostService>();
            await glService.RebuildSalesInvoiceGlAsync(invoice);
        }
        await _salesInvoiceRepository.UpdateAsync(invoice, autoSave: true);
    }

    /// <summary>
    /// Submits and posts a subscription-generated Purchase Invoice so it hits GL/PLE.
    /// Zero-amount trial invoices post without creating empty GL journal entries.
    /// </summary>
    private async Task SubmitAndPostPurchaseInvoiceAsync(PurchaseInvoice invoice)
    {
        invoice.Submit();
        var piRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseInvoice, Guid>>();
        await piRepo.InsertAsync(invoice, autoSave: true);

        invoice.Post();
        if (invoice.GrandTotal != 0m)
        {
            var glService = LazyServiceProvider.LazyGetRequiredService<Accounting.DomainServices.GlRepostService>();
            await glService.RebuildPurchaseInvoiceGlAsync(invoice);
        }
        await piRepo.UpdateAsync(invoice, autoSave: true);
    }

    private async Task<Guid?> ResolvePlanCostCenterAsync(Guid itemId, Guid companyId, string? partyType)
    {
        var itemDefaultRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.ItemDefault, Guid>>();
        var itemDefault = (await itemDefaultRepo.GetQueryableAsync())
            .FirstOrDefault(d => d.ItemId == itemId && d.CompanyId == companyId);

        if (itemDefault == null) return null;

        // Per PR #57615: Supplier uses buying cost center, Customer uses selling; fallback to other
        if (partyType == "Supplier")
            return itemDefault.BuyingCostCenterId ?? itemDefault.SellingCostCenterId;

        return itemDefault.SellingCostCenterId ?? itemDefault.BuyingCostCenterId;
    }
}

