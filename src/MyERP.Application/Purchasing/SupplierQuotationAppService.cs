using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Purchasing.Entities;
using MyERP.Permissions;
using MyERP.Shared;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Settings;

namespace MyERP.Purchasing;

[Authorize(MyERPPermissions.PurchaseOrders.Default)]
public class SupplierQuotationAppService : ApplicationService, ISupplierQuotationAppService
{
    private readonly IRepository<SupplierQuotation, Guid> _repository;
    private readonly IDocumentNumberGenerator _numberGenerator;

    public SupplierQuotationAppService(
        IRepository<SupplierQuotation, Guid> repository,
        IDocumentNumberGenerator numberGenerator)
    {
        _repository = repository;
        _numberGenerator = numberGenerator;
    }

    public async Task<PagedResultDto<SupplierQuotationDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        var query = (await _repository.WithDetailsAsync()).AsQueryable();

        if (input.CompanyId.HasValue)
            query = query.Where(x => x.CompanyId == input.CompanyId.Value);

        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var filter = input.Filter;
            query = query.Where(x => x.SupplierName != null && x.SupplierName.Contains(filter));
        }

        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<DocumentStatus>(input.Status, true, out var status))
            query = query.Where(x => x.Status == status);

        if (input.FromDate.HasValue)
            query = query.Where(x => x.TransactionDate >= input.FromDate.Value.Date);

        if (input.ToDate.HasValue)
            query = query.Where(x => x.TransactionDate < input.ToDate.Value.Date.AddDays(1));

        var totalCount = query.Count();
        var items = query.OrderByDescending(s => s.TransactionDate)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();
        return new PagedResultDto<SupplierQuotationDto>(totalCount, items.Select(x => ObjectMapper.Map<SupplierQuotation, SupplierQuotationDto>(x)).ToList());
    }

    public async Task<SupplierQuotationDto> GetAsync(Guid id)
    {
        var sq = (await _repository.WithDetailsAsync()).First(s => s.Id == id);
        return ObjectMapper.Map<SupplierQuotation, SupplierQuotationDto>(sq);
    }

    [Authorize(MyERPPermissions.PurchaseOrders.Create)]
    public async Task<SupplierQuotationDto> CreateAsync(CreateSupplierQuotationDto input)
    {
        // Valid till date cannot be before transaction date
        if (input.ValidTill.HasValue && input.ValidTill.Value.Date < input.TransactionDate.Date)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidDateRange);
        }

        // Supplier scorecard enforcement: prevent_rfqs blocks RFQ/SQ creation
        var supplierRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Supplier, Guid>>();
        var supplier = await supplierRepo.GetAsync(input.SupplierId);
        if (supplier.PreventRfqs)
        {
            throw new Volo.Abp.BusinessException("MyERP:04007")
                .WithData("supplierName", supplier.Name);
        }

        // ERPNext validate_party_frozen_disabled: disabled supplier cannot be quoted against.
        await LazyServiceProvider.LazyGetRequiredService<PartyValidationService>()
            .ValidatePartyForTransactionAsync("Supplier", isDisabled: !supplier.IsActive, isFrozen: supplier.IsFrozen, supplier.Name, input.CompanyId);

        // Validate all items are active
        var itemValidation = LazyServiceProvider.LazyGetRequiredService<MyERP.Inventory.DomainServices.ItemTransactionValidationService>();
        var itemIds = input.Items.Select(i => i.ItemId).ToArray();
        await itemValidation.ValidateItemsForTransactionAsync(itemIds);

        // Company-restriction check: every other Purchasing document (PO, PI, PR, MaterialRequest,
        // RFQ) wires this in; Supplier Quotation didn't, despite being the RFQ's own direct reply
        // and the document Purchase Order conversion reads a Supplier/Item reference from.
        var companyRestriction = LazyServiceProvider.LazyGetRequiredService<CompanyRestrictionValidationService>();
        await companyRestriction.ValidateTransactionCompanyAsync(
            "SupplierQuotation", input.CompanyId, itemIds: itemIds, supplierIds: new[] { input.SupplierId });

        // Validate zero qty according to Buying Settings
        var allowZeroQty = await SettingProvider.IsTrueAsync(MyERP.Settings.MyERPSettings.Buying.AllowZeroQtyInSupplierQuotation);
        if (!allowZeroQty && input.Items.Any(i => i.Qty <= 0))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Quantity cannot be zero or negative unless 'Allow Zero Qty in Supplier Quotation' is enabled in Buying Settings.");
        }

        // Prevent duplicate supplier quotation against same RFQ (upstream PR #58377)
        if (input.RequestForQuotationId.HasValue)
        {
            var rfqRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<RequestForQuotation, Guid>>();
            var rfq = await rfqRepo.FindAsync(input.RequestForQuotationId.Value);
            if (rfq != null && rfq.CompanyId != input.CompanyId)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("rfqCompany", rfq.CompanyId)
                    .WithData("supplierQuotationCompany", input.CompanyId);
            }

            var sqQuery = await _repository.GetQueryableAsync();
            var existingSq = sqQuery.FirstOrDefault(x =>
                x.SupplierId == input.SupplierId &&
                x.RequestForQuotationId == input.RequestForQuotationId.Value &&
                x.Status != DocumentStatus.Cancelled);

            if (existingSq != null)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Supplier Quotation {existingSq.QuotationNumber} already exists against Request for Quotation {rfq?.RfqNumber ?? input.RequestForQuotationId.ToString()}.");
            }
        }

        var sq = new SupplierQuotation(GuidGenerator.Create(), input.CompanyId,
            input.SupplierId, input.TransactionDate, CurrentTenant.Id)
        {
            QuotationNumber = await _numberGenerator.GenerateAsync("SQ", input.CompanyId),
            SupplierName = input.SupplierName ?? supplier.Name,
            ValidTill = input.ValidTill,
            Currency = input.Currency ?? "MYR",
            ExchangeRate = input.ExchangeRate.HasValue && input.ExchangeRate.Value > 0m ? input.ExchangeRate.Value : 1m,
            RequestForQuotationId = input.RequestForQuotationId,
            Notes = input.Notes,
        };
        foreach (var item in input.Items)
            sq.AddItem(item.ItemId, item.Qty, item.Rate, item.ItemName, item.Uom);
        await _repository.InsertAsync(sq);
        await TryLogSqActivityAsync(sq, "Created", "Draft", sq.Status.ToString(),
            $"Supplier Quotation '{sq.QuotationNumber}' created");
        return ObjectMapper.Map<SupplierQuotation, SupplierQuotationDto>(sq);
    }

    [Authorize(MyERPPermissions.PurchaseOrders.Submit)]
    public async Task<SupplierQuotationDto> SubmitAsync(Guid id)
    {
        var sq = (await _repository.WithDetailsAsync()).First(s => s.Id == id);
        sq.Submit();
        await _repository.UpdateAsync(sq);

        await UpdateRfqSupplierQuoteStatusAsync(sq, includeSelf: true);
        await TryLogSqActivityAsync(sq, "Submitted", "Draft", sq.Status.ToString(),
            $"Supplier Quotation '{sq.QuotationNumber}' submitted");

        return ObjectMapper.Map<SupplierQuotation, SupplierQuotationDto>(sq);
    }

    [Authorize(MyERPPermissions.PurchaseOrders.Cancel)]
    public async Task<SupplierQuotationDto> CancelAsync(Guid id)
    {
        var sq = (await _repository.WithDetailsAsync()).First(s => s.Id == id);

        // Per ERPNext supplier_quotation.py: cannot cancel while an active Purchase Order references it
        var poRepo = LazyServiceProvider.LazyGetService<IRepository<PurchaseOrder, Guid>>();
        if (poRepo != null)
        {
            var sqItemIds = sq.Items.Select(i => i.Id).ToList();
            var poQuery = await poRepo.WithDetailsAsync(p => p.Items);
            var hasActivePo = poQuery.Any(po =>
                po.Status != DocumentStatus.Draft
                && po.Status != DocumentStatus.Cancelled
                && (po.SupplierQuotationId == sq.Id
                    || (sqItemIds.Count > 0 && po.Items.Any(i => i.SupplierQuotationItemId.HasValue && sqItemIds.Contains(i.SupplierQuotationItemId.Value)))));
            if (hasActivePo)
            {
                throw new Volo.Abp.BusinessException("MyERP:01010")
                    .WithData("documentType", "Supplier Quotation")
                    .WithData("dependent", "Purchase Order");
            }
        }

        sq.Cancel();
        await _repository.UpdateAsync(sq);
        await UpdateRfqSupplierQuoteStatusAsync(sq, includeSelf: false);
        await TryLogSqActivityAsync(sq, "Cancelled", "Submitted", sq.Status.ToString(),
            $"Supplier Quotation '{sq.QuotationNumber}' cancelled");
        return ObjectMapper.Map<SupplierQuotation, SupplierQuotationDto>(sq);
    }

    private async Task TryLogSqActivityAsync(
        SupplierQuotation sq,
        string action,
        string fromStatus,
        string toStatus,
        string description)
    {
        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo == null) return;

        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "SupplierQuotation", sq.Id,
            action, sq.CompanyId,
            sq.QuotationNumber, fromStatus, toStatus, CurrentUser.Id,
            description, CurrentTenant.Id));
    }

    /// <summary>
    /// ERPNext update_rfq_supplier_status: the RFQ supplier row is "Received" while a submitted
    /// quotation from that supplier exists against the RFQ, otherwise back to "Pending".
    /// </summary>
    private async Task UpdateRfqSupplierQuoteStatusAsync(SupplierQuotation sq, bool includeSelf)
    {
        if (!sq.RequestForQuotationId.HasValue)
            return;

        var rfqRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<RequestForQuotation, Guid>>();
        var rfq = (await rfqRepo.WithDetailsAsync()).FirstOrDefault(r => r.Id == sq.RequestForQuotationId.Value);
        var rfqSupplier = rfq?.Suppliers.FirstOrDefault(s => s.SupplierId == sq.SupplierId);
        if (rfq == null || rfqSupplier == null)
            return;

        var received = includeSelf;
        if (!received)
        {
            var sqQuery = await _repository.GetQueryableAsync();
            received = sqQuery.Any(x =>
                x.Id != sq.Id &&
                x.SupplierId == sq.SupplierId &&
                x.RequestForQuotationId == sq.RequestForQuotationId &&
                x.Status == DocumentStatus.Submitted);
        }

        rfqSupplier.QuoteStatus = received ? "Received" : "Pending";
        await rfqRepo.UpdateAsync(rfq);
    }
}
