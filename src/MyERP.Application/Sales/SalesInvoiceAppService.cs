using System;
using Microsoft.Extensions.Logging;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Assets;
using MyERP.Assets.Entities;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Permissions;
using MyERP.Projects.Entities;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using MyERP.Shared;
using MyERP.Tax.DomainServices;
using MyERP.Tax.Entities;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Settings;

namespace MyERP.Sales;

[Authorize(MyERPPermissions.SalesInvoices.Default)]
public class SalesInvoiceAppService : ApplicationService, ISalesInvoiceAppService
{
    private readonly IRepository<SalesInvoice, Guid> _repository;
    private readonly IRepository<Customer, Guid> _customerRepository;
    private readonly IRepository<SalesOrder, Guid> _salesOrderRepository;
    private readonly IRepository<Company, Guid> _companyRepository;
    private readonly IRepository<TransactionTaxRow, Guid> _taxRowRepository;
    private readonly IRepository<PaymentTermsTemplate, Guid> _paymentTermsRepository;
    private readonly IRepository<PaymentScheduleEntry, Guid> _paymentScheduleRepository;
    private readonly IDocumentNumberGenerator _numberGenerator;
    private readonly DocumentPostingOrchestrator _postingOrchestrator;
    private readonly TaxesAndTotalsService _taxService;
    private readonly CreditLimitService _creditLimitService;
    private readonly CurrencyExchangeService _exchangeService;
    private readonly PricingRuleApplicationService _pricingRuleService;
    private readonly StockValuationService _valuationService;
    private readonly BinService _binService;
    private readonly DocumentActivityLogService _activityLog;
    private readonly ItemTransactionValidationService _itemValidation;
    private readonly SalesInvoiceManager _invoiceManager;
    private readonly SalesTeamService? _salesTeamService;
    private SalesTeamService SalesTeamService =>
        _salesTeamService ?? LazyServiceProvider.LazyGetRequiredService<SalesTeamService>();
    private readonly ProductBundleDecompositionService? _bundleDecompositionService;
    private ProductBundleDecompositionService BundleDecompositionService =>
        _bundleDecompositionService ?? LazyServiceProvider.LazyGetRequiredService<ProductBundleDecompositionService>();

    public SalesInvoiceAppService(
        IRepository<SalesInvoice, Guid> repository,
        IRepository<Customer, Guid> customerRepository,
        IRepository<SalesOrder, Guid> salesOrderRepository,
        IRepository<Company, Guid> companyRepository,
        IRepository<TransactionTaxRow, Guid> taxRowRepository,
        IRepository<PaymentTermsTemplate, Guid> paymentTermsRepository,
        IRepository<PaymentScheduleEntry, Guid> paymentScheduleRepository,
        IDocumentNumberGenerator numberGenerator,
        DocumentPostingOrchestrator postingOrchestrator,
        TaxesAndTotalsService taxService,
        CreditLimitService creditLimitService,
        CurrencyExchangeService exchangeService,
        PricingRuleApplicationService pricingRuleService,
        StockValuationService valuationService,
        BinService binService,
        DocumentActivityLogService activityLog,
        ItemTransactionValidationService itemValidation,
        SalesInvoiceManager invoiceManager,
        SalesTeamService? salesTeamService = null,
        ProductBundleDecompositionService? bundleDecompositionService = null)
    {
        _bundleDecompositionService = bundleDecompositionService;
        _salesTeamService = salesTeamService;
        _repository = repository;
        _customerRepository = customerRepository;
        _salesOrderRepository = salesOrderRepository;
        _companyRepository = companyRepository;
        _taxRowRepository = taxRowRepository;
        _paymentTermsRepository = paymentTermsRepository;
        _paymentScheduleRepository = paymentScheduleRepository;
        _numberGenerator = numberGenerator;
        _postingOrchestrator = postingOrchestrator;
        _taxService = taxService;
        _creditLimitService = creditLimitService;
        _exchangeService = exchangeService;
        _pricingRuleService = pricingRuleService;
        _valuationService = valuationService;
        _binService = binService;
        _activityLog = activityLog;
        _itemValidation = itemValidation;
        _invoiceManager = invoiceManager;
    }

    public async Task<SalesInvoiceDto> GetAsync(Guid id)
    {
        var invoice = await _repository.GetAsync(id);
        var dto = ObjectMapper.Map<SalesInvoice, SalesInvoiceDto>(invoice);

        // Resolve customer name and inter-company customer flag + pending qty state (ERPNext PR #66916 / #66937)
        var customer = await _customerRepository.FindAsync(invoice.CustomerId);
        if (customer != null)
        {
            dto.CustomerName = customer.Name;
            dto.IsInternalCustomer = customer.RepresentsCompanyId.HasValue;
        }

        await PopulateInterCompanyStateAsync(dto, invoice);

        // Per MyInvois commit 0e3fc83: resolve consolidated sales invoice number
        if (invoice.ConsolidatedSalesInvoiceId.HasValue)
        {
            var consolidated = await _repository.FindAsync(invoice.ConsolidatedSalesInvoiceId.Value);
            if (consolidated != null)
            {
                dto.ConsolidatedSalesInvoiceNumber = consolidated.InvoiceNumber;
            }
        }
        else
        {
            var consolidationRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<EInvoice.Entities.EInvoiceConsolidation, Guid>>();
            var links = (await consolidationRepo.GetQueryableAsync())
                .Where(c => c.OriginalInvoiceId == invoice.Id)
                .ToList();
            foreach (var link in links)
            {
                var consolidated = await _repository.FindAsync(link.ConsolidatedInvoiceId);
                // Ignore cancelled consolidated parents (in MyERP or at LHDN) whose originals were released
                if (consolidated != null
                    && consolidated.Status != Core.DocumentStatus.Cancelled
                    && consolidated.EInvoiceStatus != EInvoiceStatus.Cancelled)
                {
                    dto.ConsolidatedSalesInvoiceId = consolidated.Id;
                    dto.ConsolidatedSalesInvoiceNumber = consolidated.InvoiceNumber;
                    break;
                }
            }
        }

        await FillAssetNamesAsync(dto);
        await AttachSalesTeamAsync(dto);
        await PopulateLhdnErrorReasonAsync(dto, invoice);

        return dto;
    }

    private async Task PopulateLhdnErrorReasonAsync(SalesInvoiceDto dto, SalesInvoice invoice)
    {
        if (invoice.EInvoiceStatus == EInvoiceStatus.NotSubmitted && !invoice.LhdnSubmissionId.HasValue)
            return;

        var subRepo = LazyServiceProvider?.LazyGetService<IRepository<EInvoice.Entities.EInvoiceSubmission, Guid>>();
        if (subRepo == null) return;

        EInvoice.Entities.EInvoiceSubmission? submission = null;
        if (invoice.LhdnSubmissionId.HasValue)
        {
            submission = await subRepo.FindAsync(invoice.LhdnSubmissionId.Value);
        }
        if (submission == null)
        {
            submission = (await subRepo.GetQueryableAsync())
                .Where(s => s.SourceDocumentType == "SalesInvoice" && s.SourceDocumentId == invoice.Id)
                .OrderByDescending(s => s.CreationTime)
                .FirstOrDefault();
        }

        if (!string.IsNullOrWhiteSpace(submission?.Reason))
        {
            dto.LhdnErrorReason = submission.Reason;
        }
    }

    private string[]? GetCurrentUserRolesOrNull()
    {
        return LazyServiceProvider?.LazyGetService<Volo.Abp.Users.ICurrentUser>()?.Roles;
    }

    private async Task ValidateCancelPostingPeriodAsync(SalesInvoice invoice)
    {
        if (invoice.IsEInvoiceOnly || _postingOrchestrator is null)
            return;

        await _postingOrchestrator.ValidatePostingPeriodAsync(invoice.CompanyId, invoice.IssueDate, "SalesInvoice", GetCurrentUserRolesOrNull());
    }

    private async Task FillAssetNamesAsync(SalesInvoiceDto dto)
    {
        var assetIds = dto.Items.Where(i => i.AssetId.HasValue).Select(i => i.AssetId!.Value).Distinct().ToList();
        if (assetIds.Count == 0)
            return;

        var assets = await LazyServiceProvider.LazyGetRequiredService<IRepository<Asset, Guid>>().GetQueryableAsync();
        var names = (await AsyncExecuter.ToListAsync(assets
                .Where(a => assetIds.Contains(a.Id)).Select(a => new { a.Id, a.AssetNumber, a.AssetName })))
            .ToDictionary(a => a.Id, a => $"{a.AssetNumber}: {a.AssetName}");
        foreach (var item in dto.Items.Where(i => i.AssetId.HasValue))
            item.AssetDisplayName = names.GetValueOrDefault(item.AssetId!.Value);
    }

    /// <summary>
    /// Per ERPNext selling_controller.calculate_contribution(): allocated_amount is a percentage
    /// split of the amount eligible for commission (filtered by Item.GrantCommission — gotcha #6156),
    /// and incentives = allocated_amount × the row's commission rate (falling back to the Sales Person's own rate).
    /// </summary>
    private async Task CreateSalesTeamEntriesAsync(SalesInvoice invoice, List<SalesTeamAllocationInputDto> salesTeam)
    {
        if (salesTeam == null || salesTeam.Count == 0) return;

        var eligibleAmount = await SalesTeamService.CalculateEligibleAmountAsync(
            invoice.Items.Select(i => (i.ItemId, i.LineTotal)), invoice.ExchangeRate);
        var inputs = salesTeam.Select(s => new SalesTeamAllocationInput
        {
            SalesPersonId = s.SalesPersonId,
            AllocatedPercentage = s.AllocatedPercentage,
            CommissionRate = s.CommissionRate
        });
        var linkedDnIds = invoice.DeliveryNoteId.HasValue ? new[] { invoice.DeliveryNoteId.Value } : null;
        await SalesTeamService.SetSalesTeamAsync(
            "SalesInvoice", invoice.Id, eligibleAmount, inputs,
            invoice.IsReturn, invoice.ReturnAgainstId, invoice.AmendedFromId, linkedDnIds);
    }

    [Authorize(MyERPPermissions.SalesInvoices.Edit)]
    public async Task<SalesInvoiceDto> UpdateSalesTeamAsync(Guid id, List<SalesTeamAllocationInputDto> input)
    {
        var invoice = await _repository.GetAsync(id);
        if (invoice.Status == Core.DocumentStatus.Cancelled)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Cannot update sales team on a cancelled Sales Invoice.");
        }

        var eligibleAmount = await SalesTeamService.CalculateEligibleAmountAsync(
            invoice.Items.Select(i => (i.ItemId, i.LineTotal)), invoice.ExchangeRate);
        var inputs = input.Select(s => new SalesTeamAllocationInput
        {
            SalesPersonId = s.SalesPersonId,
            AllocatedPercentage = s.AllocatedPercentage,
            CommissionRate = s.CommissionRate
        });
        var linkedDnIds = invoice.DeliveryNoteId.HasValue ? new[] { invoice.DeliveryNoteId.Value } : null;
        await SalesTeamService.SetSalesTeamAsync(
            "SalesInvoice", invoice.Id, eligibleAmount, inputs,
            invoice.IsReturn, invoice.ReturnAgainstId, invoice.AmendedFromId, linkedDnIds);

        var dto = ObjectMapper.Map<SalesInvoice, SalesInvoiceDto>(invoice);
        await AttachSalesTeamAsync(dto);
        return dto;
    }

    private async Task PopulateInterCompanyStateAsync(SalesInvoiceDto dto, SalesInvoice invoice)
    {
        var (canViewCounterpart, canCreateCounterpart) = await Core.InterCompanyPermissionHelper.GetCounterpartPermissionsAsync(
            AuthorizationService,
            MyERPPermissions.PurchaseInvoices.Default,
            MyERPPermissions.PurchaseInvoices.Create);

        var interCompanyService = LazyServiceProvider.LazyGetService<Core.DomainServices.InterCompanyTransactionService>();
        if (interCompanyService == null)
        {
            dto.CanCreateInterCompanyPurchaseInvoice = canCreateCounterpart
                && invoice.Status == Core.DocumentStatus.Posted
                && !invoice.IsReturn
                && dto.IsInternalCustomer
                && !invoice.InterCompanyPurchaseInvoiceId.HasValue;
            if (!canViewCounterpart)
            {
                dto.InterCompanyPurchaseInvoiceId = null;
                dto.InterCompanyPurchaseInvoiceNumber = null;
                dto.InterCompanyCompanyName = null;
            }
            return;
        }

        var (isMadeFromCounterpart, invoicedByItem, latestLinkedPi) =
            await interCompanyService.AnalyzeSalesInvoiceInterCompanyStateAsync(invoice);

        if (latestLinkedPi != null && canViewCounterpart)
        {
            dto.InterCompanyPurchaseInvoiceId = latestLinkedPi.Id;
            dto.InterCompanyPurchaseInvoiceNumber = latestLinkedPi.InvoiceNumber;
            var companyRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.Company, Guid>>();
            var company = await companyRepo.FindAsync(latestLinkedPi.CompanyId);
            dto.InterCompanyCompanyName = company?.Name;
        }
        else
        {
            dto.InterCompanyPurchaseInvoiceId = null;
            dto.InterCompanyPurchaseInvoiceNumber = null;
            dto.InterCompanyCompanyName = null;
        }

        var hasPendingQty = invoice.Items.Any(i =>
        {
            var cf = i.ConversionFactor > 0 ? i.ConversionFactor : 1m;
            return Math.Round((i.StockQty - invoicedByItem.GetValueOrDefault(i.Id)) / cf, 4) > 0m;
        });

        dto.CanCreateInterCompanyPurchaseInvoice = canCreateCounterpart
            && invoice.Status == Core.DocumentStatus.Posted
            && !invoice.IsReturn
            && dto.IsInternalCustomer
            && !isMadeFromCounterpart
            && hasPendingQty;
    }

    /// <summary>
    /// Creates an inter-company Purchase Invoice in the customer's represented company
    /// from a posted, non-return Sales Invoice. Mirrors ERPNext make_inter_company_invoice.
    /// </summary>
    [Authorize(MyERPPermissions.PurchaseInvoices.Create)]
    public async Task<Purchasing.PurchaseInvoiceDto> CreateInterCompanyPurchaseInvoiceAsync(Guid id)
    {
        var invoice = await _repository.GetAsync(id);
        if (invoice.Status != Core.DocumentStatus.Posted)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustBeSubmittedForConversion)
                .WithData("documentType", "SalesInvoice");
        }
        if (invoice.IsReturn)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Cannot create an inter-company Purchase Invoice from a return invoice.");
        }

        var customer = await _customerRepository.GetAsync(invoice.CustomerId);
        if (!customer.RepresentsCompanyId.HasValue)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InterCompanyPartyMismatch)
                .WithData("customer", customer.Name);
        }

        var interCompanyService = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.InterCompanyTransactionService>();
        var piId = await interCompanyService.CreatePurchaseInvoiceFromSalesInvoiceAsync(
            invoice.Id, customer.RepresentsCompanyId.Value, invoice.TenantId);

        var piRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.PurchaseInvoice, Guid>>();
        var createdPi = await piRepo.GetAsync(piId);
        return ObjectMapper.Map<Purchasing.Entities.PurchaseInvoice, Purchasing.PurchaseInvoiceDto>(createdPi);
    }

    private async Task AttachSalesTeamAsync(SalesInvoiceDto dto)
    {
        var teamRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesTeamEntry, Guid>>();
        var teamQuery = await teamRepo.GetQueryableAsync();
        var entries = teamQuery.Where(e => e.ParentType == "SalesInvoice" && e.ParentId == dto.Id).ToList();
        if (entries.Count == 0) return;

        var spRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesPerson, Guid>>();
        var spQuery = await spRepo.GetQueryableAsync();
        var spIds = entries.Select(e => e.SalesPersonId).Distinct().ToList();
        var spNames = spQuery.Where(sp => spIds.Contains(sp.Id))
            .Select(sp => new { sp.Id, sp.Name }).ToList()
            .ToDictionary(sp => sp.Id, sp => sp.Name);

        dto.SalesTeam = entries.Select(e => new SalesTeamEntryDto
        {
            SalesPersonId = e.SalesPersonId,
            SalesPersonName = spNames.GetValueOrDefault(e.SalesPersonId),
            AllocatedPercentage = e.AllocatedPercentage,
            AllocatedAmount = e.AllocatedAmount,
            CommissionRate = e.CommissionRate,
            Incentives = e.Incentives,
        }).ToList();
        dto.TotalCommission = entries.Sum(e => e.Incentives);
    }

    public async Task<List<PaymentScheduleDto>> GetPaymentScheduleAsync(Guid invoiceId)
    {
        var query = await _paymentScheduleRepository.GetQueryableAsync();
        return query
            .Where(e => e.ParentId == invoiceId && e.ParentType == "SalesInvoice")
            .OrderBy(e => e.DueDate)
            .Select(ObjectMapper.Map<Accounting.Entities.PaymentScheduleEntry, PaymentScheduleDto>).ToList();
    }

    public async Task<List<InvoicePaymentHistoryDto>> GetPaymentHistoryAsync(Guid invoiceId)
    {
        var peRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Accounting.Entities.PaymentEntry, Guid>>();
        var query = await peRepo.GetQueryableAsync();

        // Find payments allocated against this invoice (legacy single-invoice path)
        var payments = query
            .Where(pe => pe.AgainstInvoiceId == invoiceId && pe.AgainstInvoiceType == "SalesInvoice"
                && pe.Status != Core.DocumentStatus.Draft && pe.Status != Core.DocumentStatus.Cancelled)
            .OrderByDescending(pe => pe.PostingDate)
            .Select(pe => new InvoicePaymentHistoryDto
            {
                Id = pe.Id,
                PaymentNumber = pe.PaymentNumber,
                PostingDate = pe.PostingDate,
                PaymentType = pe.PaymentType.ToString(),
                Amount = pe.PaidAmount
            })
            .ToList();

        // Also find multi-reference payments
        var refRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Accounting.Entities.PaymentEntryReference, Guid>>();
        var refQuery = await refRepo.GetQueryableAsync();
        var multiRefPaymentIds = refQuery
            .Where(r => r.ReferenceId == invoiceId && r.ReferenceType == "SalesInvoice")
            .Select(r => new { r.PaymentEntryId, r.AllocatedAmount })
            .ToList();

        if (multiRefPaymentIds.Any())
        {
            var ids = multiRefPaymentIds.Select(r => r.PaymentEntryId).ToList();
            var multiPayments = query
                .Where(pe => ids.Contains(pe.Id)
                    && pe.Status != Core.DocumentStatus.Draft && pe.Status != Core.DocumentStatus.Cancelled)
                .Select(pe => new { pe.Id, pe.PaymentNumber, pe.PostingDate, pe.PaymentType })
                .ToList();

            var refDict = multiRefPaymentIds.ToDictionary(r => r.PaymentEntryId, r => r.AllocatedAmount);
            foreach (var mp in multiPayments)
            {
                if (!payments.Any(p => p.Id == mp.Id))
                {
                    payments.Add(new InvoicePaymentHistoryDto
                    {
                        Id = mp.Id,
                        PaymentNumber = mp.PaymentNumber,
                        PostingDate = mp.PostingDate,
                        PaymentType = mp.PaymentType.ToString(),
                        Amount = refDict.GetValueOrDefault(mp.Id)
                    });
                }
            }
        }

        return payments.OrderByDescending(p => p.PostingDate).ToList();
    }

    public async Task<PagedResultDto<SalesInvoiceDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        if (input.FromDate.HasValue && input.ToDate.HasValue && input.FromDate.Value.Date > input.ToDate.Value.Date)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DateRangeInvalid)
                .WithData("detail", "From Date cannot be greater than To Date.");
        }

        var query = await _repository.GetQueryableAsync();

        if (input.CompanyId.HasValue)
            query = query.Where(x => x.CompanyId == input.CompanyId.Value);

        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var filter = input.Filter; query = query.Where(x => x.InvoiceNumber.Contains(filter));
        }

        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<Core.DocumentStatus>(input.Status, true, out var status))
            query = query.Where(x => x.Status == status);

        if (input.FromDate.HasValue)
        {
            var fromDate = DateRangeHelper.StartOfDay(input.FromDate.Value);
            query = query.Where(x => x.IssueDate >= fromDate);
        }

        if (input.ToDate.HasValue)
        {
            var toDateExclusive = DateRangeHelper.ExclusiveNextDay(input.ToDate.Value);
            query = query.Where(x => x.IssueDate < toDateExclusive);
        }

        var totalCount = query.Count();
        var sorted = SortingHelper.ApplySorting(query, input.Sorting,
            q => q.OrderByDescending(x => x.IssueDate),
            ("invoiceNumber", x => x.InvoiceNumber),
            ("issueDate", x => x.IssueDate),
            ("grandTotal", x => x.GrandTotal),
            ("status", x => x.Status));
        var invoices = sorted
            .Skip(input.SkipCount)
            .Take(input.MaxResultCount)
            .ToList();

        var dtos = invoices.Select(ObjectMapper.Map<SalesInvoice, SalesInvoiceDto>).ToList();

        // Batch-resolve customer names (avoid N+1)
        var customerIds = invoices.Select(i => i.CustomerId).Distinct().ToList();
        if (customerIds.Count > 0)
        {
            var customerQuery = await _customerRepository.GetQueryableAsync();
            var customerNames = customerQuery
                .Where(c => customerIds.Contains(c.Id))
                .Select(c => new { c.Id, c.Name })
                .ToDictionary(c => c.Id, c => c.Name);

            foreach (var dto in dtos)
            {
                if (customerNames.TryGetValue(dto.CustomerId, out var name))
                    dto.CustomerName = name;
            }
        }

        // Calculate overdue indicators per invoice
        var today = MalaysiaTime.Today;
        foreach (var dto in dtos)
        {
            if (dto.DueDate.HasValue && dto.OutstandingAmount > 0.01m
                && dto.Status == "Posted" && !dto.IsReturn
                && dto.DueDate.Value.Date < today)
            {
                dto.DaysOverdue = (int)(today - dto.DueDate.Value.Date).TotalDays;
                dto.IsOverdue = true;
            }
        }

        return new PagedResultDto<SalesInvoiceDto>(totalCount, dtos);
    }

    /// <summary>
    /// Returns aggregate KPI summary: outstanding, overdue, monthly revenue.
    /// Uses IQueryable for server-side aggregation (no full entity materialization).
    /// </summary>
    public async Task<SalesInvoiceListSummaryDto> GetListSummaryAsync(Guid? companyId)
    {
        var queryable = await _repository.GetQueryableAsync();
        var posted = queryable.Where(i => i.Status == DocumentStatus.Posted && !i.IsReturn);

        if (companyId.HasValue)
            posted = posted.Where(i => i.CompanyId == companyId.Value);

        var today = MalaysiaTime.Today;
        var monthStart = new DateTime(today.Year, today.Month, 1);

        var postedRows = posted
            .Select(i => new
            {
                i.GrandTotal,
                i.IssueDate,
                i.DueDate,
                i.ExchangeRate,
                Outstanding = i.GrandTotal - i.AmountPaid - i.WriteOffAmount - i.TotalAdvance - i.LoyaltyRedemptionAmount,
            })
            .ToList();

        // Total outstanding in company currency
        var totalOutstanding = postedRows
            .Where(i => i.Outstanding > 0)
            .Sum(i => i.Outstanding * (i.ExchangeRate > 0 ? i.ExchangeRate : 1m));

        // Overdue: past due date with outstanding > 0 (company currency)
        var overdueInvoices = postedRows
            .Where(i => i.DueDate != null && i.DueDate < today && i.Outstanding > 0.01m)
            .ToList();
        var overdueCount = overdueInvoices.Count;
        var overdueAmount = overdueInvoices
            .Sum(i => i.Outstanding * (i.ExchangeRate > 0 ? i.ExchangeRate : 1m));

        // Monthly revenue (invoices posted this calendar month, company currency)
        var monthlyInvoices = postedRows.Where(i => i.IssueDate >= monthStart).ToList();
        var monthlyRevenue = monthlyInvoices.Sum(i => i.GrandTotal * (i.ExchangeRate > 0 ? i.ExchangeRate : 1m));
        var monthlyCount = monthlyInvoices.Count;

        // Total posted count
        var postedCount = postedRows.Count;

        return new SalesInvoiceListSummaryDto
        {
            TotalOutstanding = Math.Max(0, totalOutstanding),
            OverdueCount = overdueCount,
            OverdueAmount = Math.Max(0, overdueAmount),
            MonthlyRevenue = monthlyRevenue,
            MonthlyInvoiceCount = monthlyCount,
            PostedInvoiceCount = postedCount,
        };
    }

    /// <summary>Time logs charged on the invoice, oldest first.</summary>
    public async Task<List<SalesInvoiceTimesheetDto>> GetTimesheetsAsync(Guid id)
    {
        var rows = await LazyServiceProvider.LazyGetRequiredService<IRepository<SalesInvoiceTimesheet, Guid>>()
            .GetListAsync(r => r.SalesInvoiceId == id);
        if (rows.Count == 0) return new List<SalesInvoiceTimesheetDto>();

        var timesheetIds = rows.Select(r => r.TimesheetId).Distinct().ToList();
        var timesheets = (await LazyServiceProvider.LazyGetRequiredService<IRepository<Projects.Entities.Timesheet, Guid>>()
            .GetListAsync(t => timesheetIds.Contains(t.Id), includeDetails: true)).ToDictionary(t => t.Id);

        return rows.Select(r =>
        {
            var timesheet = timesheets.GetValueOrDefault(r.TimesheetId);
            return new SalesInvoiceTimesheetDto
            {
                Id = r.Id,
                TimesheetId = r.TimesheetId,
                EmployeeName = timesheet?.EmployeeName,
                ActivityType = r.ActivityType,
                Description = r.Description,
                FromTime = timesheet?.Details.FirstOrDefault(d => d.Id == r.TimesheetDetailId)?.FromTime,
                BillingHours = r.BillingHours,
                BillingAmount = r.BillingAmount,
            };
        }).OrderBy(r => r.FromTime).ToList();
    }

    [Authorize(MyERPPermissions.SalesInvoices.Create)]
    public async Task<SalesInvoiceDto> CreateAsync(CreateSalesInvoiceDto input)
    {
        // Input validation
        Check.NotDefaultOrNull<Guid>(input.CompanyId, nameof(input.CompanyId));
        Check.NotDefaultOrNull<Guid>(input.CustomerId, nameof(input.CustomerId));
        if (input.IssueDate == default)
            input.IssueDate = MalaysiaTime.Today;
        if (input.Items == null || input.Items.Count == 0)
            throw new Volo.Abp.BusinessException("MyERP:01007")
                .WithData("documentType", "Sales Invoice");

        // Validate all items are active
        var siItemIds = input.Items.Select(i => i.ItemId).ToArray();
        await _itemValidation.ValidateItemsForTransactionAsync(siItemIds);
        await _itemValidation.ValidateItemUomsForTransactionAsync(input.CompanyId, input.Items.Select(i => (i.ItemId, (string?)i.Uom)));

        if (input.CostCenterId.HasValue)
        {
            var ccRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<CostCenter, Guid>>();
            var cc = await ccRepo.FindAsync(input.CostCenterId.Value);
            if (cc != null && cc.CompanyId != input.CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("costCenterCompany", cc.CompanyId)
                    .WithData("invoiceCompany", input.CompanyId);
            }
            if (cc?.IsGroup == true)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("costCenter", cc.Name)
                    .WithData("detail", $"Cost Center {cc.Name} is a group cost center and cannot be used on a Sales Invoice.");
            }
        }

        if (input.ProjectId.HasValue)
        {
            var projRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Project, Guid>>();
            var proj = await projRepo.FindAsync(input.ProjectId.Value);
            if (proj != null && proj.CompanyId != input.CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("projectCompany", proj.CompanyId)
                    .WithData("invoiceCompany", input.CompanyId);
            }
        }

        if (input.WarehouseId.HasValue)
        {
            var whRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Warehouse, Guid>>();
            var wh = await whRepo.FindAsync(input.WarehouseId.Value);
            if (wh != null && wh.CompanyId != input.CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("warehouseCompany", wh.CompanyId)
                    .WithData("invoiceCompany", input.CompanyId);
            }
            // Per ERPNext PR #70547: group warehouses cannot be used on stock transaction rows
            if (wh?.IsGroup == true)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Group warehouse '{wh.Name}' cannot be used in stock transactions.");
            }
        }

        var deferredAcctIds = input.Items
            .Where(i => i.EnableDeferredRevenue && i.DeferredRevenueAccountId.HasValue)
            .Select(i => i.DeferredRevenueAccountId!.Value)
            .Distinct()
            .ToList();
        if (deferredAcctIds.Count > 0)
        {
            var acctRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Account, Guid>>();
            var accounts = await acctRepo.GetListAsync(a => deferredAcctIds.Contains(a.Id));
            var mismatch = accounts.FirstOrDefault(a => a.CompanyId != input.CompanyId);
            if (mismatch != null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("accountCompany", mismatch.CompanyId)
                    .WithData("invoiceCompany", input.CompanyId);
            }
            var groupDeferred = accounts.FirstOrDefault(a => a.IsGroup);
            if (groupDeferred != null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.AccountIsGroup)
                    .WithData("accountCode", groupDeferred.AccountCode)
                    .WithData("accountName", groupDeferred.AccountName);
            }
        }

        foreach (var row in input.Items.Where(i => i.AssetId.HasValue))
            row.IsFixedAsset = true;

        var assetIds = input.Items
            .Where(i => i.IsFixedAsset && i.AssetId.HasValue)
            .Select(i => i.AssetId!.Value)
            .Distinct()
            .ToList();
        if (assetIds.Count > 0)
        {
            if (input.UpdateStock)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "'Update Stock' cannot be checked for fixed asset sale.");
            }

            var assetRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Asset, Guid>>();
            var assets = await assetRepo.GetListAsync(a => assetIds.Contains(a.Id));
            var assetsById = assets.ToDictionary(a => a.Id);

            // Per ERPNext commit af2b95e50e: validate sold asset belongs to invoiced item, company, and valid status
            for (var idx = 0; idx < input.Items.Count; idx++)
            {
                var row = input.Items[idx];
                if (row.IsFixedAsset && row.AssetId.HasValue
                    && assetsById.TryGetValue(row.AssetId.Value, out var asset))
                {
                    SalesInvoiceManager.ValidateFixedAssetSale(
                        input.UpdateStock,
                        input.IsReturn,
                        input.CompanyId,
                        row.ItemId,
                        idx + 1,
                        asset);
                }
            }
        }

        var soItemIds = input.Items
            .Where(i => i.SalesOrderItemId.HasValue)
            .Select(i => i.SalesOrderItemId!.Value)
            .Distinct()
            .ToList();
        if (soItemIds.Count > 0)
        {
            var soQuery = await _salesOrderRepository.GetQueryableAsync();
            var crossCompanySo = soQuery
                .Where(so => so.Items.Any(i => soItemIds.Contains(i.Id)) && so.CompanyId != input.CompanyId)
                .FirstOrDefault();
            if (crossCompanySo != null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("salesOrderCompany", crossCompanySo.CompanyId)
                    .WithData("invoiceCompany", input.CompanyId);
            }

            // ERPNext check_sales_order_on_hold_or_close: a closed Sales Order cannot be billed
            // (returns are exempt).
            if (!input.IsReturn)
            {
                var closedSo = soQuery
                    .Where(so => so.Items.Any(i => soItemIds.Contains(i.Id)) && so.Status == Core.DocumentStatus.Closed)
                    .FirstOrDefault();
                if (closedSo != null)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.LinkedSalesOrderClosed)
                        .WithData("salesOrderNumber", closedSo.OrderNumber);
                }
            }
        }

        var dnItemIds = input.Items
            .Where(i => i.DeliveryNoteItemId.HasValue)
            .Select(i => i.DeliveryNoteItemId!.Value)
            .Distinct()
            .ToList();
        if (dnItemIds.Count > 0)
        {
            var dnRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<DeliveryNote, Guid>>();
            var dnQuery = await dnRepo.GetQueryableAsync();
            var crossCompanyDn = dnQuery
                .Where(dn => dn.Items.Any(i => dnItemIds.Contains(i.Id)) && dn.CompanyId != input.CompanyId)
                .FirstOrDefault();
            if (crossCompanyDn != null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("deliveryNoteCompany", crossCompanyDn.CompanyId)
                    .WithData("invoiceCompany", input.CompanyId);
            }
        }

        var companyRestriction = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.CompanyRestrictionValidationService>();
        await companyRestriction.ValidateTransactionCompanyAsync(
            "SalesInvoice", input.CompanyId,
            itemIds: siItemIds,
            customerIds: new[] { input.CustomerId },
            warehouseIds: input.WarehouseId.HasValue ? new[] { input.WarehouseId.Value } : null,
            accountIds: deferredAcctIds.Count > 0 ? deferredAcctIds : null);

        var customerForStatus = await _customerRepository.GetAsync(input.CustomerId);
        var partyValidation = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.PartyValidationService>();
        await partyValidation.ValidatePartyForTransactionAsync("Customer", isDisabled: !customerForStatus.IsActive, isFrozen: customerForStatus.IsFrozen, customerForStatus.Name, input.CompanyId);
        partyValidation.ValidateCustomerNotBlocked(customerForStatus.OnHold, customerForStatus.ReleaseDate, customerForStatus.Name, input.IssueDate);

        var invoiceNumber = await _numberGenerator.GenerateAsync("SalesInvoice", input.CompanyId);

        var invoice = new SalesInvoice(
            GuidGenerator.Create(),
            input.CompanyId,
            input.CustomerId,
            invoiceNumber,
            input.IssueDate,
            CurrentTenant.Id);

        invoice.DueDate = input.DueDate;
        invoice.CurrencyCode = input.CurrencyCode;
        invoice.ContactPersonId = input.ContactPersonId;
        invoice.ShippingContactPersonId = input.ShippingContactPersonId;

        // Per ERPNext: Price List defaults from the customer's own default when not given explicitly, if active (commit fd492100b0).
        invoice.PriceListId = input.PriceListId;
        if (!invoice.PriceListId.HasValue)
        {
            var customer = await _customerRepository.FindAsync(input.CustomerId);
            if (customer?.DefaultPriceListId.HasValue == true)
            {
                var plRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PriceList, Guid>>();
                var pl = await plRepo.FindAsync(customer.DefaultPriceListId.Value);
                if (pl != null && pl.IsActive)
                {
                    invoice.PriceListId = pl.Id;
                }
            }
        }
        if (input.FromDate.HasValue && input.ToDate.HasValue && input.FromDate.Value.Date > input.ToDate.Value.Date)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DateRangeInvalid);
        }
        invoice.CustomerPoNumber = input.CustomerPoNumber;
        invoice.FromDate = input.FromDate;
        invoice.ToDate = input.ToDate;
        invoice.IsReturn = input.IsReturn;
        invoice.IsDebitNote = input.IsDebitNote;
        invoice.IsReturnRefund = input.IsReturnRefund;
        invoice.UpdateBilledAmountInSalesOrder = input.UpdateBilledAmountInSalesOrder;
        invoice.ReturnAgainstId = input.ReturnAgainstId;
        invoice.OriginalInvoiceNumber = input.OriginalInvoiceNumber;
        invoice.OriginalInvoiceUuid = input.OriginalInvoiceUuid;
        if (invoice.IsReturn)
        {
            // Per ERPNext PR #59612 / commit 8260d62362: Keep the original invoice's advances out of the return.
            invoice.TotalAdvance = 0;
        }

        Guid? returnAgainstPriceListId = null;
        SalesInvoice? originalInvoice = null;
        if (invoice.IsReturn && invoice.ReturnAgainstId.HasValue)
        {
            originalInvoice = await _repository.FindAsync(invoice.ReturnAgainstId.Value);
            // Per ERPNext PR #59860 / commit bdab118b3a: require returned voucher's party to match before allowing its price list
            if (originalInvoice != null && originalInvoice.CustomerId == invoice.CustomerId)
            {
                returnAgainstPriceListId = originalInvoice.PriceListId;
            }
        }

        var transactionValidation = LazyServiceProvider.LazyGetRequiredService<TransactionValidationService>();
        await transactionValidation.ValidatePriceListAsync(invoice.PriceListId, invoice.IsReturn, returnAgainstPriceListId);
        invoice.IsOpening = input.IsOpening;
        invoice.IsPos = input.IsPos;
        invoice.SalesPartnerId = input.SalesPartnerId;
        invoice.CommissionRate = input.CommissionRate;
        invoice.TotalCommission = input.TotalCommission;
        invoice.IsConsolidated = input.IsConsolidated;
        invoice.ConsolidatedSalesInvoiceId = input.ConsolidatedSalesInvoiceId;
        invoice.BuyerTin = input.BuyerTin;
        invoice.SupplierTin = input.SupplierTin;
        invoice.PosProfileId = input.PosProfileId;
        invoice.EInvoiceDocType = input.EInvoiceDocType;
        invoice.IsSubmitToLhdn = input.IsSubmitToLhdn;

        invoice.ValidateDebitNote();

        if (!invoice.EInvoiceDocType.HasValue)
        {
            invoice.EInvoiceDocType = invoice.IsDebitNote
                ? EInvoiceDocumentType.DebitNote
                : (invoice.IsReturn && invoice.IsReturnRefund)
                    ? EInvoiceDocumentType.RefundNote
                    : invoice.IsReturn
                        ? EInvoiceDocumentType.CreditNote
                        : EInvoiceDocumentType.Invoice;
        }

        invoice.ValidateEInvoiceDocumentType();

        // Per MyInvois commit 780a4cf: sync buyer TIN with Customer TIN
        if (!string.IsNullOrWhiteSpace(invoice.BuyerTin))
        {
            var customer = await _customerRepository.FindAsync(invoice.CustomerId);
            if (customer != null && string.IsNullOrWhiteSpace(customer.Tin))
            {
                customer.Tin = invoice.BuyerTin;
                await _customerRepository.UpdateAsync(customer);
            }
        }
        else
        {
            var customer = await _customerRepository.FindAsync(invoice.CustomerId);
            if (customer != null && !string.IsNullOrWhiteSpace(customer.Tin))
            {
                invoice.BuyerTin = customer.Tin;
            }
        }

        if (string.IsNullOrWhiteSpace(invoice.SupplierTin))
        {
            var company = await _companyRepository.FindAsync(invoice.CompanyId);
            invoice.SupplierTin = company?.TaxId;
        }

        // Per ERPNext PR #46907 / commit 3de1b22480 & PR #63506 / commit fa940f8e71: validate if pos is opened before pos invoice creation
        if (input.IsPos && !input.IsConsolidated)
        {
            var posOpeningRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PosOpeningEntry, Guid>>();
            var openingQuery = await posOpeningRepo.GetQueryableAsync();

            if (input.PosProfileId.HasValue)
            {
                var openSessions = openingQuery.Where(e =>
                    e.CompanyId == input.CompanyId
                    && e.PosProfileId == input.PosProfileId.Value
                    && e.Status == PosOpeningStatus.Open).ToList();

                if (!openSessions.Any())
                {
                    var profileRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PosProfile, Guid>>();
                    var profile = await profileRepo.FindAsync(input.PosProfileId.Value);
                    var profileName = profile?.ProfileName ?? input.PosProfileId.Value.ToString();
                    throw new BusinessException(MyERPDomainErrorCodes.NoPosOpeningEntry)
                        .WithData("posProfile", profileName);
                }

                if (openSessions.Count > 1)
                {
                    var profileRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PosProfile, Guid>>();
                    var profile = await profileRepo.FindAsync(input.PosProfileId.Value);
                    var profileName = profile?.ProfileName ?? input.PosProfileId.Value.ToString();
                    throw new BusinessException(MyERPDomainErrorCodes.PosMultipleOpenSessions)
                        .WithData("posProfile", profileName);
                }

                var openingEntry = openSessions[0];
                var invoicePostingDateTime = input.IssueDate;
                var openingStart = openingEntry.OpeningDate.Date.Add(openingEntry.OpeningTime.TimeOfDay);

                if (invoicePostingDateTime.Date != openingEntry.OpeningDate.Date || invoicePostingDateTime < openingStart)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.PosPostingDateTimeBeforeOpening)
                        .WithData("openingStart", openingStart.ToString("yyyy-MM-dd HH:mm:ss"));
                }

                if (invoicePostingDateTime.Date < MalaysiaTime.Today)
                {
                    // Backdated session allowed
                }
                else if (openingEntry.OpeningDate.Date != MalaysiaTime.Today)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.PosOutdatedOpeningSession)
                        .WithData("openingDate", openingEntry.OpeningDate.ToString("yyyy-MM-dd"))
                        .WithData("currentDate", MalaysiaTime.Now.ToString("yyyy-MM-dd"));
                }
            }
            else
            {
                var hasOpenSession = openingQuery.Any(e =>
                    e.CompanyId == input.CompanyId
                    && e.Status == PosOpeningStatus.Open);
                if (!hasOpenSession)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.NoPosOpeningEntry)
                        .WithData("posProfile", "Default");
                }
            }
        }

        invoice.UpdateStock = input.UpdateStock;
        // Skip stock update for items already delivered via Delivery Note to prevent double deduction (PR #55311)
        if (input.Items.Any(i => i.DeliveryNoteItemId.HasValue))
        {
            invoice.UpdateStock = false;
        }
        invoice.WarehouseId = input.WarehouseId;
        invoice.CostCenterId = input.CostCenterId;
        invoice.ProjectId = input.ProjectId;

        // Per gotcha #468: project-customer cross-validation
        if (input.ProjectId.HasValue)
        {
            var projectRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Projects.Entities.Project, Guid>>();
            var project = await projectRepo.FindAsync(input.ProjectId.Value);
            if (project != null && project.CustomerId.HasValue && project.CustomerId.Value != input.CustomerId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ProjectCustomerMismatch)
                    .WithData("projectName", project.ProjectName);
            }
        }

        // Set party account (debit_to):
        // Returns & Debit Notes: inherit from original invoice (ensures account match validation works)
        // Normal: company default receivable account
        var companyForAcct = await _companyRepository.GetAsync(input.CompanyId);
        if ((input.IsReturn || input.IsDebitNote) && input.ReturnAgainstId.HasValue)
        {
            originalInvoice ??= await _repository.GetAsync(input.ReturnAgainstId.Value);

            // Validate customer and company match original document (ERPNext PR #48588 / commit e073075834)
            if (originalInvoice.CustomerId != input.CustomerId || originalInvoice.CompanyId != input.CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ReturnPartyMismatch)
                    .WithData("documentType", input.IsDebitNote ? "Debit Note" : "Sales Invoice")
                    .WithData("returnCustomer", input.CustomerId)
                    .WithData("originalCustomer", originalInvoice.CustomerId);
            }

            // Prohibit return or debit note for consolidated POS invoices (ERPNext PR #47251 / commit 483c4a3271)
            if (originalInvoice.IsEInvoiceOnly)
            {
                throw new BusinessException(MyERPDomainErrorCodes.EInvoiceOnlyDocument)
                    .WithData("invoiceNumber", originalInvoice.InvoiceNumber);
            }

            if (originalInvoice.IsConsolidated && originalInvoice.IsPos)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Cannot create return or debit note for consolidated invoice {originalInvoice.InvoiceNumber}.");
            }

            invoice.DebitToAccountId = originalInvoice.DebitToAccountId;
        }
        else
        {
            invoice.DebitToAccountId = await LazyServiceProvider.LazyGetRequiredService<PartyAccountResolver>()
                .ResolveReceivableAsync(companyForAcct, input.CustomerId, invoice.CurrencyCode) ?? Guid.Empty;
        }

        // Opening invoices: clear payment terms (accounting-only, no schedule needed)
        // Per DO-NOT: "Skip Payment Schedule opening invoice exclusion (is_opening=Yes must clear)"
        if (invoice.IsOpening)
        {
            invoice.PaymentTermsTemplateId = null;
        }

        // Payment terms resolution: explicit → customer default → null (skip for opening invoices)
        if (!invoice.IsOpening && input.PaymentTermsTemplateId.HasValue)
        {
            invoice.PaymentTermsTemplateId = input.PaymentTermsTemplateId;
        }
        else if (!invoice.IsOpening)
        {
            var customerRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.Customer, Guid>>();
            var customer = await customerRepo.FindAsync(input.CustomerId);
            if (customer?.DefaultPaymentTermsTemplateId.HasValue == true)
            {
                invoice.PaymentTermsTemplateId = customer.DefaultPaymentTermsTemplateId;
            }
        }

        invoice.Notes = input.Notes;
        var termsResolution = LazyServiceProvider.LazyGetRequiredService<MyERP.Core.DomainServices.TermsResolutionService>();
        var (sellingTermsId, sellingTerms) = await termsResolution.ResolveSellingTermsAsync(
            invoice.Status, invoice.CompanyId, input.TermsAndConditionsId, input.Terms);
        invoice.TermsAndConditionsId = sellingTermsId;
        invoice.Terms = sellingTerms;

        // Auto-fill addresses from customer
        var partyDefaults = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.PartyDefaultsService>();
        var billingAddr = await partyDefaults.GetPrimaryAddressAsync("Customer", input.CustomerId);
        if (billingAddr != null) invoice.BillingAddressId = billingAddr.Id;
        var shippingAddr = await partyDefaults.GetShippingAddressAsync("Customer", input.CustomerId);
        if (shippingAddr != null) invoice.ShippingAddressId = shippingAddr.Id;

        // Auto-resolve exchange rate for multi-currency invoices
        if (!string.IsNullOrEmpty(input.CurrencyCode))
        {
            var company = await _companyRepository.GetAsync(input.CompanyId);
            if (input.CurrencyCode != company.CurrencyCode)
            {
                invoice.ExchangeRate = await _exchangeService.GetExchangeRateAsync(
                    input.CurrencyCode, company.CurrencyCode, input.IssueDate);
                await EnsureExchangeRateNotStaleAsync(input.CurrencyCode, company.CurrencyCode);
            }
        }

        foreach (var item in input.Items)
        {
            // Row tax arrives as a magnitude; a return gives tax back.
            var rowTax = invoice.IsReturn ? -Math.Abs(item.TaxAmount) : item.TaxAmount;
            invoice.AddItem(item.ItemId, item.Description, item.Quantity, item.UnitPrice, rowTax, item.Uom);
            var added = invoice.Items.Last();
            added.SalesOrderItemId = item.SalesOrderItemId;
            added.DeliveryNoteItemId = item.DeliveryNoteItemId;
            added.ProductBundleId = item.ProductBundleId;
            added.ClassificationCode = EInvoice.LhdnClassificationCodes.NormalizeAndValidate(item.ClassificationCode);

            if (originalInvoice != null)
            {
                var origItem = originalInvoice.Items.FirstOrDefault(oi =>
                    (item.SalesOrderItemId.HasValue && oi.SalesOrderItemId == item.SalesOrderItemId) ||
                    (item.DeliveryNoteItemId.HasValue && oi.DeliveryNoteItemId == item.DeliveryNoteItemId) ||
                    (!item.SalesOrderItemId.HasValue && !item.DeliveryNoteItemId.HasValue && oi.ItemId == item.ItemId));
                if (origItem != null)
                {
                    added.SalesOrderItemId ??= origItem.SalesOrderItemId;
                    added.DeliveryNoteItemId ??= origItem.DeliveryNoteItemId;
                    added.PurchaseInvoiceItemId ??= origItem.PurchaseInvoiceItemId;
                    added.ProductBundleId ??= origItem.ProductBundleId;
                    added.ClassificationCode ??= origItem.ClassificationCode;
                    added.TaxCategoryId ??= origItem.TaxCategoryId;
                }
            }

            if (!added.ProductBundleId.HasValue && added.SalesOrderItemId.HasValue)
            {
                var soQuery = await _salesOrderRepository.GetQueryableAsync();
                var linkedSo = soQuery.FirstOrDefault(so => so.Items.Any(i => i.Id == added.SalesOrderItemId.Value));
                var linkedSoItem = linkedSo?.Items.FirstOrDefault(i => i.Id == added.SalesOrderItemId.Value);
                added.ProductBundleId = linkedSoItem?.ProductBundleId;
            }

            if (!added.ProductBundleId.HasValue)
            {
                var bundleRepo = LazyServiceProvider.LazyGetService<IRepository<ProductBundle, Guid>>();
                if (bundleRepo != null)
                {
                    var bundleQuery = await bundleRepo.GetQueryableAsync();
                    var activeBundle = bundleQuery.FirstOrDefault(b => b.ItemId == added.ItemId && b.IsActive && !b.IsDisabled);
                    if (activeBundle != null)
                    {
                        added.ProductBundleId = activeBundle.Id;
                    }
                }
            }

            added.IsFixedAsset = item.IsFixedAsset;
            added.AssetId = item.AssetId;
            if (item.EnableDeferredRevenue)
            {
                added.EnableDeferredRevenue = true;
                added.DeferredRevenueAccountId = item.DeferredRevenueAccountId;
                added.ServiceStartDate = item.ServiceStartDate;
                added.ServiceEndDate = item.ServiceEndDate;
                added.ServiceStopDate = item.ServiceStopDate;
            }
        }

        // Resolve UOM conversion factors for direct SI creation (when UpdateStock=true, stock needs StockQty)
        var uomSvc = LazyServiceProvider.LazyGetRequiredService<Inventory.DomainServices.UomConversionService>();
        var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Item, Guid>>();
        foreach (var siItem in invoice.Items)
        {
            var itemEntity = await itemRepo.FindAsync(siItem.ItemId);
            if (itemEntity != null)
            {
                siItem.StockUom = itemEntity.Uom ?? "Unit";
                if (invoice.IsConsolidated)
                {
                    siItem.ClassificationCode = EInvoice.EInvoiceConsts.ConsolidatedClassificationCode;
                }
                else if (string.IsNullOrWhiteSpace(siItem.ClassificationCode) && !string.IsNullOrWhiteSpace(itemEntity.LhdnClassificationCode))
                {
                    siItem.ClassificationCode = itemEntity.LhdnClassificationCode;
                }
                siItem.TaxCategoryId ??= itemEntity.TaxCategoryId;
                var inputItem = input.Items.FirstOrDefault(i => i.ItemId == siItem.ItemId);
                if (inputItem?.ConversionFactor.HasValue == true && inputItem.ConversionFactor.Value > 0)
                {
                    siItem.ConversionFactor = inputItem.ConversionFactor.Value;
                }
                else if (!string.IsNullOrEmpty(siItem.Uom) && !string.Equals(siItem.Uom, siItem.StockUom, StringComparison.OrdinalIgnoreCase))
                {
                    siItem.ConversionFactor = await uomSvc.GetConversionFactorAsync(
                        siItem.ItemId, siItem.Uom, siItem.StockUom);
                }
            }
        }

        // Accounting dimensions
        invoice.CostCenterId = input.CostCenterId;
        invoice.ProjectId = input.ProjectId;

        // Apply pricing rules (auto-discount based on configured rules)
        if (!invoice.IsReturn)
        {
            var pricingContexts = invoice.Items.Select(i => new PricingRuleContext
            {
                ItemId = i.ItemId,
                ItemName = i.Description,
                Qty = i.Quantity,
                Rate = i.UnitPrice,
            }).ToList();

            await _pricingRuleService.ApplyToItemsAsync(
                pricingContexts, invoice.IssueDate, "Selling",
                invoice.CustomerId, invoice.CompanyId);

            for (int idx = 0; idx < invoice.Items.Count; idx++)
            {
                var ctx = pricingContexts[idx];
                if (ctx.DiscountedRate > 0 && ctx.DiscountedRate != ctx.Rate)
                {
                    invoice.Items[idx].UnitPrice = ctx.DiscountedRate;
                }
            }
        }

        // Document-level discount. Comes after the pricing rules: a percentage refers to the rates they leave.
        if (invoice.IsReturn)
        {
            if (originalInvoice != null) invoice.InheritDocumentDiscount(originalInvoice);
        }
        else
        {
            invoice.SetDocumentDiscount(input.AdditionalDiscountPercentage, input.DiscountAmount, input.ApplyDiscountOn);

            // Item.MaxDiscount ceiling (ERPNext selling_controller.validate_max_discount, Gotcha #3222)
            if (invoice.DiscountAmount != 0)
                await ValidateInvoiceDiscountCeilingAsync(invoice);
        }

        // Auto-generate due date from Payment Terms Template
        // Per DO-NOT: opening invoices with is_opening="Yes" must clear payment_terms_template entirely
        if (input.PaymentTermsTemplateId.HasValue && !input.DueDate.HasValue && !invoice.IsOpening)
        {
            var template = await _paymentTermsRepository.GetAsync(input.PaymentTermsTemplateId.Value);
            var schedule = template.GenerateSchedule(input.IssueDate, invoice.GrandTotal);
            if (schedule.Count > 0)
            {
                // Set DueDate to the last (final) payment due date
                invoice.DueDate = schedule.Max(s => s.DueDate);
            }
        }

        // Apply coupon code discount if provided (PR #59581 / commit 2cc77651b7: count coupons once across linked invoices)
        if (!string.IsNullOrWhiteSpace(input.CouponCode))
        {
            var countsCoupon = await CountsCouponUseAsync(
                invoice.CompanyId, invoice.CustomerId, input.CouponCode, input.IsReturn, input.IsConsolidated, input.Items.Select(i => i.SalesOrderItemId));
            if (countsCoupon)
            {
                var couponService = LazyServiceProvider.LazyGetRequiredService<CouponCodeAppService>();
                var pricingRuleId = await couponService.ValidateAndApplyAsync(
                    input.CouponCode, input.CustomerId, input.IssueDate);
                var pricingRuleRepo = LazyServiceProvider.LazyGetService<IRepository<PricingRule, Guid>>();
                var couponRule = pricingRuleRepo != null ? await pricingRuleRepo.FindAsync(pricingRuleId) : null;
                if (couponRule != null && invoice.Items.Count > 0)
                {
                    var updatedPrices = CouponCode.CalculateDiscountedUnitPrices(
                        couponRule,
                        invoice.Items.Select(i => (i.ItemId, i.Quantity, i.UnitPrice)).ToList());
                    for (int idx = 0; idx < invoice.Items.Count; idx++)
                    {
                        invoice.Items[idx].UnitPrice = updatedPrices[idx];
                    }
                    invoice.RecalculateTotals();
                }
            }
            invoice.CouponCode = input.CouponCode.Trim().ToUpperInvariant();
            invoice.Notes = string.IsNullOrEmpty(invoice.Notes)
                ? $"Coupon: {invoice.CouponCode}"
                : $"{invoice.Notes} | Coupon: {invoice.CouponCode}";
        }

        // Apply loyalty points redemption if requested
        if (input.LoyaltyPointsToRedeem < 0)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("requested", input.LoyaltyPointsToRedeem)
                .WithData("detail", "Loyalty Points to redeem must be greater than 0.");
        }

        if (input.LoyaltyPointsToRedeem > 0 && !input.IsReturn)
        {
            var customer = await _customerRepository.GetAsync(input.CustomerId);
            var loyaltyService = LazyServiceProvider.LazyGetService<LoyaltyPointService>();
            Sales.Entities.LoyaltyProgram? program = null;

            if (customer.LoyaltyProgramId.HasValue)
            {
                var programRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.LoyaltyProgram, Guid>>();
                program = await programRepo.GetAsync(customer.LoyaltyProgramId.Value);
            }
            else if (loyaltyService != null)
            {
                var resolved = await loyaltyService.ResolveProgramForCustomerAsync(customer, invoice.CompanyId, invoice.IssueDate);
                program = resolved.Program;
            }

            if (program == null)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Customer isn't enrolled in any Loyalty Program.");
            }

            if (!program.IsEnabled)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Loyalty Program '{program.Name}' is disabled.");
            }

            if (invoice.CompanyId != Guid.Empty && program.CompanyId != Guid.Empty && program.CompanyId != invoice.CompanyId)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("programCompany", program.CompanyId)
                    .WithData("transactionCompany", invoice.CompanyId)
                    .WithData("detail", "The Loyalty Program isn't valid for the selected company.");
            }

            if (loyaltyService != null)
            {
                var availablePoints = await loyaltyService.GetAvailablePointsAsync(customer.Id, program.Id, invoice.IssueDate);
                if (input.LoyaltyPointsToRedeem > availablePoints)
                {
                    throw new Volo.Abp.BusinessException("MyERP:03011")
                        .WithData("requested", input.LoyaltyPointsToRedeem)
                        .WithData("available", availablePoints);
                }
            }

            // Determine customer's actual tier from cumulative spend (matching RedeemPointsAsync)
            Sales.Entities.LoyaltyProgramTier? tier = null;
            if (program.Tiers.Any())
            {
                var totalSpent = loyaltyService != null
                    ? await loyaltyService.GetTotalSpentAsync(customer.Id, program.Id)
                    : 0m;
                tier = program.DetermineTier(totalSpent, 0m);
            }

            if (tier != null)
            {
                // CalculateRedemptionValue is in company currency; convert to invoice currency before validating
                var baseRedemptionValue = program.CalculateRedemptionValue(input.LoyaltyPointsToRedeem, tier);
                var invoiceFx = invoice.ExchangeRate > 0m ? invoice.ExchangeRate : 1m;
                var redemptionValue = Math.Round(baseRedemptionValue / invoiceFx, 2, MidpointRounding.AwayFromZero);

                // Per ERPNext validate_loyalty_points: loyalty amount cannot exceed invoice total
                var effectiveTotal = (!invoice.DisableRoundedTotal && invoice.RoundedTotal != 0m)
                    ? invoice.RoundedTotal
                    : invoice.GrandTotal;
                if (redemptionValue > effectiveTotal)
                {
                    throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("redemptionValue", redemptionValue)
                        .WithData("invoiceTotal", effectiveTotal)
                        .WithData("detail", "You can't redeem Loyalty Points having more value than the Total Amount.");
                }

                invoice.LoyaltyPointsRedeemed = input.LoyaltyPointsToRedeem;
                invoice.LoyaltyRedemptionAmount = redemptionValue;
                invoice.LoyaltyProgramId = program.Id;
            }
        }

        await _repository.InsertAsync(invoice, autoSave: true);

        if (input.SalesTeam is { Count: > 0 })
        {
            await CreateSalesTeamEntriesAsync(invoice, input.SalesTeam);
        }
        else if (invoice.IsReturn && invoice.ReturnAgainstId.HasValue)
        {
            var teamRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesTeamEntry, Guid>>();
            var teamQuery = await teamRepo.GetQueryableAsync();
            var origEntries = teamQuery.Where(e => e.ParentType == "SalesInvoice" && e.ParentId == invoice.ReturnAgainstId.Value).ToList();
            if (origEntries.Count > 0)
            {
                var eligibleAmount = await SalesTeamService.CalculateEligibleAmountAsync(
                    invoice.Items.Select(i => (i.ItemId, i.LineTotal)), invoice.ExchangeRate);
                var inputs = origEntries.Select(s => new SalesTeamAllocationInput
                {
                    SalesPersonId = s.SalesPersonId,
                    AllocatedPercentage = s.AllocatedPercentage,
                    CommissionRate = s.CommissionRate // preserve return rate
                });
                await SalesTeamService.SetSalesTeamAsync("SalesInvoice", invoice.Id, eligibleAmount, inputs, true, invoice.ReturnAgainstId);
            }
        }
        else
        {
            // Per ERPNext PR #61835: mapped sales team from SO or DN uses current master rate
            var linkedSoId = invoice.Items.FirstOrDefault(i => i.SalesOrderItemId.HasValue)?.SalesOrderItemId;
            var linkedDnId = invoice.Items.FirstOrDefault(i => i.DeliveryNoteItemId.HasValue)?.DeliveryNoteItemId;
            Guid? sourceDocId = null;
            string? sourceParentType = null;

            if (linkedDnId.HasValue)
            {
                var dnRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<DeliveryNote, Guid>>();
                var dnQuery = await dnRepo.GetQueryableAsync();
                var dn = dnQuery.FirstOrDefault(d => d.Items.Any(item => item.Id == linkedDnId.Value));
                if (dn != null)
                {
                    sourceDocId = dn.Id;
                    sourceParentType = "DeliveryNote";
                }
            }

            if (!sourceDocId.HasValue && linkedSoId.HasValue)
            {
                var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrder, Guid>>();
                var soQuery = await soRepo.GetQueryableAsync();
                var so = soQuery.FirstOrDefault(s => s.Items.Any(item => item.Id == linkedSoId.Value));
                if (so != null)
                {
                    sourceDocId = so.Id;
                    sourceParentType = "SalesOrder";
                }
            }

            if (sourceDocId.HasValue && sourceParentType != null)
            {
                var teamRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesTeamEntry, Guid>>();
                var teamQuery = await teamRepo.GetQueryableAsync();
                var sourceEntries = teamQuery.Where(e => e.ParentType == sourceParentType && e.ParentId == sourceDocId.Value).ToList();
                if (sourceEntries.Count > 0)
                {
                    var eligibleAmount = await SalesTeamService.CalculateEligibleAmountAsync(
                        invoice.Items.Select(i => (i.ItemId, i.LineTotal)), invoice.ExchangeRate);
                    var inputs = sourceEntries.Select(s => new SalesTeamAllocationInput
                    {
                        SalesPersonId = s.SalesPersonId,
                        AllocatedPercentage = s.AllocatedPercentage,
                        CommissionRate = null // fetch master rate
                    });
                    await SalesTeamService.SetSalesTeamAsync("SalesInvoice", invoice.Id, eligibleAmount, inputs);
                }
            }
        }

        // Persist payment schedule entries (after invoice saved so we have the ID)
        if (input.PaymentTermsTemplateId.HasValue && !invoice.IsOpening)
        {
            var template = await _paymentTermsRepository.GetAsync(input.PaymentTermsTemplateId.Value);
            var schedule = template.GenerateSchedule(input.IssueDate, invoice.GrandTotal);
            foreach (var line in schedule)
            {
                var basePaymentAmount = Math.Round(line.PaymentAmount * invoice.ExchangeRate, 2);
                var entry = new PaymentScheduleEntry(
                    GuidGenerator.Create(), "SalesInvoice", invoice.Id,
                    line.DueDate, line.InvoicePortion, line.PaymentAmount,
                    line.Description)
                {
                    BasePaymentAmount = basePaymentAmount,
                };
                await _paymentScheduleRepository.InsertAsync(entry);
            }
        }

        // Auto-adjust advance from linked Sales Order
        // Per ERPNext: set_advances() on SI creation auto-fetches advance payments
        // and deducts from grand total via TotalAdvance field
        if (!invoice.IsReturn && !invoice.IsOpening)
        {
            await AdjustAdvanceFromSalesOrderAsync(invoice);
        }

        var createResultDto = ObjectMapper.Map<SalesInvoice, SalesInvoiceDto>(invoice);
        await AttachSalesTeamAsync(createResultDto);
        return createResultDto;
    }

    [Authorize(MyERPPermissions.SalesInvoices.Submit)]
    public async Task<SalesInvoiceDto> SubmitAsync(Guid id)
    {
        var invoice = await _repository.GetAsync(id);

        var customerForStatus = await _customerRepository.GetAsync(invoice.CustomerId);
        var partyValidation = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.PartyValidationService>();
        await partyValidation.ValidatePartyForTransactionAsync("Customer", isDisabled: !customerForStatus.IsActive, isFrozen: customerForStatus.IsFrozen, customerForStatus.Name, invoice.CompanyId);
        partyValidation.ValidateCustomerNotBlocked(customerForStatus.OnHold, customerForStatus.ReleaseDate, customerForStatus.Name, invoice.IssueDate);

        // Authorization control: high-value transaction approval check
        // Per ERPNext: Authorization Rules check based on GrandTotal/Discount/Customerwise
        var authControl = LazyServiceProvider.LazyGetRequiredService<MyERP.Core.DomainServices.AuthorizationControlService>();
        var userRoles = (CurrentUser.Roles ?? Array.Empty<string>()).ToArray();
        await authControl.ValidateApprovingAuthorityAsync(
            "SalesInvoice", invoice.CompanyId,
            CurrentUser.Id ?? Guid.Empty, userRoles, invoice.GrandTotal);

        // Return document validation (domain service)
        if (invoice.IsReturn)
        {
            await _invoiceManager.ValidateReturnAsync(invoice);
            // Block zero-qty items on stock-affecting returns (corrupts FIFO queue)
            SalesInvoiceManager.ValidateReturnWithStockNoZeroQty(invoice);
        }

        if (invoice.InterCompanyPurchaseInvoiceId.HasValue && invoice.Items.Any(i => i.PurchaseInvoiceItemId.HasValue))
        {
            var interCompanyService = LazyServiceProvider
                .LazyGetService<Core.DomainServices.InterCompanyTransactionService>();
            if (interCompanyService != null)
            {
                var companyForAllowance = await _companyRepository.FindAsync(invoice.CompanyId);
                await interCompanyService.ValidateInternalSalesInvoiceQtyAsync(
                    invoice,
                    companyForAllowance?.OverDeliveryReceiptAllowance ?? 0m);
            }
        }

        // Fixed asset rows: duplicates (PR #63881), item/company/status (commit af2b95e50e), quantity (PR #51363)
        var invoiceAssets = LazyServiceProvider.LazyGetRequiredService<SalesInvoiceAssetService>();
        await invoiceAssets.ValidateForSubmitAsync(invoice);

        // Credit limit validation (enforced at SI submit per ERPNext rules, skip for returns)
        if (!invoice.IsReturn)
        {
            var invoiceBaseTotal = invoice.GrandTotal * (invoice.ExchangeRate > 0 ? invoice.ExchangeRate : 1m);
            var creditCheckSoItemIds = invoice.Items
                .Where(i => i.SalesOrderItemId.HasValue)
                .Select(i => i.SalesOrderItemId!.Value)
                .Distinct()
                .ToList();
            await _creditLimitService.ValidateCreditLimitAsync(
                invoice.CustomerId, invoiceBaseTotal, invoice.CompanyId, userRoles,
                isAtSalesOrder: false,
                linkedSalesOrderIds: null,
                linkedSalesOrderItemIds: creditCheckSoItemIds.Count > 0 ? creditCheckSoItemIds : null,
                isDeliveryNote: false);

            // Overdue billing threshold check (Malaysia compliance)
            // Per ERPNext check_overdue_billing_threshold: blocks new SI when overdue exceeds threshold
            await _creditLimitService.ValidateOverdueBillingThresholdAsync(invoice.CustomerId, invoice.CompanyId, userRoles);

            // Credit utilization warning: notify when approaching limit (80%+)
            try
            {
                var customerRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.Customer, Guid>>();
                var customer = await customerRepo.GetAsync(invoice.CustomerId);
                if (customer.CreditLimit > 0)
                {
                    var outstanding = invoiceBaseTotal;
                    var utilization = outstanding / customer.CreditLimit * 100;
                    if (utilization >= 80 && CurrentUser.Id.HasValue)
                    {
                        var notifSvc = LazyServiceProvider.LazyGetRequiredService<Notification.DomainServices.BusinessNotificationService>();
                        await notifSvc.NotifyCreditLimitWarningAsync(
                            CurrentUser.Id.Value, customer.Name, customer.CreditLimit, outstanding, invoice.TenantId);
                    }
                }
            }
            catch (Exception ex) { Logger.LogWarning(ex, "Credit limit notification failed for SI {Id}", invoice.Id); }

            var customerEntity = await _customerRepository.FindAsync(invoice.CustomerId);
            var isInternalCustomer = customerEntity?.RepresentsCompanyId.HasValue ?? false;
            var isInternalTransfer = isInternalCustomer && customerEntity!.RepresentsCompanyId == invoice.CompanyId;

            if (isInternalTransfer)
            {
                var transferCompany = await _companyRepository.FindAsync(invoice.CompanyId);
                Core.DomainServices.InterCompanyTransactionService.ValidateInternalTransferGuards(
                    invoice.CurrencyCode,
                    transferCompany?.CurrencyCode,
                    invoice.Items.Any(i => i.ProductBundleId.HasValue));
            }

            // Selling price validation: per ERPNext validate_selling_price (commits ed42be1c15 & 8cd5a12107):
            // Skip return invoices and internal transfers; keep last purchase rate check for inter-company sales
            // while skipping warehouse valuation rate; check both for external customers.
            if (!invoice.IsReturn
                && !isInternalTransfer
                && await SettingProvider.IsTrueAsync(MyERP.Settings.MyERPSettings.Selling.ValidateSellingPrice))
            {
                var itemRepoForPrice = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Item, Guid>>();
                var prRepoForPrice = LazyServiceProvider.LazyGetService<IRepository<Purchasing.Entities.PurchaseReceipt, Guid>>();
                var piRepoForPrice = LazyServiceProvider.LazyGetService<IRepository<Purchasing.Entities.PurchaseInvoice, Guid>>();
                var siPriceLines = invoice.Items
                    .Select(i => new SalesInvoiceManager.SellingPriceLineCheck(
                        i.ItemId, i.UnitPrice, i.Description, i.ConversionFactor, invoice.WarehouseId, i.IsFixedAsset))
                    .ToList();
                await SalesInvoiceManager.ValidateDocumentSellingPriceAsync(
                    invoice.CompanyId,
                    invoice.IsReturn,
                    isInternalTransfer,
                    isInternalCustomer,
                    invoice.ExchangeRate,
                    siPriceLines,
                    _valuationService,
                    itemRepoForPrice,
                    prRepoForPrice,
                    piRepoForPrice,
                    invoice.IsDebitNote);
            }

            // Mandatory SO/DN linkage (Selling Settings or Customer flags: "Is SO/DN required for Sales Invoice?")
            // ERPNext so_dn_required: the Selling Settings switch enforces, and the customer flag
            // ("Allow sales invoice creation without sales order/delivery note") exempts.
            var soRequired = !(customerEntity?.SoRequired ?? false) && await SettingProvider.IsTrueAsync(MyERP.Settings.MyERPSettings.Selling.SoRequired);
            var dnRequired = !(customerEntity?.DnRequired ?? false) && await SettingProvider.IsTrueAsync(MyERP.Settings.MyERPSettings.Selling.DnRequired);
            SalesInvoiceManager.ValidateSoRequired(invoice, soRequired);

            ISet<Guid>? skipDeliverySoItemIds = null;
            var linkedSoItemIds = invoice.Items
                .Where(i => i.SalesOrderItemId.HasValue)
                .Select(i => i.SalesOrderItemId!.Value)
                .Distinct()
                .ToList();
            if ((dnRequired || (invoice.UpdateStock && !invoice.IsReturn)) && linkedSoItemIds.Count > 0)
            {
                var linkedOrders = (await _salesOrderRepository.GetQueryableAsync())
                    .Where(so => so.Items.Any(soi => linkedSoItemIds.Contains(soi.Id)))
                    .ToList();

                // Per ERPNext commits f3d29a314e & a3d2c6e60d (sales_invoice.py validate_dropship_item):
                // drop-shipped items are delivered directly by the supplier, so Sales/POS Invoice cannot update stock.
                if (invoice.UpdateStock && !invoice.IsReturn)
                {
                    var dropShipSoItemIds = linkedOrders
                        .SelectMany(so => so.Items.Where(i => i.DeliveredBySupplier))
                        .Select(i => i.Id)
                        .ToHashSet();
                    SalesInvoiceManager.ValidateDropShipStockUpdate(invoice, dropShipSoItemIds);
                }

                if (dnRequired)
                {
                    skipDeliverySoItemIds = linkedOrders
                        .SelectMany(so => so.Items.Where(i => i.DeliveredBySupplier || i.SkipDelivery || so.SkipDeliveryNote))
                        .Select(i => i.Id)
                        .ToHashSet();
                }
            }
            SalesInvoiceManager.ValidateDnRequired(invoice, dnRequired, skipDeliverySoItemIds);

            // Project must belong to the invoice's customer (prevents billing/costing
            // against a different customer's project) — same rule as Sales Order.
            var transactionValidation = LazyServiceProvider
                .LazyGetRequiredService<MyERP.Core.DomainServices.TransactionValidationService>();

            Guid? returnAgainstPriceListId = null;
            if (invoice.IsReturn && invoice.ReturnAgainstId.HasValue)
            {
                var originalInvoice = await _repository.FindAsync(invoice.ReturnAgainstId.Value);
                // Per ERPNext PR #59860 / commit bdab118b3a: require returned voucher's party to match before allowing its price list
                if (originalInvoice != null && originalInvoice.CustomerId == invoice.CustomerId)
                {
                    returnAgainstPriceListId = originalInvoice.PriceListId;
                }
            }
            await transactionValidation.ValidatePriceListAsync(invoice.PriceListId, invoice.IsReturn, returnAgainstPriceListId);

            if (invoice.ProjectId.HasValue)
            {
                await transactionValidation.ValidateProjectCustomerAsync(invoice.ProjectId, invoice.CustomerId);
            }

            // Maintain same rate throughout the sales cycle (Selling Settings)
            if (await SettingProvider.IsTrueAsync(MyERP.Settings.MyERPSettings.Selling.MaintainSameRate))
            {
                var rateCheckSoItemIds = invoice.Items
                    .Where(i => i.SalesOrderItemId.HasValue)
                    .Select(i => i.SalesOrderItemId!.Value)
                    .Distinct()
                    .ToList();

                if (rateCheckSoItemIds.Any())
                {
                    var rateCheckOrders = (await _salesOrderRepository.GetQueryableAsync())
                        .Where(so => so.Items.Any(soi => rateCheckSoItemIds.Contains(soi.Id)))
                        .ToList();
                    var soItemRates = rateCheckOrders.SelectMany(so => so.Items)
                        .Where(soi => rateCheckSoItemIds.Contains(soi.Id))
                        .ToDictionary(soi => soi.Id, soi => soi.UnitPrice);

                    var rateAction = await SettingProvider.GetOrNullAsync(MyERP.Settings.MyERPSettings.Selling.MaintainSameRateAction) ?? "Stop";
                    var overrideRole = await SettingProvider.GetOrNullAsync(MyERP.Settings.MyERPSettings.Selling.RoleToOverrideStopAction);
                    var canOverride = !string.IsNullOrEmpty(overrideRole)
                        && (CurrentUser.Roles ?? Array.Empty<string>()).Contains(overrideRole);

                    var rateLines = invoice.Items
                        .Where(i => i.SalesOrderItemId.HasValue && soItemRates.ContainsKey(i.SalesOrderItemId.Value))
                        .Select(i => (i.Description, i.UnitPrice, soItemRates[i.SalesOrderItemId!.Value], "Sales Order"));

                    transactionValidation.ValidateMaintainSameRate(rateLines, rateAction, canOverride);
                }
            }
        }

        // Server-side tax recalculation (delegated to domain service)
        // Per ERPNext PR #58483 (commit e08a166281): skip tax addition for opening invoices
        // as outstanding amount is entered inclusive of tax.
        if (!invoice.IsOpening)
        {
            var taxRecalcService = LazyServiceProvider.LazyGetRequiredService<TransactionTaxRecalculationService>();
            // Fill in whichever of percentage / amount is missing (ERPNext PR #47806)
            if (!invoice.IsReturn && (invoice.AdditionalDiscountPercentage != 0) != (invoice.DiscountAmount != 0))
                invoice.SetDocumentDiscount(invoice.AdditionalDiscountPercentage, invoice.DiscountAmount, invoice.ApplyDiscountOn);
            if (!invoice.IsReturn && invoice.DiscountAmount != 0)
                await ValidateInvoiceDiscountCeilingAsync(invoice);

            var totals = await taxRecalcService.RecalculateAsync(new TaxRecalculationInput
            {
                DocumentType = "SalesInvoice",
                DocumentId = invoice.Id,
                Items = invoice.Items.Select(i => new TaxItemInput
                {
                    ItemId = i.ItemId, Quantity = i.Quantity, UnitPrice = i.UnitPrice, TaxAmount = i.TaxAmount
                }).ToList(),
                ExchangeRate = invoice.ExchangeRate,
                DiscountAmount = invoice.DiscountAmount,
                IsDiscountOnGrandTotal = !Tax.DocumentDiscount.IsOnNetTotal(invoice.ApplyDiscountOn),
            });
            invoice.NetTotal = totals.NetTotal;
            invoice.BaseNetTotal = totals.BaseNetTotal;
            invoice.TaxAmount = totals.TaxAmount;
            invoice.GrandTotal = totals.GrandTotal;
            invoice.BaseTaxAmount = totals.BaseTaxAmount;
            invoice.BaseGrandTotal = totals.BaseGrandTotal;
        }

        // Validate payment schedule integrity before submit
        var scheduleValidator = LazyServiceProvider.LazyGetRequiredService<PaymentScheduleValidationService>();
        var scheduleQuery = await _paymentScheduleRepository.GetQueryableAsync();
        var scheduleEntries = scheduleQuery
            .Where(e => e.ParentType == "SalesInvoice" && e.ParentId == invoice.Id)
            .ToList();
        if (scheduleEntries.Count > 0)
        {
            var scheduleInputs = scheduleEntries.Select(e => new PaymentScheduleInput
            {
                DueDate = e.DueDate,
                InvoicePortion = e.InvoicePortion,
                PaymentAmount = e.PaymentAmount,
            }).ToList();
            var validation = scheduleValidator.Validate(scheduleInputs, invoice.GrandTotal, invoice.IssueDate);
            if (!validation.IsValid)
            {
                throw new BusinessException("MyERP:02004")
                    .WithData("errors", string.Join("; ", validation.Errors));
            }
        }

        // Inter-company rate validation (ERPNext PR #47780 / commit 3a2b863e7f)
        if (invoice.InterCompanyPurchaseInvoiceId.HasValue)
        {
            var interCompanyService = LazyServiceProvider
                .LazyGetRequiredService<MyERP.Core.DomainServices.InterCompanyTransactionService>();
            await interCompanyService.ValidateInterCompanyRatesAsync(
                invoice.CompanyId,
                linkedSalesInvoiceId: null,
                linkedPurchaseInvoiceId: invoice.InterCompanyPurchaseInvoiceId,
                invoice.Items.Select(i => (i.ItemId, i.UnitPrice, (string?)i.Description)),
                CurrentUser.Roles);
        }

        // Refuse more returned stock than the Putaway Rule of its warehouse has space for
        if (invoice.IsReturn && invoice.UpdateStock)
        {
            var returnMovements = await MyERP.Inventory.DomainServices.PutawayMovementBuilder.ForSalesReturnAsync(
                invoice.Items.Select(i => new MyERP.Inventory.DomainServices.SalesReturnRow(
                    i.ItemId, invoice.WarehouseId, i.Quantity, i.StockQty, i.ProductBundleId)),
                LazyServiceProvider.LazyGetRequiredService<ProductBundleDecompositionService>());
            await LazyServiceProvider.LazyGetRequiredService<MyERP.Inventory.DomainServices.PutawayService>()
                .ValidatePutawayCapacityAsync(invoice.CompanyId, returnMovements);
        }

        var timesheetBilling = LazyServiceProvider.LazyGetRequiredService<Projects.DomainServices.TimesheetBillingService>();
        await timesheetBilling.ValidateInvoiceAsync(invoice);

        invoice.Submit();

        // Credit Note: reduce original invoice outstanding (domain service)
        if (invoice.IsReturn && invoice.ReturnAgainstId.HasValue)
        {
            await _invoiceManager.ApplyCreditNoteAsync(invoice);
        }

        // Update Stock: create SLE entries for direct sales (without DN)
        // Per DO-NOT: opening invoices with update_stock=true are blocked (accounting-only)
        if (invoice.IsOpening && invoice.UpdateStock)
        {
            throw new Volo.Abp.BusinessException("MyERP:01006")
                .WithData("documentType", "Sales Invoice")
                .WithData("invoiceNumber", invoice.InvoiceNumber);
        }

        // Per ERPNext PR #60230 / commit 637fadfee9: disable update stock for sales invoice created from or linked to DN
        if (invoice.UpdateStock && invoice.Items.Any(i => i.DeliveryNoteItemId.HasValue))
        {
            invoice.UpdateStock = false;
        }

        if (invoice.UpdateStock && invoice.WarehouseId.HasValue)
        {
            var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Item, Guid>>();
            var bundleService = BundleDecompositionService;
            var allItemIds = invoice.Items.Select(i => i.ItemId).Distinct();
            var bundleItemIds = await bundleService.GetBundleItemIdsAsync(allItemIds, isReturn: invoice.IsReturn);

            if (invoice.IsReturn)
            {
                // RETURN SALES INVOICE (Credit Note) WITH UPDATE STOCK:
                // Stock comes BACK to warehouse (positive SLE, positive Bin)
                SalesInvoice? origSiForRates = invoice.ReturnAgainstId.HasValue
                    ? await _repository.FindAsync(invoice.ReturnAgainstId.Value)
                    : null;

                foreach (var item in invoice.Items)
                {
                    if (bundleItemIds.Contains(item.ItemId))
                    {
                        Guid? returnBundleVersionId = item.ProductBundleId;
                        Dictionary<Guid, decimal>? componentStockQtyPerUnit = null;

                        if (origSiForRates != null)
                        {
                            var origItem = origSiForRates.Items.FirstOrDefault(i =>
                                (item.SalesOrderItemId.HasValue && i.SalesOrderItemId == item.SalesOrderItemId.Value)
                                || i.ItemId == item.ItemId);
                            returnBundleVersionId ??= origItem?.ProductBundleId;

                            // Per ERPNext PR #65053 (commit 7edd914d84) & PR #65005 (commit ea7e451bcf):
                            // Fallback to original Sales Invoice's posted StockLedgerEntries so that component stock qty per unit
                            // matches the delivered quantities even if component conversion factors changed afterwards.
                            var sleRepo = LazyServiceProvider.LazyGetService<IRepository<Inventory.Entities.StockLedgerEntry, Guid>>();
                            if (sleRepo != null)
                            {
                                var sleQuery = await sleRepo.GetQueryableAsync();
                                var origSles = sleQuery
                                    .Where(s => s.VoucherType == "SalesInvoice" && s.VoucherId == origSiForRates.Id && !s.IsCancelled && s.QuantityChange < 0)
                                    .ToList();
                                var origQty = origItem?.Quantity ?? 1m;
                                if (origSles.Count > 0 && origQty > 0)
                                {
                                    componentStockQtyPerUnit = origSles
                                        .GroupBy(s => s.ItemId)
                                        .ToDictionary(g => g.Key, g => Math.Round(g.Sum(s => Math.Abs(s.QuantityChange)) / Math.Abs(origQty), 4));
                                }
                            }
                        }

                        var components = await bundleService.DecomposeAsync(
                            item.ItemId, Math.Abs(item.Quantity), item.UnitPrice,
                            warehouseId: invoice.WarehouseId.Value,
                            isReturn: true,
                            productBundleId: returnBundleVersionId,
                            componentStockQtyPerUnit: componentStockQtyPerUnit);

                        decimal bundleCostTotal = 0;
                        foreach (var comp in components)
                        {
                            var compEntity = await itemRepo.FindAsync(comp.ComponentItemId);
                            if (compEntity != null && !compEntity.MaintainStock)
                                continue;

                            var compWarehouseId = invoice.WarehouseId.Value;
                            var compReturnStockQty = Math.Abs(comp.Qty);

                            decimal compIncomingRate = 0m;
                            if (origSiForRates != null)
                            {
                                var sleRepo = LazyServiceProvider.LazyGetService<IRepository<Inventory.Entities.StockLedgerEntry, Guid>>();
                                if (sleRepo != null)
                                {
                                    var sleQuery = await sleRepo.GetQueryableAsync();
                                    var origCompSle = sleQuery
                                        .Where(s => s.VoucherType == "SalesInvoice" && s.VoucherId == origSiForRates.Id && s.ItemId == comp.ComponentItemId && !s.IsCancelled && s.QuantityChange < 0)
                                        .OrderByDescending(s => s.CreationTime)
                                        .FirstOrDefault();
                                    if (origCompSle != null)
                                    {
                                        compIncomingRate = origCompSle.IncomingRate > 0 ? origCompSle.IncomingRate : origCompSle.ValuationRate;
                                    }
                                }
                            }

                            if (compIncomingRate <= 0)
                            {
                                var balance = await _valuationService.GetCurrentBalanceAsync(comp.ComponentItemId, compWarehouseId);
                                compIncomingRate = balance.ValuationRate > 0
                                    ? balance.ValuationRate
                                    : (compEntity?.StandardBuyingPrice ?? 0m);
                            }

                            bundleCostTotal += compIncomingRate * compReturnStockQty;

                            await _valuationService.CreateLedgerEntryAsync(
                                invoice.CompanyId, comp.ComponentItemId, compWarehouseId,
                                invoice.IssueDate, compReturnStockQty, compIncomingRate,
                                voucherType: "SalesInvoice", voucherId: invoice.Id,
                                tenantId: invoice.TenantId);

                            await _binService.ApplyStockMovementAsync(
                                comp.ComponentItemId, compWarehouseId,
                                compReturnStockQty, compReturnStockQty * compIncomingRate, invoice.TenantId);
                        }

                        item.ValuationRate = Math.Abs(item.Quantity) > 0 ? bundleCostTotal / Math.Abs(item.Quantity) : 0;
                        continue;
                    }

                    var itemEntity = await itemRepo.FindAsync(item.ItemId);
                    if (itemEntity != null && !itemEntity.MaintainStock)
                        continue;

                    var returnStockQty = Math.Abs(item.StockQty);

                    // Per ERPNext PR #60614 (commit 86a28694b9 & 0f0c78053a):
                    // Linked return uses original invoice valuation rate.
                    // Standalone return uses current warehouse valuation rate (fallback to item valuation rate / standard buying price).
                    decimal incomingRate = 0m;
                    if (origSiForRates != null)
                    {
                        var origItem = origSiForRates.Items.FirstOrDefault(i => i.ItemId == item.ItemId);
                        if (origItem != null && origItem.ValuationRate > 0)
                        {
                            incomingRate = origItem.ValuationRate;
                        }
                    }

                    if (incomingRate <= 0)
                    {
                        var balance = await _valuationService.GetCurrentBalanceAsync(item.ItemId, invoice.WarehouseId.Value);
                        incomingRate = balance.ValuationRate > 0
                            ? balance.ValuationRate
                            : (itemEntity?.StandardBuyingPrice ?? 0m);
                    }

                    item.ValuationRate = incomingRate;

                    await _valuationService.CreateLedgerEntryAsync(
                        invoice.CompanyId, item.ItemId, invoice.WarehouseId.Value,
                        invoice.IssueDate, returnStockQty, incomingRate,
                        voucherType: "SalesInvoice", voucherId: invoice.Id,
                        tenantId: invoice.TenantId);

                    await _binService.ApplyStockMovementAsync(
                        item.ItemId, invoice.WarehouseId.Value,
                        returnStockQty, returnStockQty * incomingRate, invoice.TenantId);
                }
            }
            else
            {
                // NORMAL SALES INVOICE WITH UPDATE STOCK:
                // Batch expiry validation — block expired/disabled batches on stock-out
                // Per ERPNext PR #65127 (commits 260f861238, 5fd78f5a90, b3c2658f7f):
                // Invoices check batches only when UpdateStock is enabled and the invoice is NOT consolidated.
                if (invoice.IsBatchCheckNeeded)
                {
                    var batchRepo = LazyServiceProvider.LazyGetService<IRepository<Inventory.Entities.Batch, Guid>>();
                    if (batchRepo != null)
                    {
                        foreach (var item in invoice.Items)
                        {
                            if (item.BatchId.HasValue)
                            {
                                var batch = await batchRepo.FindAsync(item.BatchId.Value);
                                if (batch != null)
                                {
                                    Inventory.DomainServices.SerialBatchBundleValidationService.ValidateBatchUsable(
                                        batch.BatchNo, batch.ExpiryDate, batch.IsDisabled,
                                        invoice.IssueDate, "Sales Invoice", invoice.UpdateStock, invoice.IsConsolidated);
                                }
                            }
                        }
                    }
                }

                // Quality Inspection enforcement — block if items require QI but none submitted+accepted
                var stockItemIds = new List<Guid>();
                foreach (var item in invoice.Items)
                {
                    if (bundleItemIds.Contains(item.ItemId))
                    {
                        var components = await bundleService.DecomposeAsync(
                            item.ItemId, item.Quantity, item.UnitPrice,
                            warehouseId: invoice.WarehouseId.Value,
                            productBundleId: item.ProductBundleId);
                        foreach (var comp in components)
                        {
                            var compEntity = await itemRepo.FindAsync(comp.ComponentItemId);
                            if (compEntity != null && compEntity.MaintainStock)
                                stockItemIds.Add(comp.ComponentItemId);
                        }
                    }
                    else
                    {
                        var itemEntity = await itemRepo.FindAsync(item.ItemId);
                        if (itemEntity != null && itemEntity.MaintainStock)
                            stockItemIds.Add(item.ItemId);
                    }
                }
                if (stockItemIds.Any())
                {
                    var qiEnforcement = LazyServiceProvider.LazyGetRequiredService<Inventory.DomainServices.QualityInspectionEnforcementService>();
                    await qiEnforcement.ValidateForSalesInvoiceAsync(invoice.Id, stockItemIds.ToArray(), invoice.TenantId);
                }

                var autoReorder = LazyServiceProvider.LazyGetRequiredService<Inventory.DomainServices.AutoReorderService>();
                foreach (var item in invoice.Items)
                {
                    if (bundleItemIds.Contains(item.ItemId))
                    {
                        var bundleVersionId = item.ProductBundleId;
                        var components = await bundleService.DecomposeAsync(
                            item.ItemId, item.Quantity, item.UnitPrice,
                            warehouseId: invoice.WarehouseId.Value,
                            productBundleId: bundleVersionId);

                        decimal bundleCostTotal = 0;
                        foreach (var comp in components)
                        {
                            var compEntity = await itemRepo.FindAsync(comp.ComponentItemId);
                            if (compEntity != null && !compEntity.MaintainStock)
                                continue;

                            var compWarehouseId = invoice.WarehouseId.Value;
                            var compBalance = await _valuationService.GetCurrentBalanceAsync(comp.ComponentItemId, compWarehouseId);

                            var compSle = await _valuationService.CreateLedgerEntryAsync(
                                invoice.CompanyId, comp.ComponentItemId, compWarehouseId,
                                invoice.IssueDate, -comp.Qty, compBalance.ValuationRate,
                                voucherType: "SalesInvoice", voucherId: invoice.Id,
                                tenantId: invoice.TenantId);
                            bundleCostTotal -= compSle.StockValueDifference;

                            await _binService.ApplyStockMovementAsync(
                                comp.ComponentItemId, compWarehouseId,
                                -comp.Qty, compSle.StockValueDifference, invoice.TenantId);

                            // Trigger auto-reorder check after stock-out
                            await autoReorder.CheckSingleItemAsync(
                                comp.ComponentItemId, compWarehouseId, invoice.CompanyId, invoice.TenantId);
                        }

                        item.ValuationRate = item.Quantity > 0 ? bundleCostTotal / item.Quantity : 0;
                        continue;
                    }

                    // Skip non-stock items (service items don't create SLE)
                    var itemEntity = await itemRepo.FindAsync(item.ItemId);
                    if (itemEntity != null && !itemEntity.MaintainStock)
                        continue;

                    // Per ERPNext: stock movements always use valuation rate for value calculation
                    var balance = await _valuationService.GetCurrentBalanceAsync(item.ItemId, invoice.WarehouseId.Value);

                    // Use StockQty for SLE (respects UOM conversion)
                    var stockQty = item.StockQty;

                    var sle = await _valuationService.CreateLedgerEntryAsync(
                        invoice.CompanyId, item.ItemId, invoice.WarehouseId.Value,
                        invoice.IssueDate, -stockQty, balance.ValuationRate,
                        voucherType: "SalesInvoice", voucherId: invoice.Id,
                        tenantId: invoice.TenantId);
                    // What the ledger took off, for returns, cancel reversal and gross profit. Not the
                    // average before it: under FIFO the two differ.
                    item.ValuationRate = stockQty != 0m ? -sle.StockValueDifference / stockQty : 0m;

                    await _binService.ApplyStockMovementAsync(
                        item.ItemId, invoice.WarehouseId.Value,
                        -stockQty, sle.StockValueDifference, invoice.TenantId);

                    // Trigger auto-reorder check after stock-out
                    await autoReorder.CheckSingleItemAsync(
                        item.ItemId, invoice.WarehouseId.Value, invoice.CompanyId, invoice.TenantId);
                }

                // Low-stock alert for procurement staff, distinct from AutoReorderService above (which
                // auto-creates a Material Request) — batched once for all stock items, not per-item,
                // since every SI item shares the same document-level WarehouseId here. Reuses
                // stockItemIds (computed above for QI enforcement) to skip service items the same way
                // the stock-out loop itself does.
                if (stockItemIds.Any())
                {
                    var stockAlert = LazyServiceProvider.LazyGetRequiredService<Inventory.DomainServices.StockAlertNotificationService>();
                    await stockAlert.CheckMultipleAndNotifyAsync(
                        stockItemIds, invoice.WarehouseId.Value, invoice.CompanyId, invoice.TenantId);
                }

                // Consume Stock Reservation Entries for UpdateStock SI (direct sales without DN)
                // Per ERPNext: update_stock_reservation_entries on SI submit with update_stock=true
                var sreManager = LazyServiceProvider.LazyGetRequiredService<Inventory.DomainServices.StockReservationManager>();
                foreach (var item in invoice.Items)
                {
                    if (bundleItemIds.Contains(item.ItemId))
                    {
                        var components = await bundleService.DecomposeAsync(
                            item.ItemId, item.Quantity, item.UnitPrice,
                            warehouseId: invoice.WarehouseId.Value,
                            productBundleId: item.ProductBundleId);
                        foreach (var comp in components)
                        {
                            var compEntity = await itemRepo.FindAsync(comp.ComponentItemId);
                            if (compEntity == null || !compEntity.MaintainStock) continue;

                            await sreManager.ConsumeOnDeliveryAsync(
                                comp.ComponentItemId, invoice.WarehouseId.Value, comp.Qty);
                        }
                    }
                    else
                    {
                        var itemEntity = await itemRepo.FindAsync(item.ItemId);
                        if (itemEntity == null || !itemEntity.MaintainStock) continue;

                        await sreManager.ConsumeOnDeliveryAsync(
                            item.ItemId, invoice.WarehouseId.Value, item.StockQty);
                    }
                }
            }

            // DR Cost of Goods Sold / CR Stock, the other way round for a credit note. Posted here and
            // not in PostAsync because this is where the stock ledger moves, as on a Delivery Note.
            await _postingOrchestrator.PostCostOfSalesFromLedgerAsync(
                invoice, invoice.InvoiceNumber, invoice.ProjectId);
        }
        else if (!invoice.IsReturn)
        {
            // For non-update_stock invoices (e.g. invoiced from DN or direct SO billing),
            // ensure ValuationRate is populated for stock items so Gross Profit reports reflect accurate COGS.
            var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Item, Guid>>();
            var dnRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<DeliveryNote, Guid>>();
            var unratedDnItemIds = invoice.Items
                .Where(i => i.DeliveryNoteItemId.HasValue && i.ValuationRate <= 0)
                .Select(i => i.DeliveryNoteItemId!.Value)
                .ToHashSet();

            var dnRates = new Dictionary<Guid, decimal>();
            if (unratedDnItemIds.Any())
            {
                var dnQuery = await dnRepo.GetQueryableAsync();
                var dns = dnQuery.Where(d => d.Items.Any(di => unratedDnItemIds.Contains(di.Id))).ToList();
                foreach (var dnItem in dns.SelectMany(d => d.Items).Where(di => unratedDnItemIds.Contains(di.Id)))
                {
                    if (dnItem.ValuationRate > 0)
                    {
                        dnRates[dnItem.Id] = dnItem.ValuationRate;
                    }
                }
            }

            foreach (var item in invoice.Items)
            {
                if (item.ValuationRate > 0) continue;

                var itemEntity = await itemRepo.FindAsync(item.ItemId);
                if (itemEntity != null && !itemEntity.MaintainStock) continue;

                if (item.DeliveryNoteItemId.HasValue && dnRates.TryGetValue(item.DeliveryNoteItemId.Value, out var dnRate))
                {
                    item.ValuationRate = dnRate;
                }
                else if (invoice.WarehouseId.HasValue)
                {
                    var balance = await _valuationService.GetCurrentBalanceAsync(item.ItemId, invoice.WarehouseId.Value);
                    item.ValuationRate = balance.ValuationRate > 0
                        ? balance.ValuationRate
                        : (itemEntity?.StandardBuyingPrice ?? 0m);
                }
                else if (itemEntity?.StandardBuyingPrice.HasValue == true)
                {
                    item.ValuationRate = itemEntity.StandardBuyingPrice.Value;
                }
            }
        }

        // Over-billing validation + SO BilledQty update (domain service)
        if (!invoice.IsReturn)
        {
            var billingCompany = await _companyRepository.GetAsync(invoice.CompanyId);
            await _invoiceManager.ValidateOverBillingAsync(invoice, billingCompany.OverBillingAllowance);
            await _invoiceManager.ValidateLinkedDeliveryNotesAsync(invoice);
        }

        // Per ERPNext PR #56410 & PR #60569: update linked Sales Order BilledQty on both SI and Credit Note submit
        await _invoiceManager.UpdateLinkedOrderBillingAsync(invoice);

        // Per ERPNext PR #60569: update linked Sales Order DeliveredQty & ReturnedQty when UpdateStock=true
        await _invoiceManager.UpdateLinkedOrderStockDeliveryAsync(invoice);

        // DN BilledQty update: track which DN items have been billed
        // Per ERPNext: update_billed_amount_based_on_dn FIFO billing status
        await _invoiceManager.UpdateLinkedDeliveryNoteBillingAsync(invoice);

        // Per ERPNext PR #60607: recalculate settled return status for sibling DNs sharing SO rows
        await RecalculateSettledReturnsForInvoiceAsync(invoice);

        // Book depreciation up to the sale and mark the assets sold, or take them back for a return
        await invoiceAssets.ApplyOnSubmitAsync(invoice);

        await _repository.UpdateAsync(invoice, autoSave: true);

        // Mark time logs as billed (or release them on a full credit) and refresh project billing totals
        await timesheetBilling.ApplyInvoiceAsync(invoice);

        // Loyalty Points: redeem points if specified on invoice (deduct from customer balance)
        if (invoice.LoyaltyPointsRedeemed > 0 && invoice.LoyaltyProgramId.HasValue && !invoice.IsReturn && !invoice.IsConsolidated)
        {
            var loyaltyService = LazyServiceProvider.LazyGetRequiredService<LoyaltyPointService>();
            await loyaltyService.RedeemPointsAsync(
                invoice.LoyaltyProgramId.Value, invoice.CustomerId,
                invoice.LoyaltyPointsRedeemed, invoice.IssueDate,
                invoice.CompanyId,
                invoiceType: "SalesInvoice", invoiceId: invoice.Id, tenantId: invoice.TenantId);
        }

        // Loyalty Points: earn points on non-return, non-consolidated, non-intercompany invoices
        if (!invoice.IsReturn && !invoice.IsConsolidated)
        {
            var customer = await _customerRepository.GetAsync(invoice.CustomerId);
            if (!customer.RepresentsCompanyId.HasValue)
            {
                var loyaltyService = LazyServiceProvider.LazyGetRequiredService<LoyaltyPointService>();
                var (program, wasAutoMatched) = await loyaltyService.ResolveProgramForCustomerAsync(
                    customer, invoice.CompanyId, invoice.IssueDate);

                if (program != null)
                {
                    // Per ERPNext get_loyalty_programs / set_loyalty_program: permanently opt-in customer on single auto-match
                    if (wasAutoMatched && !customer.LoyaltyProgramId.HasValue)
                    {
                        customer.LoyaltyProgramId = program.Id;
                    }

                    var returnedAmount = await GetSubmittedReturnBaseAmountAsync(invoice.Id);
                    var eligibleAmount = CalculateLoyaltyEligibleBaseAmount(
                        invoice.GrandTotal,
                        invoice.LoyaltyRedemptionAmount,
                        invoice.ExchangeRate,
                        returnedAmount);
                    var totalSpent = await loyaltyService.GetTotalSpentAsync(customer.Id, program.Id);

                    var earnedEntry = await loyaltyService.EarnPointsAsync(
                        program.Id, customer.Id, invoice.CompanyId,
                        eligibleAmount, totalSpent, invoice.IssueDate,
                        invoiceType: "SalesInvoice", invoiceId: invoice.Id, tenantId: invoice.TenantId);

                    if (earnedEntry != null)
                    {
                        invoice.LoyaltyProgramId ??= program.Id;
                        invoice.LoyaltyPointsEarned = earnedEntry.Points;
                        await _repository.UpdateAsync(invoice, autoSave: true);

                        customer.LoyaltyProgramTier = earnedEntry.TierName;
                        await _customerRepository.UpdateAsync(customer, autoSave: true);
                    }
                    else if (wasAutoMatched && customer.LoyaltyProgramId == program.Id)
                    {
                        await _customerRepository.UpdateAsync(customer, autoSave: true);
                    }
                }
            }

            // Inter-Company: create corresponding PI in target company if customer represents another company
            // and this SI was not itself created from a counterpart PI.
            if (customer.RepresentsCompanyId.HasValue
                && customer.RepresentsCompanyId.Value != invoice.CompanyId
                && !invoice.InterCompanyPurchaseInvoiceId.HasValue)
            {
                var interCompanyService = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.InterCompanyTransactionService>();
                await interCompanyService.CreatePurchaseInvoiceFromSalesInvoiceAsync(
                    invoice.Id, customer.RepresentsCompanyId.Value, invoice.TenantId);
            }
        }
        else if (invoice.IsReturn && invoice.ReturnAgainstId.HasValue && !invoice.IsConsolidated)
        {
            // Per ERPNext sales_invoice.py: on return submit, recompute original invoice's earned loyalty points
            // net of all active returns (blocks if original earned points were already redeemed).
            await RecomputeOriginalInvoiceLoyaltyAsync(invoice.ReturnAgainstId.Value);
        }

        // Auto-insert Item Prices from transaction rates
        // Per ERPNext: auto_insert_price_list_rate_if_missing creates date-segmented price history
        try
        {
            var priceAutoInsert = LazyServiceProvider.LazyGetRequiredService<Inventory.DomainServices.ItemPriceAutoInsertService>();
            var defaultPriceListRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.PriceList, Guid>>();
            var defaultPriceList = (await defaultPriceListRepo.GetQueryableAsync())
                .FirstOrDefault(p => p.IsSelling && p.IsDefault);
            if (defaultPriceList != null)
            {
                await priceAutoInsert.AutoInsertFromTransactionAsync(new Inventory.DomainServices.AutoInsertPriceContext
                {
                    IsEnabled = true,
                    PriceListId = defaultPriceList.Id,
                    PartyId = invoice.CustomerId,
                    IsSelling = true,
                    TransactionDate = invoice.IssueDate,
                    CurrencyCode = invoice.CurrencyCode,
                    TenantId = invoice.TenantId,
                    Items = invoice.Items.Select(i => new Inventory.DomainServices.AutoInsertPriceItem
                    {
                        ItemId = i.ItemId, Rate = i.UnitPrice, Uom = i.Uom
                    }).ToArray(),
                });
            }
        }
        catch (Exception ex) { Logger.LogWarning(ex, "Item price auto-insert failed for SI {Id}", invoice.Id); }

        // Audit trail
        await _activityLog.LogSubmittedAsync("SalesInvoice", invoice.Id, invoice.CompanyId,
            invoice.InvoiceNumber, invoice.TenantId);

        return ObjectMapper.Map<SalesInvoice, SalesInvoiceDto>(invoice);
    }

    [Authorize(MyERPPermissions.SalesInvoices.Submit)]
    public async Task<BulkOperationResultDto> BulkSubmitAsync(List<Guid> ids)
    {
        var results = new BulkOperationResultDto();
        foreach (var id in ids)
        {
            try
            {
                await SubmitAsync(id);
                results.Succeeded++;
            }
            catch (Exception ex)
            {
                results.Failed++;
                results.Errors.Add(new BulkOperationError { Id = id, Message = ex.Message });
            }
        }
        return results;
    }

    [Authorize(MyERPPermissions.SalesInvoices.Submit)]
    public async Task<BulkOperationResultDto> BulkPostAsync(List<Guid> ids)
    {
        var results = new BulkOperationResultDto();
        foreach (var id in ids)
        {
            try
            {
                await PostAsync(id);
                results.Succeeded++;
            }
            catch (Exception ex)
            {
                results.Failed++;
                results.Errors.Add(new BulkOperationError { Id = id, Message = ex.Message });
            }
        }
        return results;
    }

    [Authorize(MyERPPermissions.SalesInvoices.Submit)]
    public async Task<SalesInvoiceDto> PostAsync(Guid id)
    {
        var invoice = await _repository.GetAsync(id);
        invoice.Post();

        var glService = LazyServiceProvider.LazyGetRequiredService<Accounting.DomainServices.GlRepostService>();
        await glService.RebuildSalesInvoiceGlAsync(invoice);

        await _repository.UpdateAsync(invoice, autoSave: true);

        // Audit trail
        await _activityLog.LogPostedAsync("SalesInvoice", invoice.Id, invoice.CompanyId,
            invoice.InvoiceNumber, invoice.TenantId);

        return ObjectMapper.Map<SalesInvoice, SalesInvoiceDto>(invoice);
    }

    [Authorize(MyERPPermissions.SalesInvoices.Cancel)]
    public async Task<SalesInvoiceDto> CancelAsync(Guid id)
    {
        var invoice = await _repository.GetAsync(id);

        // Guard: cannot cancel invoices with payments applied (e-Invoice-only documents are settled without one)
        if (invoice.AmountPaid > 0 && !invoice.IsEInvoiceOnly)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CannotCancelWithPayments)
                .WithData("documentType", "Sales Invoice")
                .WithData("amountPaid", invoice.AmountPaid);
        }

        // Guard: cannot cancel while LHDN holds the e-Invoice (Valid, or Pending and about to be) — doing so
        // would leave MyERP showing the document cancelled while LHDN still has a legally valid,
        // unresolved e-Invoice. The user must cancel the LHDN submission first (via the
        // e-Invoice module, which enforces the 72-hour window and calls LHDN's cancel API),
        // which flips EInvoiceStatus to Cancelled before this cancel is allowed to proceed.
        if (invoice.EInvoiceStatus is EInvoiceStatus.Valid or EInvoiceStatus.Pending)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CannotCancelInvoiceWithValidEInvoice)
                .WithData("invoiceNumber", invoice.InvoiceNumber);
        }

        // Guard: cannot cancel a child invoice that is merged into an active consolidated LHDN invoice.
        // Cancel the consolidated invoice first so child totals and LHDN records stay consistent.
        if (invoice.ConsolidatedSalesInvoiceId.HasValue)
        {
            var consolidatedParent = await _repository.FindAsync(invoice.ConsolidatedSalesInvoiceId.Value);
            if (consolidatedParent != null && consolidatedParent.Status != Core.DocumentStatus.Cancelled)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Cannot cancel invoice {invoice.InvoiceNumber} while it is merged into active consolidated invoice {consolidatedParent.InvoiceNumber}. Cancel the consolidated invoice first.");
            }
        }

        // Guard: cannot cancel a Sales Invoice while pledged in a submitted Invoice Discounting.
        // Settled counts too: its unpaid balance sits in AR Unpaid, not in the account this cancel would reverse.
        if (invoice.IsDiscounted)
        {
            var discRepo = LazyServiceProvider.LazyGetService<IRepository<Accounting.Entities.InvoiceDiscounting, Guid>>();
            if (discRepo != null)
            {
                var discQuery = await discRepo.WithDetailsAsync(d => d.Invoices);
                var hasActiveDiscounting = discQuery.Any(d =>
                    d.Status != Accounting.InvoiceDiscountingStatus.Draft && d.Status != Accounting.InvoiceDiscountingStatus.Cancelled
                    && d.Invoices.Any(i => i.SalesInvoiceId == invoice.Id));
                if (hasActiveDiscounting)
                {
                    throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Cannot cancel Sales Invoice {invoice.InvoiceNumber} while it is pledged in an Invoice Discounting. Cancel the Invoice Discounting first (if it is settled, cancel its settlement Journal Entry before that).");
                }
            }
        }

        // Loyalty cancel guard: can't cancel if earned points have been redeemed
        var customer = await _customerRepository.GetAsync(invoice.CustomerId);
        if (invoice.IsReturn && invoice.ReturnAgainstId.HasValue && customer.RepresentsCompanyId.HasValue)
        {
            var interCompanyService = LazyServiceProvider
                .LazyGetService<Core.DomainServices.InterCompanyTransactionService>();
            if (interCompanyService != null)
            {
                var companyForAllowance = await _companyRepository.FindAsync(invoice.CompanyId);
                await interCompanyService.ValidateInternalSalesInvoiceQtyAsync(
                    invoice,
                    companyForAllowance?.OverDeliveryReceiptAllowance ?? 0m,
                    excludeSalesInvoiceId: invoice.Id);
            }
        }
        var loyaltyProgramIdForCancel = invoice.LoyaltyProgramId ?? customer.LoyaltyProgramId;
        if (loyaltyProgramIdForCancel.HasValue)
        {
            var loyaltyService = LazyServiceProvider.LazyGetRequiredService<LoyaltyPointService>();
            if (await loyaltyService.HasPointsBeenRedeemedAsync(invoice.Id, "SalesInvoice"))
            {
                throw new Volo.Abp.BusinessException("MyERP:03014")
                    .WithData("invoiceNumber", invoice.InvoiceNumber);
            }
        }

        // ERPNext before_cancel validate_deferred_revenue_return_cancellation: a credit note that
        // reversed deferred revenue cannot be cancelled once the original has recognition booked.
        var deferredAccounting = LazyServiceProvider.LazyGetRequiredService<Accounting.DomainServices.DeferredAccountingService>();
        await deferredAccounting.ValidateReturnCancellationAsync(invoice);

        var invoiceAssets = LazyServiceProvider.LazyGetRequiredService<SalesInvoiceAssetService>();
        await invoiceAssets.ValidateForCancelAsync(invoice);

        // Validate posting period & stock frozen/repost guards before cancelling and reversing GL/SLE
        // (mirrors ERPNext on_cancel: make_gl_entries_on_cancel + update_stock_ledger after before_cancel guards)
        await ValidateCancelPostingPeriodAsync(invoice);

        if (invoice.UpdateStock)
        {
            var companyForFreeze = await _companyRepository.FindAsync(invoice.CompanyId);
            if (companyForFreeze != null)
            {
                var effectiveFrozenDate = companyForFreeze.StockFrozenUpto
                    ?? (companyForFreeze.StockFrozenUptoDays > 0
                        ? MalaysiaTime.Today.AddDays(-companyForFreeze.StockFrozenUptoDays)
                        : (DateTime?)null);
                if (effectiveFrozenDate.HasValue && invoice.IssueDate.Date <= effectiveFrozenDate.Value.Date)
                {
                    var roles = GetCurrentUserRolesOrNull();
                    var bypassFrozen = !string.IsNullOrWhiteSpace(companyForFreeze.StockAuthRole)
                        && roles != null
                        && roles.Contains(companyForFreeze.StockAuthRole, StringComparer.OrdinalIgnoreCase);
                    if (!bypassFrozen)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.StockFrozenPeriod)
                            .WithData("frozenUpto", effectiveFrozenDate.Value.ToString("yyyy-MM-dd"))
                            .WithData("postingDate", invoice.IssueDate.ToString("yyyy-MM-dd"));
                    }
                }
            }

            var repostGuard = LazyServiceProvider.LazyGetService<Inventory.DomainServices.StockRepostGuardService>();
            if (repostGuard != null)
            {
                await repostGuard.ValidateCanCancelVoucherAsync("SalesInvoice", invoice.Id);
            }
        }

        invoice.Cancel();

        if (invoice.IsEInvoiceOnly)
        {
            var consolidationService = LazyServiceProvider.LazyGetRequiredService<EInvoice.Services.EInvoiceConsolidationService>();
            await consolidationService.ReleaseOriginalsAsync(invoice);
        }

        // Remove earned and redeemed loyalty point entries for this invoice (ERPNext delete_loyalty_point_entry)
        // and recalculate customer tier (supports tier demotion).
        if (loyaltyProgramIdForCancel.HasValue || invoice.LoyaltyPointsRedeemed > 0 || invoice.LoyaltyPointsEarned > 0)
        {
            var loyaltyService = LazyServiceProvider.LazyGetRequiredService<LoyaltyPointService>();
            await loyaltyService.DeleteEntriesForInvoiceAsync(invoice.Id, "SalesInvoice", invoice.InvoiceNumber);
            invoice.LoyaltyPointsEarned = 0;

            if (loyaltyProgramIdForCancel.HasValue)
            {
                customer.LoyaltyProgramTier = await loyaltyService.RecalculateCustomerTierAsync(
                    customer.Id, loyaltyProgramIdForCancel.Value);
                await _customerRepository.UpdateAsync(customer, autoSave: true);
            }
        }

        // Per ERPNext sales_invoice.py: on return cancel, restore original invoice's earned loyalty points
        if (invoice.IsReturn && invoice.ReturnAgainstId.HasValue && !invoice.IsConsolidated)
        {
            await RecomputeOriginalInvoiceLoyaltyAsync(invoice.ReturnAgainstId.Value, excludeReturnInvoiceId: invoice.Id);
        }

        // Reverse credit note reduction on original invoice outstanding
        if (invoice.IsReturn && invoice.ReturnAgainstId.HasValue)
        {
            await _invoiceManager.ReverseCreditNoteAsync(invoice);
        }

        if (!string.IsNullOrWhiteSpace(invoice.CouponCode) && await CountsCouponUseAsync(
            invoice.CompanyId, invoice.CustomerId, invoice.CouponCode, invoice.IsReturn, invoice.IsConsolidated, invoice.Items.Select(i => i.SalesOrderItemId)))
        {
            var couponServiceCancel = LazyServiceProvider.LazyGetRequiredService<CouponCodeAppService>();
            await couponServiceCancel.ReverseUsageAsync(invoice.CouponCode);
        }

        // Auto-cancel linked system-generated Credit Note Journal Entries (gotcha #3909)
        var jeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Accounting.Entities.JournalEntry, Guid>>();
        var linkedJes = await jeRepo.GetListAsync(j =>
            j.ReferenceType == "SalesInvoice"
            && j.ReferenceId == invoice.Id
            && j.VoucherType == Accounting.JournalEntryVoucherType.CreditNote
            && j.Status == Core.DocumentStatus.Posted);

        foreach (var je in linkedJes)
        {
            await _postingOrchestrator.ReversePleForDocumentAsync("JournalEntry", je.Id);
            await _postingOrchestrator.ReverseGlForJournalEntryAsync(je.Id);
            je.Cancel();
            await jeRepo.UpdateAsync(je, autoSave: true);
        }

        // Reverse PLE entries + reverse the posted GL Journal Entry. E-Invoice-only documents normally have none,
        // but one posted before they were barred from the ledger still needs its entries reversed.
        await _postingOrchestrator.ReversePleForDocumentAsync("SalesInvoice", invoice.Id);
        await _postingOrchestrator.ReverseGlForDocumentAsync("SalesInvoice", invoice.Id);
        await _postingOrchestrator.ReverseExchangeGainLossJournalEntriesAsync("SalesInvoice", invoice.Id);
        // Recognition already booked for this invoice's deferred rows goes with it (in ERPNext those
        // are GL entries of the invoice itself and are cancelled by the same reversal).
        await deferredAccounting.ReverseRecognitionAsync(
            Accounting.DomainServices.DeferredAccountingService.RevenueReferenceType, invoice.Id);

        // Reverse stock if UpdateStock was used (in stock UOM)
        if (invoice.UpdateStock && invoice.WarehouseId.HasValue)
        {
            var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Item, Guid>>();
            var bundleService = BundleDecompositionService;
            var bundleItemIds = await bundleService.GetBundleItemIdsAsync(invoice.Items.Select(i => i.ItemId).ToList(), isReturn: invoice.IsReturn);
            // Goods go back at what this invoice moved them for, not at today's average.
            var movedRates = (await LazyServiceProvider
                    .LazyGetRequiredService<IRepository<Inventory.Entities.StockLedgerEntry, Guid>>()
                    .GetListAsync(s => s.VoucherType == "SalesInvoice" && s.VoucherId == invoice.Id && !s.IsCancelled))
                .GroupBy(s => s.ItemId)
                .Where(g => g.Sum(s => s.QuantityChange) != 0m)
                .ToDictionary(g => g.Key, g => g.Sum(s => s.StockValueDifference) / g.Sum(s => s.QuantityChange));

            foreach (var item in invoice.Items)
            {
                if (bundleItemIds.Contains(item.ItemId))
                {
                    var components = await bundleService.DecomposeAsync(
                        item.ItemId, item.Quantity, item.UnitPrice,
                        warehouseId: invoice.WarehouseId.Value,
                        isReturn: invoice.IsReturn,
                        productBundleId: item.ProductBundleId);

                    foreach (var comp in components)
                    {
                        var compEntity = await itemRepo.FindAsync(comp.ComponentItemId);
                        if (compEntity != null && !compEntity.MaintainStock)
                            continue;

                        var compWarehouseId = invoice.WarehouseId.Value;
                        var compValuationRate = movedRates.TryGetValue(comp.ComponentItemId, out var compRate)
                            ? compRate
                            : (await _valuationService.GetCurrentBalanceAsync(comp.ComponentItemId, compWarehouseId)).ValuationRate;
                        var compQtyChange = invoice.IsReturn ? -Math.Abs(comp.Qty) : Math.Abs(comp.Qty);

                        var compReversalSle = await _valuationService.CreateLedgerEntryAsync(
                            invoice.CompanyId, comp.ComponentItemId, compWarehouseId,
                            invoice.IssueDate, compQtyChange, compValuationRate,
                            voucherType: "SalesInvoice", voucherId: invoice.Id,
                            tenantId: invoice.TenantId);

                        await _binService.ApplyStockMovementAsync(
                            comp.ComponentItemId, compWarehouseId,
                            compQtyChange, compReversalSle.StockValueDifference, invoice.TenantId);

                        if (!invoice.IsReturn)
                        {
                            var sreManager = LazyServiceProvider
                                .LazyGetRequiredService<Inventory.DomainServices.StockReservationManager>();
                            await sreManager.RestoreOnCancelDeliveryAsync(
                                comp.ComponentItemId, compWarehouseId, Math.Abs(comp.Qty));
                        }
                    }
                    continue;
                }

                var itemEntity = await itemRepo.FindAsync(item.ItemId);
                if (itemEntity != null && !itemEntity.MaintainStock)
                    continue;

                var stockQty = Math.Abs(item.StockQty);
                // Fall back to the rate kept on the row, then to the current balance (legacy data)
                var ratePerStockUnit = movedRates.TryGetValue(item.ItemId, out var movedRate) ? movedRate
                    : item.ValuationRate > 0 ? item.ValuationRate
                    : (await _valuationService.GetCurrentBalanceAsync(item.ItemId, invoice.WarehouseId.Value)).ValuationRate;

                var qtyChange = invoice.IsReturn ? -stockQty : stockQty;

                var reversalSle = await _valuationService.CreateLedgerEntryAsync(
                    invoice.CompanyId, item.ItemId, invoice.WarehouseId.Value,
                    invoice.IssueDate, qtyChange, ratePerStockUnit,
                    voucherType: "SalesInvoice", voucherId: invoice.Id,
                    tenantId: invoice.TenantId);

                await _binService.ApplyStockMovementAsync(
                    item.ItemId, invoice.WarehouseId.Value,
                    qtyChange, reversalSle.StockValueDifference, invoice.TenantId);

                if (!invoice.IsReturn)
                {
                    // Restore StockReservationEntry DeliveredQty (per ERPNext PR #58613 / commit 7ecfa6b356)
                    var sreManager = LazyServiceProvider
                        .LazyGetRequiredService<Inventory.DomainServices.StockReservationManager>();
                    await sreManager.RestoreOnCancelDeliveryAsync(
                        item.ItemId, invoice.WarehouseId.Value, stockQty);
                }
            }

            // The entry was reversed above; this books whatever the stock ledger did not give back.
            await _postingOrchestrator.PostCostOfSalesFromLedgerAsync(
                invoice, invoice.InvoiceNumber, invoice.ProjectId);
        }

        // Reverse linked Sales Order BilledQty (domain service)
        await _invoiceManager.UpdateLinkedOrderBillingAsync(invoice, reverse: true);

        // Reverse linked Sales Order DeliveredQty & ReturnedQty when UpdateStock=true (PR #60569)
        await _invoiceManager.UpdateLinkedOrderStockDeliveryAsync(invoice, reverse: true);

        // Reverse DN BilledQty (domain service)
        await _invoiceManager.UpdateLinkedDeliveryNoteBillingAsync(invoice, reverse: true);

        // Per ERPNext PR #60607: recalculate settled return status for sibling DNs sharing SO rows
        await RecalculateSettledReturnsForInvoiceAsync(invoice);

        // Give sold assets back, or sell them again when a return is cancelled
        await invoiceAssets.ApplyOnCancelAsync(invoice);

        await _repository.UpdateAsync(invoice, autoSave: true);

        // Release billed time logs (gotcha #2247) and refresh project billing totals
        await LazyServiceProvider.LazyGetRequiredService<Projects.DomainServices.TimesheetBillingService>()
            .ApplyInvoiceAsync(invoice);

        // Audit trail
        await _activityLog.LogCancelledAsync("SalesInvoice", invoice.Id, invoice.CompanyId,
            invoice.InvoiceNumber, "Posted", invoice.TenantId);

        // Inter-company cancellation cascade & unlink (ERPNext PR #71902):
        // cancelling this SI also cancels an unpaid Submitted/Posted linked PI (reversing PLE, GL, FX JEs,
        // and stock if UpdateStock) and clears stale back-references on already-cancelled counterparts.
        if (invoice.InterCompanyPurchaseInvoiceId.HasValue)
        {
            var piRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.PurchaseInvoice, Guid>>();
            var linkedPi = await piRepo.FindAsync(invoice.InterCompanyPurchaseInvoiceId.Value);
            if (linkedPi != null)
            {
                var unlinkPlan = Core.DomainServices.InterCompanyTransactionService.ResolveInterCompanyUnlinkOnCancel(
                    invoice.Id,
                    invoice.InterCompanyPurchaseInvoiceId,
                    linkedPi.InterCompanyInvoiceId,
                    hasCancelledCounterpartPointingToThis: linkedPi.Status == Core.DocumentStatus.Cancelled
                        && linkedPi.InterCompanyInvoiceId == invoice.Id);

                if (linkedPi.Status is Core.DocumentStatus.Submitted or Core.DocumentStatus.Posted && linkedPi.AmountPaid <= 0)
                {
                    var prevStatus = linkedPi.Status;
                    linkedPi.Cancel();
                    if (prevStatus == Core.DocumentStatus.Posted)
                    {
                        await _postingOrchestrator.ReversePleForDocumentAsync("PurchaseInvoice", linkedPi.Id);
                        await _postingOrchestrator.ReverseGlForDocumentAsync("PurchaseInvoice", linkedPi.Id);
                        await _postingOrchestrator.ReverseExchangeGainLossJournalEntriesAsync("PurchaseInvoice", linkedPi.Id);
                        await deferredAccounting.ReverseRecognitionAsync(
                            Accounting.DomainServices.DeferredAccountingService.ExpenseReferenceType, linkedPi.Id);
                    }
                    if (linkedPi.UpdateStock)
                    {
                        var sleRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.StockLedgerEntry, Guid>>();
                        var linkedSles = await sleRepo.GetListAsync(s => s.VoucherType == "PurchaseInvoice" && s.VoucherId == linkedPi.Id && !s.IsCancelled);
                        foreach (var sle in linkedSles)
                        {
                            var revRate = sle.QuantityChange != 0m ? Math.Abs(sle.StockValueDifference / sle.QuantityChange) : sle.ValuationRate;
                            var revSle = await _valuationService.CreateLedgerEntryAsync(
                                linkedPi.CompanyId, sle.ItemId, sle.WarehouseId, linkedPi.IssueDate,
                                -sle.QuantityChange, revRate, voucherType: "PurchaseInvoice", voucherId: linkedPi.Id, tenantId: linkedPi.TenantId);
                            await _binService.ApplyStockMovementAsync(
                                sle.ItemId, sle.WarehouseId, -sle.QuantityChange, revSle.StockValueDifference, linkedPi.TenantId);
                        }
                    }
                    await piRepo.UpdateAsync(linkedPi, autoSave: true);
                    await _activityLog.LogCancelledAsync("PurchaseInvoice", linkedPi.Id, linkedPi.CompanyId,
                        linkedPi.InvoiceNumber, prevStatus.ToString(), linkedPi.TenantId);
                }
                else if (unlinkPlan.ClearReferenceOnCancelledCounterparts)
                {
                    linkedPi.InterCompanyInvoiceId = null;
                    await piRepo.UpdateAsync(linkedPi, autoSave: true);
                }
            }
        }

        return ObjectMapper.Map<SalesInvoice, SalesInvoiceDto>(invoice);
    }

    private async Task RecalculateSettledReturnsForInvoiceAsync(SalesInvoice invoice)
    {
        if (invoice.UpdateStock)
        {
            return;
        }

        var billingStatusService = LazyServiceProvider?.LazyGetService<DeliveryNoteBillingStatusService>();
        if (billingStatusService == null)
        {
            return;
        }

        var soItemIds = invoice.Items
            .Where(i => i.SalesOrderItemId.HasValue)
            .Select(i => i.SalesOrderItemId!.Value)
            .Distinct()
            .ToList();
        if (soItemIds.Count > 0)
        {
            await billingStatusService.RecalculateSettledReturnsForSalesOrderItemsAsync(soItemIds);
        }
    }

    /// <summary>
    /// Write off the outstanding amount on a posted invoice (bad debt).
    /// Sets AmountPaid = GrandTotal (clears outstanding) and creates reversal PLE.
    /// </summary>
    [Authorize(MyERPPermissions.SalesInvoices.Submit)]
    public async Task<SalesInvoiceDto> WriteOffAsync(Guid id)
    {
        var invoice = await _repository.GetAsync(id);

        if (invoice.Status != Core.DocumentStatus.Posted)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        if (invoice.OutstandingAmount <= 0)
            throw new Volo.Abp.BusinessException("MyERP:02010")
                .WithData("invoiceNumber", invoice.InvoiceNumber);

        // Write off remaining outstanding (record in WriteOffAmount rather than inflating AmountPaid)
        var writeOffAmount = invoice.OutstandingAmount;

        // Write-off Journal Entry (DR Write-Off Account, CR Receivable). A missing account or
        // fiscal year must fail loudly: skipping the entry would clear the PLE while the
        // receivable ledger keeps the balance.
        var company = await _companyRepository.GetAsync(invoice.CompanyId);
        var writeOffAccountId = invoice.WriteOffAccountId ?? company.DefaultExpenseAccountId;
        if (!writeOffAccountId.HasValue)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Please enter a Write Off Account (or set a default expense account on the Company).");

        var fyRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Accounting.Entities.FiscalYear, Guid>>();
        var fyQuery = await fyRepo.GetQueryableAsync();
        var today = MalaysiaTime.Now;
        var todayDate = today.Date;
        var fy = fyQuery
            .Where(f => f.CompanyId == invoice.CompanyId && !f.IsClosed)
            .ToList()
            .FirstOrDefault(f => f.StartDate.Date <= todayDate && f.EndDate.Date >= todayDate);
        if (fy == null)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "No open fiscal year covers today's date; cannot post the write-off.");

        invoice.ValidateWriteOffAmount(invoice.WriteOffAmount + writeOffAmount);

        var je = new Accounting.Entities.JournalEntry(
            GuidGenerator.Create(), invoice.CompanyId, fy.Id, today, invoice.TenantId)
        {
            ReferenceType = "SalesInvoice",
            ReferenceId = invoice.Id,
            Narration = $"Write-off: {invoice.InvoiceNumber}",
        };
        var numGen = LazyServiceProvider?.LazyGetService<Core.DomainServices.IDocumentNumberGenerator>();
        if (numGen != null)
        {
            try
            {
                je.EntryNumber = await numGen.GenerateAsync("JournalEntry", invoice.CompanyId, today);
            }
            catch (Volo.Abp.BusinessException ex) when (ex.Code == MyERPDomainErrorCodes.DocumentSeriesNotConfigured)
            {
                try
                {
                    je.EntryNumber = await numGen.GenerateAsync("JE", invoice.CompanyId, today);
                }
                catch (Volo.Abp.BusinessException innerEx) when (innerEx.Code == MyERPDomainErrorCodes.DocumentSeriesNotConfigured)
                {
                    je.EntryNumber = $"JE-WO-{today:yyyyMMdd}-{GuidGenerator.Create().ToShortCode()}";
                }
            }
        }
        je.AddLine(writeOffAccountId.Value, writeOffAmount, true, $"Write-off: {invoice.InvoiceNumber}");
        je.AddLineWithParty(invoice.DebitToAccountId, writeOffAmount, false,
            invoice.CustomerId, "Customer", null, $"Write-off: {invoice.InvoiceNumber}");
        je.Validate();
        je.Post();

        var jeRepo = LazyServiceProvider!.LazyGetRequiredService<IRepository<Accounting.Entities.JournalEntry, Guid>>();
        await jeRepo.InsertAsync(je);

        invoice.SetWriteOff(invoice.WriteOffAmount + writeOffAmount, writeOffAccountId, invoice.WriteOffCostCenterId);

        // Reverse PLE outstanding (creates write-off PLE entry)
        await _postingOrchestrator.ReversePleForDocumentAsync("SalesInvoice", invoice.Id);

        await _repository.UpdateAsync(invoice, autoSave: true);
        return ObjectMapper.Map<SalesInvoice, SalesInvoiceDto>(invoice);
    }

    /// <summary>
    /// Amend a cancelled Sales Invoice — creates a new draft copy with amendment link.
    /// Per DO-NOT: only Cancelled documents can be amended.
    /// </summary>
    [Authorize(MyERPPermissions.SalesInvoices.Create)]
    public async Task<SalesInvoiceDto> AmendAsync(Guid id)
    {
        var original = await _repository.GetAsync(id);
        var amendService = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.DocumentAmendmentService>();

        amendService.ValidateCanAmend(original.Status);
        var newNumber = amendService.GenerateAmendedNumber(original.InvoiceNumber, original.AmendmentIndex + 1);

        var amended = new Sales.Entities.SalesInvoice(
            GuidGenerator.Create(),
            original.CompanyId,
            original.CustomerId,
            newNumber,
            MalaysiaTime.Today,
            original.TenantId);

        amended.AmendedFromId = original.Id;
        amended.AmendmentIndex = original.AmendmentIndex + 1;
        amended.BranchId = original.BranchId;
        amended.DebitToAccountId = original.DebitToAccountId;
        amended.CurrencyCode = original.CurrencyCode;
        amended.ExchangeRate = original.ExchangeRate;
        amended.PriceListId = original.PriceListId;
        amended.CostCenterId = original.CostCenterId;
        amended.ProjectId = original.ProjectId;
        amended.BillingAddressId = original.BillingAddressId;
        amended.ShippingAddressId = original.ShippingAddressId;
        amended.ContactPersonId = original.ContactPersonId;
        amended.ShippingContactPersonId = original.ShippingContactPersonId;
        amended.CustomerPoNumber = original.CustomerPoNumber;
        amended.PaymentTermsTemplateId = original.PaymentTermsTemplateId;
        amended.TermsAndConditionsId = original.TermsAndConditionsId;
        amended.Terms = original.Terms;
        amended.Notes = original.Notes;
        amended.UpdateStock = original.UpdateStock;
        amended.WarehouseId = original.WarehouseId;
        amended.IsReturn = original.IsReturn;
        amended.IsDebitNote = original.IsDebitNote;
        amended.IsReturnRefund = original.IsReturnRefund;
        amended.ReturnAgainstId = original.ReturnAgainstId;
        amended.DeliveryNoteId = original.DeliveryNoteId;
        amended.UpdateBilledAmountInSalesOrder = original.UpdateBilledAmountInSalesOrder;
        amended.IsSubmitToLhdn = original.IsSubmitToLhdn;
        amended.BuyerTin = original.BuyerTin;
        amended.SupplierTin = original.SupplierTin;
        amended.EInvoiceDocType = original.EInvoiceDocType;
        amended.OriginalInvoiceNumber = original.OriginalInvoiceNumber;
        amended.OriginalInvoiceUuid = original.OriginalInvoiceUuid;
        amended.AdditionalDiscountPercentage = original.AdditionalDiscountPercentage;
        amended.DiscountAmount = original.DiscountAmount;
        amended.ApplyDiscountOn = original.ApplyDiscountOn;
        amended.SalesPartnerId = original.SalesPartnerId;
        amended.CommissionRate = original.CommissionRate;

        foreach (var item in original.Items)
        {
            amended.AddItem(item.ItemId, item.Description, item.Quantity, item.UnitPrice, item.TaxAmount, item.Uom);
            var added = amended.Items[^1];
            added.StockUom = item.StockUom;
            added.ConversionFactor = item.ConversionFactor;
            added.SalesOrderItemId = item.SalesOrderItemId;
            added.DeliveryNoteItemId = item.DeliveryNoteItemId;
            added.PurchaseInvoiceItemId = item.PurchaseInvoiceItemId;
            added.BatchId = item.BatchId;
            added.TaxCategoryId = item.TaxCategoryId;
            added.ClassificationCode = item.ClassificationCode;
            added.IsFixedAsset = item.IsFixedAsset;
            added.AssetId = item.AssetId;
            if (item.EnableDeferredRevenue)
            {
                added.EnableDeferredRevenue = true;
                added.DeferredRevenueAccountId = item.DeferredRevenueAccountId;
                added.ServiceStartDate = item.ServiceStartDate;
                added.ServiceEndDate = item.ServiceEndDate;
                added.ServiceStopDate = item.ServiceStopDate;
            }
        }

        await _repository.InsertAsync(amended, autoSave: true);
        await LazyServiceProvider.LazyGetRequiredService<Projects.DomainServices.TimesheetBillingService>()
            .CopyRowsAsync(original.Id, amended.Id);
        return ObjectMapper.Map<SalesInvoice, SalesInvoiceDto>(amended);
    }

    [Authorize(MyERPPermissions.SalesInvoices.Create)]
    public async Task<SalesInvoiceDto> CreateDebitNoteAsync(Guid salesInvoiceId)
    {
        var original = await _repository.GetAsync(salesInvoiceId);
        if (original.Status != DocumentStatus.Posted && original.Status != DocumentStatus.Submitted)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Cannot create debit note against draft or cancelled invoice");
        }

        if (original.IsEInvoiceOnly)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.EInvoiceOnlyDocument)
                .WithData("invoiceNumber", original.InvoiceNumber);
        }

        if (original.IsConsolidated && original.IsPos)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cannot create debit note for consolidated invoice {original.InvoiceNumber}.");
        }

        var newNumber = await _numberGenerator.GenerateAsync("SalesInvoice", original.CompanyId);
        var debitNote = new SalesInvoice(
            GuidGenerator.Create(),
            original.CompanyId,
            original.CustomerId,
            newNumber,
            MalaysiaTime.Today,
            original.TenantId);

        debitNote.IsDebitNote = true;
        debitNote.ReturnAgainstId = original.Id;
        debitNote.DebitToAccountId = original.DebitToAccountId;
        debitNote.CurrencyCode = original.CurrencyCode;
        debitNote.ExchangeRate = original.ExchangeRate;
        debitNote.PriceListId = original.PriceListId;
        debitNote.CostCenterId = original.CostCenterId;
        debitNote.ProjectId = original.ProjectId;
        debitNote.BuyerTin = original.BuyerTin;
        debitNote.SupplierTin = original.SupplierTin;
        debitNote.IsSubmitToLhdn = original.IsSubmitToLhdn;
        debitNote.UpdateStock = false;
        debitNote.EInvoiceDocType = EInvoiceDocumentType.DebitNote;

        foreach (var item in original.Items)
        {
            debitNote.AddItem(item.ItemId, item.Description, item.Quantity, item.UnitPrice, item.TaxAmount, item.Uom);
            var added = debitNote.Items[^1];
            added.StockUom = item.StockUom;
            added.ConversionFactor = item.ConversionFactor;
            added.SalesOrderItemId = item.SalesOrderItemId;
            added.DeliveryNoteItemId = item.DeliveryNoteItemId;
            added.TaxCategoryId = item.TaxCategoryId;
            added.ClassificationCode = item.ClassificationCode;
        }

        await _repository.InsertAsync(debitNote, autoSave: true);
        return ObjectMapper.Map<SalesInvoice, SalesInvoiceDto>(debitNote);
    }

    [Authorize(MyERPPermissions.SalesInvoices.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var invoice = await _repository.GetAsync(id);
        if (invoice.Status != Core.DocumentStatus.Draft)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Only Draft invoices can be deleted");
        await _repository.DeleteAsync(id);
    }

    /// <summary>
    /// Auto-adjusts advance payments from linked Sales Order.
    /// Per ERPNext: set_advances() queries Payment Entries with
    /// AgainstOrderType="SalesOrder" that are posted and allocated against the SO.
    /// The total advance is set on the invoice to reduce outstanding.
    /// </summary>
    private async Task AdjustAdvanceFromSalesOrderAsync(SalesInvoice invoice)
    {
        try
        {
            // Find SO IDs from invoice items
            var soItemIds = invoice.Items
                .Where(i => i.SalesOrderItemId.HasValue)
                .Select(i => i.SalesOrderItemId!.Value)
                .Distinct()
                .ToList();

            if (!soItemIds.Any()) return;

            // Find the SO via item lookup
            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesOrder, Guid>>();
            var soQuery = await soRepo.GetQueryableAsync();
            var linkedSOs = soQuery
                .Where(so => so.Items.Any(i => soItemIds.Contains(i.Id)))
                .ToList();

            if (!linkedSOs.Any()) return;

            // Sum up advance paid on linked SOs
            var totalAdvance = linkedSOs.Sum(so => so.AdvancePaid);

            if (totalAdvance > 0)
            {
                // Cap at grand total (can't deduct more than invoice amount)
                var applicableAdvance = Math.Min(totalAdvance, invoice.GrandTotal);
                invoice.SetTotalAdvance(applicableAdvance);
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to auto-adjust advance for SI {InvoiceId}", invoice.Id);
            // Non-blocking: advance adjustment failure shouldn't prevent invoice creation
        }
    }

    /// <summary>
    /// Returns unbilled Delivery Note items for a customer.
    /// Per ERPNext: SI form "Get Items From Delivery Note" fetches DN items
    /// where billed_qty < qty (partially or fully unbilled).
    /// Used by the frontend to populate SI items from delivered-but-unbilled goods.
    /// </summary>
    [Authorize(MyERPPermissions.SalesInvoices.Create)]
    public async Task<List<UnbilledDeliveryItemDto>> GetUnbilledDeliveryItemsAsync(
        Guid customerId, Guid? companyId = null)
    {
        var dnRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<DeliveryNote, Guid>>();
        var dnQuery = await dnRepo.GetQueryableAsync();

        var query = dnQuery.Where(dn =>
            dn.CustomerId == customerId &&
            dn.Status == Core.DocumentStatus.Posted &&
            !dn.IsReturn);

        if (companyId.HasValue)
            query = query.Where(dn => dn.CompanyId == companyId.Value);

        var deliveryNotes = query.ToList();

        var result = new List<UnbilledDeliveryItemDto>();
        foreach (var dn in deliveryNotes)
        {
            // Per ERPNext PR #60602 / commit e15d5d3a9b:
            // Hide fully returned delivery notes (PerReturned >= 100m) or fully billed (PerBilled >= 100m)
            if (dn.PerReturned >= 100m || dn.PerBilled >= 100m) continue;

            foreach (var item in dn.Items)
            {
                if (item.IsClosed) continue;
                var unbilledQty = item.PendingBillingQty;
                if (unbilledQty > 0)
                {
                    result.Add(new UnbilledDeliveryItemDto
                    {
                        DeliveryNoteId = dn.Id,
                        DeliveryNoteNumber = dn.DeliveryNumber,
                        DeliveryDate = dn.PostingDate,
                        ItemId = item.ItemId,
                        ItemName = item.Description,
                        Quantity = unbilledQty,
                        Rate = item.UnitPrice,
                        Uom = item.Uom,
                        DeliveryNoteItemId = item.Id,
                    });
                }
            }
        }

        return result.OrderBy(r => r.DeliveryDate).ThenBy(r => r.ItemName).ToList();
    }

    /// <summary>
    /// Returns unbilled Sales Order items for a customer.
    /// Per ERPNext: SI form "Get Items From Sales Order" fetches SO items
    /// where billed_qty < qty (partially or fully unbilled).
    /// Used for direct billing from orders (service companies, advance billing).
    /// </summary>
    [Authorize(MyERPPermissions.SalesInvoices.Create)]
    public async Task<List<UnbilledOrderItemDto>> GetUnbilledOrderItemsAsync(
        Guid customerId, Guid? companyId = null)
    {
        var soQuery = await _salesOrderRepository.GetQueryableAsync();

        var query = soQuery.Where(so =>
            so.CustomerId == customerId &&
            so.Status != Core.DocumentStatus.Draft &&
            so.Status != Core.DocumentStatus.Cancelled &&
            so.Status != Core.DocumentStatus.Closed);

        if (companyId.HasValue)
            query = query.Where(so => so.CompanyId == companyId.Value);

        // Per ERPNext PR #59010 / commit 5dfd21cce6: list billable sales orders oldest first
        var orders = query.OrderBy(so => so.OrderDate).ThenBy(so => so.CreationTime).ToList();

        var result = new List<UnbilledOrderItemDto>();
        foreach (var so in orders)
        {
            // Per ERPNext PR #58966 / PR #58816: exclude fully billed orders
            if (so.PerBilled >= 100m && so.Items.All(i => i.PendingBillingQty <= 0)) continue;

            foreach (var item in so.Items)
            {
                var unbilledQty = item.PendingBillingQty;
                if (unbilledQty > 0)
                {
                    result.Add(new UnbilledOrderItemDto
                    {
                        SalesOrderId = so.Id,
                        OrderNumber = so.OrderNumber,
                        OrderDate = so.OrderDate,
                        ItemId = item.ItemId,
                        ItemName = item.Description,
                        Quantity = unbilledQty,
                        Rate = item.UnitPrice,
                        Uom = item.Uom,
                        SalesOrderItemId = item.Id,
                    });
                }
            }
        }

        return result.OrderBy(r => r.OrderDate).ThenBy(r => r.ItemName).ToList();
    }

    /// <summary>
    /// Creates a consolidated Sales Invoice from multiple submitted Delivery Notes.
    /// Per ERPNext: primary billing workflow for goods-based businesses (deliver daily, invoice weekly/monthly).
    /// Only includes items with pending billing qty. Links each SI item to its DN item for tracking.
    /// </summary>
    [Authorize(MyERPPermissions.SalesInvoices.Create)]
    public async Task<SalesInvoiceDto> CreateFromDeliveryNotesAsync(CreateInvoiceFromDeliveryNotesDto input)
    {
        if (input.DeliveryNoteIds == null || input.DeliveryNoteIds.Count == 0)
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems)
                .WithData("documentType", "SalesInvoice");

        var dnRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<DeliveryNote, Guid>>();
        var deliveryNotes = new List<DeliveryNote>();

        foreach (var dnId in input.DeliveryNoteIds.Distinct())
        {
            var dn = await dnRepo.GetAsync(dnId);
            if (dn.CustomerId != input.CustomerId)
                throw new BusinessException("MyERP:07004")
                    .WithData("deliveryNote", dn.DeliveryNumber)
                    .WithData("reason", "Delivery Note belongs to a different customer");
            if (dn.CompanyId != input.CompanyId)
                throw new BusinessException("MyERP:07004")
                    .WithData("deliveryNote", dn.DeliveryNumber)
                    .WithData("reason", "Delivery Note belongs to a different company");
            if (dn.Status != Core.DocumentStatus.Posted && dn.Status != Core.DocumentStatus.Submitted)
                throw new BusinessException(MyERPDomainErrorCodes.DocumentMustBeSubmittedForConversion)
                    .WithData("documentType", "DeliveryNote")
                    .WithData("documentNumber", dn.DeliveryNumber);
            if (dn.IsReturn)
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("deliveryNote", dn.DeliveryNumber)
                    .WithData("detail", $"Return Delivery Note '{dn.DeliveryNumber}' cannot be included in a consolidated Sales Invoice.");
            deliveryNotes.Add(dn);
        }

        var distinctCurrencies = deliveryNotes
            .Select(d => string.IsNullOrWhiteSpace(d.CurrencyCode) ? "MYR" : d.CurrencyCode.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (distinctCurrencies.Count > 1)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"All Delivery Notes in a consolidated Sales Invoice must use the same currency (found: {string.Join(", ", distinctCurrencies)}).");

        var orderedDns = deliveryNotes.OrderBy(d => d.PostingDate).ToList();
        var primaryDn = orderedDns.First();
        var dnItemIds = orderedDns.SelectMany(d => d.Items).Select(i => i.Id).ToHashSet();

        // Deduct draft Sales Invoice quantities already referencing these DN items (per ERPNext mapper)
        var draftMappedQtyByItem = new Dictionary<Guid, decimal>();
        if (dnItemIds.Count > 0)
        {
            var siQuery = await _repository.WithDetailsAsync(i => i.Items);
            var draftSIs = siQuery
                .Where(i => i.CompanyId == input.CompanyId && i.Status == Core.DocumentStatus.Draft && !i.IsReturn)
                .ToList();
            foreach (var draftSi in draftSIs)
            {
                foreach (var siItem in draftSi.Items)
                {
                    if (siItem.DeliveryNoteItemId.HasValue && dnItemIds.Contains(siItem.DeliveryNoteItemId.Value))
                    {
                        draftMappedQtyByItem[siItem.DeliveryNoteItemId.Value] =
                            draftMappedQtyByItem.GetValueOrDefault(siItem.DeliveryNoteItemId.Value, 0m) + Math.Abs(siItem.Quantity);
                    }
                }
            }
        }

        // Collect all unbilled items across all selected DNs
        var invoiceItems = new List<CreateSalesInvoiceItemDto>();
        var dnItemLinks = new List<(Guid siItemIndex, Guid dnItemId, Guid dnId)>();

        foreach (var dn in orderedDns)
        {
            // Per ERPNext PR #60602 / commit e15d5d3a9b:
            // Skip fully returned delivery notes (PerReturned >= 100m) or fully billed (PerBilled >= 100m)
            if (dn.PerReturned >= 100m || dn.PerBilled >= 100m) continue;

            foreach (var item in dn.Items)
            {
                if (item.IsClosed) continue;
                var draftQty = draftMappedQtyByItem.GetValueOrDefault(item.Id, 0m);
                var pendingQty = Math.Max(0m, item.PendingBillingQty - draftQty);
                if (pendingQty <= 0) continue;

                var absQty = Math.Abs(item.Quantity);
                var scaledTax = absQty > 0m
                    ? Math.Round(Math.Abs(item.TaxAmount) * (pendingQty / absQty), 2, MidpointRounding.AwayFromZero)
                    : 0m;

                invoiceItems.Add(new CreateSalesInvoiceItemDto
                {
                    ItemId = item.ItemId,
                    Description = item.Description ?? "",
                    Quantity = pendingQty,
                    UnitPrice = item.UnitPrice,
                    TaxAmount = scaledTax,
                    Uom = item.Uom ?? "Unit",
                    ConversionFactor = item.ConversionFactor,
                    SalesOrderItemId = item.SalesOrderItemId,
                    DeliveryNoteItemId = item.Id,
                });
                dnItemLinks.Add((Guid.Empty, item.Id, dn.Id));
            }
        }

        if (invoiceItems.Count == 0)
            throw new BusinessException(MyERPDomainErrorCodes.DocumentAlreadyConverted)
                .WithData("documentType", "DeliveryNote")
                .WithData("documentNumber", string.Join(", ", deliveryNotes.Select(d => d.DeliveryNumber)))
                .WithData("reason", "All items have been fully invoiced");

        // Resolve shared Sales Order accounting defaults if linked
        Guid? soCostCenterId = null;
        Guid? soProjectId = null;
        Guid? soPriceListId = null;
        Guid? soTermsId = null;
        string? soTerms = null;
        string? soCustomerPo = null;
        var firstSoItemId = orderedDns.SelectMany(d => d.Items).FirstOrDefault(i => i.SalesOrderItemId.HasValue)?.SalesOrderItemId;
        if (firstSoItemId.HasValue && LazyServiceProvider != null)
        {
            var soRepo = LazyServiceProvider.LazyGetService<IRepository<SalesOrder, Guid>>();
            if (soRepo != null)
            {
                var soQuery = await soRepo.GetQueryableAsync();
                var so = soQuery.FirstOrDefault(s => s.Items.Any(i => i.Id == firstSoItemId.Value));
                if (so != null)
                {
                    soCostCenterId = so.CostCenterId;
                    soProjectId = so.ProjectId;
                    soPriceListId = so.PriceListId;
                    soTermsId = so.TermsAndConditionsId;
                    soTerms = so.Terms;
                    soCustomerPo = so.CustomerPoNumber;
                }
            }
        }

        var resolvedCurrency = !string.IsNullOrWhiteSpace(primaryDn.CurrencyCode)
            ? primaryDn.CurrencyCode
            : input.CurrencyCode;

        // Create the consolidated invoice using existing CreateAsync logic
        var createDto = new CreateSalesInvoiceDto
        {
            CompanyId = input.CompanyId,
            CustomerId = input.CustomerId,
            ContactPersonId = primaryDn.ContactPersonId,
            ShippingContactPersonId = primaryDn.ShippingContactPersonId,
            IssueDate = input.IssueDate ?? MalaysiaTime.Today,
            CurrencyCode = resolvedCurrency,
            CustomerPoNumber = soCustomerPo,
            PriceListId = soPriceListId,
            TermsAndConditionsId = soTermsId,
            Terms = soTerms,
            CostCenterId = soCostCenterId,
            ProjectId = soProjectId,
            PaymentTermsTemplateId = input.PaymentTermsTemplateId,
            Notes = input.Notes ?? $"Consolidated invoice for: {string.Join(", ", deliveryNotes.Select(d => d.DeliveryNumber))}",
            Items = invoiceItems,
            UpdateStock = false, // Per ERPNext PR #60230 / commit 637fadfee9: disable update stock for sales invoice created from DN
        };

        var result = await CreateAsync(createDto);

        // Link SI items back to DN/SO items for billing tracking, preserve FX/dimensions/addresses/StockUom/ValuationRate
        var invoice = await _repository.GetAsync(result.Id);
        invoice.BranchId ??= primaryDn.BranchId;
        invoice.BillingAddressId ??= primaryDn.BillingAddressId;
        invoice.ShippingAddressId ??= primaryDn.ShippingAddressId;
        invoice.ContactPersonId ??= primaryDn.ContactPersonId;
        invoice.ShippingContactPersonId ??= primaryDn.ShippingContactPersonId;
        if (primaryDn.ExchangeRate > 0m && primaryDn.ExchangeRate != invoice.ExchangeRate)
        {
            invoice.ExchangeRate = primaryDn.ExchangeRate;
            invoice.BaseNetTotal = invoice.NetTotal * invoice.ExchangeRate;
            invoice.BaseTaxAmount = invoice.TaxAmount * invoice.ExchangeRate;
            invoice.BaseGrandTotal = invoice.GrandTotal * invoice.ExchangeRate;
        }

        var dnItemDict = deliveryNotes.SelectMany(d => d.Items).ToDictionary(x => x.Id);
        for (int i = 0; i < Math.Min(invoice.Items.Count, dnItemLinks.Count); i++)
        {
            var dnItemId = dnItemLinks[i].dnItemId;
            var siItem = invoice.Items.ElementAt(i);
            siItem.DeliveryNoteItemId = dnItemId;
            if (dnItemDict.TryGetValue(dnItemId, out var dnItem))
            {
                siItem.SalesOrderItemId ??= dnItem.SalesOrderItemId;
                if (!string.IsNullOrWhiteSpace(dnItem.StockUom))
                {
                    siItem.StockUom = dnItem.StockUom;
                }
                if (dnItem.ValuationRate > 0)
                {
                    siItem.ValuationRate = dnItem.ValuationRate;
                }
            }
        }
        await _repository.UpdateAsync(invoice, autoSave: true);

        // Create activity log
        try
        {
            await _activityLog.LogConvertedAsync("DeliveryNote",
                primaryDn.Id, invoice.CompanyId,
                "SalesInvoice", invoice.Id, primaryDn.DeliveryNumber,
                CurrentTenant.Id);
        }
        catch { /* non-blocking */ }

        var updatedDto = ObjectMapper.Map<SalesInvoice, SalesInvoiceDto>(invoice);
        updatedDto.CustomerName = result.CustomerName;
        return updatedDto;
    }

    public async Task<List<Purchasing.InvoicePaymentDto>> GetPaymentsAsync(Guid id)
    {
        var peRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Accounting.Entities.PaymentEntry, Guid>>();
        var peQuery = await peRepo.GetQueryableAsync();
        var payments = peQuery
            .Where(pe => pe.AgainstInvoiceId == id
                         || pe.References.Any(r => r.ReferenceType == "SalesInvoice" && r.ReferenceId == id))
            .OrderByDescending(pe => pe.PostingDate)
            .Select(pe => new Purchasing.InvoicePaymentDto
            {
                Id = pe.Id,
                PaymentNumber = pe.PaymentNumber ?? pe.Id.ToShortCode(),
                PostingDate = pe.PostingDate,
                Amount = pe.PaidAmount,
                Status = pe.Status.ToString()
            }).ToList();
        return payments;
    }

    private async Task EnsureExchangeRateNotStaleAsync(string fromCurrency, string toCurrency)
    {
        var settingsRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<AccountsSettings, Guid>>();
        var settings = (await settingsRepo.GetQueryableAsync()).FirstOrDefault();
        if (settings == null || settings.AllowStaleExchangeRates) return;

        var (isStale, rateDate, daysSinceRate) = await _exchangeService.CheckStaleRateAsync(
            fromCurrency, toCurrency, settings.StaleDays);
        if (isStale)
        {
            throw new BusinessException(MyERPDomainErrorCodes.StaleExchangeRate)
                .WithData("fromCurrency", fromCurrency)
                .WithData("toCurrency", toCurrency)
                .WithData("daysSinceRate", daysSinceRate == int.MaxValue ? "no rate on record" : daysSinceRate.ToString())
                .WithData("rateDate", rateDate?.ToString("yyyy-MM-dd") ?? "never");
        }
    }

    /// <summary>
    /// Checks whether this invoice should count/redeem the coupon code.
    /// Per ERPNext PR #59581 / commit 2cc77651b7: returns, POS consolidation, and invoices whose items all belong
    /// to a submitted Sales Order that already consumed this coupon do not redeem it again.
    /// </summary>
    private async Task<bool> CountsCouponUseAsync(
        Guid companyId, Guid customerId, string? couponCode, bool isReturn, bool isConsolidated, IEnumerable<Guid?> salesOrderItemIds)
    {
        if (string.IsNullOrWhiteSpace(couponCode) || isReturn || isConsolidated)
            return false;

        var soIdList = salesOrderItemIds.ToList();
        if (soIdList.Count == 0 || soIdList.Any(id => !id.HasValue))
            return true;

        var soItemIds = soIdList.Select(id => id!.Value).Distinct().ToList();
        var soItemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrderItem, Guid>>();
        var soItemQuery = await soItemRepo.GetQueryableAsync();
        var soQuery = await _salesOrderRepository.GetQueryableAsync();

        var matchingCount = (from item in soItemQuery
                             join order in soQuery on item.SalesOrderId equals order.Id
                             where soItemIds.Contains(item.Id)
                                && order.Status != Core.DocumentStatus.Draft
                                && order.Status != Core.DocumentStatus.Cancelled
                                && order.CustomerId == customerId
                                && order.CompanyId == companyId
                                && order.CouponCode == couponCode
                             select item.Id).Distinct().Count();

        return soItemIds.Count != matchingCount;
    }

    /// <summary>
    /// Validates document-level discount percentage (and effective percentage from flat DiscountAmount)
    /// against every invoice item's <see cref="Inventory.Entities.Item.MaxDiscount"/> ceiling
    /// via <see cref="DiscountCeilingValidationService"/> (ERPNext selling_controller.validate_max_discount, Gotcha #3222).
    /// </summary>
    private async Task ValidateInvoiceDiscountCeilingAsync(SalesInvoice invoice)
    {
        if (invoice.DiscountAmount < 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "DiscountAmount");
        }

        if (invoice.AdditionalDiscountPercentage < 0 || invoice.AdditionalDiscountPercentage > 100)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidDiscountPercentage);
        }

        var netSubtotal = invoice.Items.Sum(i => i.LineTotal);
        var effectivePct = invoice.AdditionalDiscountPercentage > 0
            ? invoice.AdditionalDiscountPercentage
            : (invoice.DiscountAmount > 0 && netSubtotal > 0
                ? Math.Round(invoice.DiscountAmount / netSubtotal * 100m, 4)
                : 0m);

        if (effectivePct <= 0m) return;

        var itemRepo = LazyServiceProvider?.LazyGetService<IRepository<Inventory.Entities.Item, Guid>>();
        var validator = LazyServiceProvider?.LazyGetService<DiscountCeilingValidationService>()
            ?? (itemRepo != null ? new DiscountCeilingValidationService(itemRepo) : null);

        if (validator == null) return;

        await validator.ValidateDiscountsAsync(
            invoice.Items.Select(i => (i.ItemId, effectivePct)));
    }

    /// <summary>
    /// Computes loyalty-eligible purchase amount in company base currency per ERPNext
    /// sales_invoice/services/loyalty.py (grand_total - loyalty_amount - returned_amount).
    /// </summary>
    public static decimal CalculateLoyaltyEligibleBaseAmount(
        decimal invoiceGrandTotal,
        decimal loyaltyRedemptionAmount,
        decimal invoiceExchangeRate,
        decimal returnedBaseAmount = 0m)
    {
        var fx = invoiceExchangeRate > 0m ? invoiceExchangeRate : 1m;
        var baseGrandTotal = invoiceGrandTotal * fx;
        var baseLoyaltyRedeemed = loyaltyRedemptionAmount * fx;
        return Math.Max(0m, Math.Round(baseGrandTotal - baseLoyaltyRedeemed - returnedBaseAmount, 2, MidpointRounding.AwayFromZero));
    }

    private async Task<decimal> GetSubmittedReturnBaseAmountAsync(Guid originalInvoiceId, Guid? excludeReturnInvoiceId = null)
    {
        var invoiceQuery = await _repository.GetQueryableAsync();
        var returns = invoiceQuery
            .Where(i => i.ReturnAgainstId == originalInvoiceId
                && i.IsReturn
                && (i.Status == Core.DocumentStatus.Submitted || i.Status == Core.DocumentStatus.Posted))
            .Select(i => new { i.Id, i.GrandTotal, i.ExchangeRate })
            .ToList();

        if (excludeReturnInvoiceId.HasValue)
        {
            returns = returns.Where(r => r.Id != excludeReturnInvoiceId.Value).ToList();
        }

        return returns.Sum(i => Math.Abs(i.GrandTotal) * (i.ExchangeRate > 0m ? i.ExchangeRate : 1m));
    }

    /// <summary>
    /// Recomputes earned loyalty points on the original Sales Invoice when a Return / Credit Note
    /// is submitted or cancelled (per ERPNext sales_invoice.py: delete_loyalty_point_entry + make_loyalty_point_entry).
    /// </summary>
    private async Task RecomputeOriginalInvoiceLoyaltyAsync(Guid originalInvoiceId, Guid? excludeReturnInvoiceId = null)
    {
        var original = await _repository.FindAsync(originalInvoiceId);
        if (original == null || original.IsReturn || original.IsConsolidated)
            return;

        var origCustomer = await _customerRepository.FindAsync(original.CustomerId);
        var programId = original.LoyaltyProgramId ?? origCustomer?.LoyaltyProgramId;
        if (origCustomer == null || !programId.HasValue || origCustomer.RepresentsCompanyId.HasValue)
            return;

        var loyaltyService = LazyServiceProvider.LazyGetService<LoyaltyPointService>();
        if (loyaltyService == null)
            return;

        var entryRepo = LazyServiceProvider.LazyGetService<IRepository<LoyaltyPointEntry, Guid>>();
        if (entryRepo == null)
            return;

        if (await loyaltyService.HasPointsBeenRedeemedAsync(original.Id, "SalesInvoice"))
        {
            throw new Volo.Abp.BusinessException("MyERP:03014")
                .WithData("invoiceNumber", original.InvoiceNumber);
        }

        var entryQuery = await entryRepo.GetQueryableAsync();
        var oldEarnEntries = entryQuery
            .Where(e => e.InvoiceId == original.Id && e.InvoiceType == "SalesInvoice" && e.Points >= 0)
            .ToList();
        foreach (var oldEntry in oldEarnEntries)
        {
            await entryRepo.DeleteAsync(oldEntry, autoSave: true);
        }

        var returnedBase = await GetSubmittedReturnBaseAmountAsync(original.Id, excludeReturnInvoiceId);
        var eligibleAmount = CalculateLoyaltyEligibleBaseAmount(
            original.GrandTotal,
            original.LoyaltyRedemptionAmount,
            original.ExchangeRate,
            returnedBase);

        var totalSpent = await loyaltyService.GetTotalSpentAsync(origCustomer.Id, programId.Value);
        var newEntry = await loyaltyService.EarnPointsAsync(
            programId.Value, origCustomer.Id, original.CompanyId,
            eligibleAmount, totalSpent, original.IssueDate,
            invoiceType: "SalesInvoice", invoiceId: original.Id, tenantId: original.TenantId);

        original.LoyaltyPointsEarned = newEntry?.Points ?? 0;
        await _repository.UpdateAsync(original, autoSave: true);

        origCustomer.LoyaltyProgramTier = newEntry?.TierName
            ?? await loyaltyService.RecalculateCustomerTierAsync(origCustomer.Id, programId.Value);
        await _customerRepository.UpdateAsync(origCustomer, autoSave: true);
    }
}

public class UnbilledDeliveryItemDto
{
    public Guid DeliveryNoteId { get; set; }
    public string DeliveryNoteNumber { get; set; } = null!;
    public DateTime DeliveryDate { get; set; }
    public Guid ItemId { get; set; }
    public string? ItemName { get; set; }
    public decimal Quantity { get; set; }
    public decimal Rate { get; set; }
    public string? Uom { get; set; }
    public Guid DeliveryNoteItemId { get; set; }
}

public class UnbilledOrderItemDto
{
    public Guid SalesOrderId { get; set; }
    public string OrderNumber { get; set; } = null!;
    public DateTime OrderDate { get; set; }
    public Guid ItemId { get; set; }
    public string? ItemName { get; set; }
    public decimal Quantity { get; set; }
    public decimal Rate { get; set; }
    public string? Uom { get; set; }
    public Guid SalesOrderItemId { get; set; }
}

