using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Mail;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Permissions;
using MyERP.Sales;
using MyERP.Sales.Entities;
using MyERP.Settings;
using MyERP.Shared;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Settings;

namespace MyERP.Sales;

/// <summary>
/// Proforma Invoice AppService — progressive/partial invoicing before delivery (v16 feature).
/// Per ERPNext PR #57263. Gated by Selling Settings.EnableProformaInvoice.
/// </summary>
[Authorize(MyERPPermissions.SalesInvoices.Default)]
public class ProformaInvoiceAppService : ApplicationService, IProformaInvoiceAppService
{
    private readonly IRepository<ProformaInvoice, Guid> _repository;
    private readonly IRepository<SalesOrder, Guid> _salesOrderRepository;
    private readonly IRepository<Customer, Guid> _customerRepository;
    private readonly IDocumentNumberGenerator _numberGenerator;
    private readonly ISettingProvider _settingProvider;

    public ProformaInvoiceAppService(
        IRepository<ProformaInvoice, Guid> repository,
        IRepository<SalesOrder, Guid> salesOrderRepository,
        IRepository<Customer, Guid> customerRepository,
        IDocumentNumberGenerator numberGenerator,
        ISettingProvider settingProvider)
    {
        _repository = repository;
        _salesOrderRepository = salesOrderRepository;
        _customerRepository = customerRepository;
        _numberGenerator = numberGenerator;
        _settingProvider = settingProvider;
    }

    public async Task<ProformaInvoiceDto> GetAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        return await MapToDtoAsync(entity);
    }

    public async Task<PagedResultDto<ProformaInvoiceDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        var queryable = await _repository.GetQueryableAsync();

        if (input.CompanyId.HasValue)
            queryable = queryable.Where(x => x.CompanyId == input.CompanyId.Value);

        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<ProformaInvoiceStatus>(input.Status, ignoreCase: true, out var status))
            queryable = queryable.Where(x => x.Status == status);

        if (input.FromDate.HasValue)
            queryable = queryable.Where(x => x.ProformaDate >= input.FromDate.Value.Date);

        if (input.ToDate.HasValue)
            queryable = queryable.Where(x => x.ProformaDate < input.ToDate.Value.Date.AddDays(1));

        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var term = input.Filter.Trim().ToLower();
            var matchingCustomerIds = (await _customerRepository.GetQueryableAsync())
                .Where(c => c.Name.ToLower().Contains(term))
                .Select(c => c.Id)
                .ToList();
            queryable = queryable.Where(x =>
                x.ProformaNumber.ToLower().Contains(term)
                || matchingCustomerIds.Contains(x.CustomerId));
        }

        var totalCount = queryable.Count();
        var items = queryable
            .OrderByDescending(x => x.ProformaDate)
            .Skip(input.SkipCount)
            .Take(input.MaxResultCount)
            .ToList();

        var dtos = new List<ProformaInvoiceDto>();
        foreach (var item in items)
            dtos.Add(await MapToDtoAsync(item));

        return new PagedResultDto<ProformaInvoiceDto>(totalCount, dtos);
    }

    /// <summary>
    /// Get all proforma invoices for a Sales Order (for the SO detail's Proforma tab).
    /// </summary>
    public async Task<List<ProformaInvoiceDto>> GetForSalesOrderAsync(Guid salesOrderId)
    {
        await CheckSalesOrderReadPermissionAsync();
        var queryable = await _repository.GetQueryableAsync();
        var items = queryable
            .Where(x => x.SalesOrderId == salesOrderId)
            .OrderByDescending(x => x.ProformaDate)
            .ToList();

        var dtos = new List<ProformaInvoiceDto>();
        foreach (var item in items)
            dtos.Add(await MapToDtoAsync(item));

        return dtos;
    }

    /// <summary>
    /// Get proformed totals per SO item (for the creation dialog showing remaining qty/amount).
    /// </summary>
    public async Task<List<ProformedTotalsDto>> GetProformedTotalsAsync(Guid salesOrderId)
    {
        await CheckSalesOrderReadPermissionAsync();
        var so = await _salesOrderRepository.GetAsync(salesOrderId);
        var queryable = await _repository.GetQueryableAsync();
        var issuedProformas = queryable
            .Where(x => x.SalesOrderId == salesOrderId && x.Status == ProformaInvoiceStatus.Issued)
            .ToList();

        var proformedBySoItem = issuedProformas
            .SelectMany(p => p.Items)
            .GroupBy(i => i.SalesOrderItemId)
            .ToDictionary(
                g => g.Key,
                g => (Qty: g.Sum(x => x.Quantity), Amount: g.Sum(x => x.Amount)));

        return so.Items.Select(soItem =>
        {
            var proformed = proformedBySoItem.GetValueOrDefault(soItem.Id);
            return new ProformedTotalsDto
            {
                SalesOrderItemId = soItem.Id,
                ItemCode = soItem.Description ?? string.Empty,
                ItemName = soItem.Description ?? string.Empty,
                OrderedQty = soItem.Quantity,
                OrderedAmount = soItem.Quantity * soItem.UnitPrice,
                ProformedQty = proformed.Qty,
                ProformedAmount = proformed.Amount,
                RemainingQty = Math.Max(0, soItem.Quantity - proformed.Qty),
                RemainingAmount = Math.Max(0, (soItem.Quantity * soItem.UnitPrice) - proformed.Amount)
            };
        }).ToList();
    }

    /// <summary>
    /// Create and submit a Proforma Invoice against a submitted Sales Order.
    /// Per ERPNext: the sole creation path (in_create = true, no direct form creation).
    /// </summary>
    [Authorize(MyERPPermissions.SalesInvoices.Create)]
    public async Task<ProformaInvoiceDto> CreateAsync(CreateProformaInvoiceDto input)
    {
        await CheckSalesOrderReadPermissionAsync();
        if (!await _settingProvider.IsTrueAsync(MyERPSettings.Selling.EnableProformaInvoice))
            throw new BusinessException(MyERPDomainErrorCodes.ProformaInvoiceDisabled);

        var so = await _salesOrderRepository.GetAsync(input.SalesOrderId);

        // Must be submitted (any active fulfillment status)
        if (so.Status == DocumentStatus.Draft || so.Status == DocumentStatus.Cancelled)
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustBeSubmittedForConversion)
                .WithData("documentType", "SalesOrder");

        var proformaNumber = await _numberGenerator.GenerateAsync("PRO", so.CompanyId);
        var proforma = new ProformaInvoice(
            GuidGenerator.Create(),
            so.CompanyId,
            so.Id,
            so.CustomerId,
            MalaysiaTime.Today,
            input.BasedOn,
            so.CurrencyCode);

        proforma.ProformaNumber = proformaNumber;
        proforma.HideItemQty = input.BasedOn == ProformaInvoiceBasis.Amount && input.HideItemQty;

        // Build SO item lookup
        var soItems = so.Items.ToDictionary(i => i.Id);

        for (var i = 0; i < input.Items.Count; i++)
        {
            var row = input.Items[i];
            var rowIdx = i + 1;

            if (!soItems.TryGetValue(row.SalesOrderItemId, out var soItem))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Row #{rowIdx}: The line does not belong to Sales Order {so.OrderNumber}");
            }

            if (row.Quantity <= 0)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Row #{rowIdx}: Qty must be a positive number");
            }

            decimal rate;
            decimal? lineAmount = null;
            if (input.BasedOn == ProformaInvoiceBasis.Amount)
            {
                var amount = row.Amount ?? 0;
                if (amount <= 0)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Row #{rowIdx}: Amount must be a positive number");
                }
                rate = Math.Round(amount / row.Quantity, 4);
                lineAmount = amount;
            }
            else
            {
                rate = soItem.UnitPrice;
            }

            var description = !string.IsNullOrWhiteSpace(row.Description)
                ? row.Description
                : soItem.Description ?? string.Empty;

            proforma.AddItem(
                soItem.Id,
                soItem.ItemId,
                soItem.Description ?? string.Empty,
                soItem.Description ?? string.Empty,
                row.Quantity,
                rate,
                soItem.StockUom,
                description,
                lineAmount);
        }

        if (!proforma.Items.Any())
            throw new BusinessException("MyERP:01007");

        // Scale taxes and charges to proforma's share of sales order (ERPNext PR #62207 / commits 0b7a2079a9, f374d83521)
        var lineTotal = proforma.Items.Sum(i => i.Amount);
        decimal grandTotal = lineTotal;
        if (so.NetTotal > 0)
        {
            var orderShare = lineTotal / so.NetTotal;
            var proratedTax = Math.Round(so.TaxAmount * orderShare, 2);
            var proratedShipping = Math.Round(so.ShippingCharge * orderShare, 2);
            grandTotal = Math.Round(lineTotal + proratedTax + proratedShipping, 2);
        }
        proforma.SetGrandTotal(grandTotal);

        // Auto-submit on creation (per ERPNext: proforma is insert+submit in one operation)
        proforma.Submit();

        await _repository.InsertAsync(proforma);
        await TryLogProformaActivityAsync(proforma, "Issued", "Draft", proforma.Status.ToString(),
            $"Proforma Invoice '{proforma.ProformaNumber}' issued for Sales Order '{so.OrderNumber}'");
        return await MapToDtoAsync(proforma);
    }

    [Authorize(MyERPPermissions.SalesInvoices.Cancel)]
    public async Task CancelAsync(Guid id)
    {
        var proforma = await _repository.GetAsync(id);
        var previousStatus = proforma.Status.ToString();
        proforma.Cancel();
        await _repository.UpdateAsync(proforma);
        await TryLogProformaActivityAsync(proforma, "Cancelled", previousStatus, proforma.Status.ToString(),
            $"Proforma Invoice '{proforma.ProformaNumber}' cancelled");
    }

    [Authorize(MyERPPermissions.SalesInvoices.Default)]
    public async Task<ProformaEmailContentDto> GetEmailContentAsync(Guid id)
    {
        var proforma = await _repository.GetAsync(id);
        var customer = await _customerRepository.FindAsync(proforma.CustomerId);
        var so = await _salesOrderRepository.FindAsync(proforma.SalesOrderId);
        var template = await FindEmailTemplateAsync();
        var vars = GetEmailVariables(proforma, customer?.Name, so?.OrderNumber);

        var (subject, message) = EmailTemplate.GetSubjectAndMessage(
            template,
            vars,
            $"Proforma Invoice {proforma.ProformaNumber}",
            $"Please find attached the proforma invoice {proforma.ProformaNumber}.");

        return new ProformaEmailContentDto
        {
            Subject = subject,
            Message = message,
        };
    }

    /// <summary>
    /// Emails the proforma with its PDF attached, as one message to all recipients.
    /// It is marked as emailed only when the mail went out.
    /// </summary>
    [Authorize(MyERPPermissions.SalesInvoices.Edit)]
    public async Task SendEmailAsync(Guid id, SendProformaEmailDto input)
    {
        var proforma = await _repository.GetAsync(id);
        proforma.EnsureCanBeEmailed();

        var recipients = input.Recipients.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (recipients.Length == 0)
            throw new BusinessException(MyERPDomainErrorCodes.RecipientEmailRequired)
                .WithData("reason", "Recipient email address is required");
        var invalid = recipients.Where(r => !MailAddress.TryCreate(r, out _)).ToList();
        if (invalid.Count > 0)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Not a valid email address: {string.Join(", ", invalid)}");

        var customer = await _customerRepository.GetAsync(proforma.CustomerId);
        var so = await _salesOrderRepository.FindAsync(proforma.SalesOrderId);
        var company = await LazyServiceProvider.LazyGetRequiredService<IRepository<Company, Guid>>()
            .GetAsync(proforma.CompanyId);

        var content = await GetEmailContentAsync(id);
        var subject = !string.IsNullOrWhiteSpace(input.Subject) ? input.Subject : content.Subject;
        var body = await BuildEmailBodyAsync(proforma, customer.Name, so?.OrderNumber, input.Message, content.Message);

        var pdf = await LazyServiceProvider.LazyGetRequiredService<IDocumentPdfService>()
            .GenerateProformaInvoicePdfAsync(BuildPdfData(proforma, company, customer, so?.OrderNumber));

        var recipientList = string.Join(", ", recipients);
        var emailService = LazyServiceProvider.LazyGetRequiredService<DocumentEmailService>();
        if (!await emailService.SendCustomEmailAsync(recipientList, subject, body, pdf, $"{proforma.ProformaNumber}.pdf"))
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"The email to {recipientList} could not be sent. Check the email settings.");

        proforma.MarkEmailed(string.Join(",", recipients));
        await _repository.UpdateAsync(proforma);
        await TryLogProformaActivityAsync(proforma, "Emailed", proforma.Status.ToString(), proforma.Status.ToString(),
            $"Proforma Invoice '{proforma.ProformaNumber}' emailed to {recipientList}");
    }

    private async Task TryLogProformaActivityAsync(
        ProformaInvoice proforma,
        string action,
        string fromStatus,
        string toStatus,
        string description)
    {
        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<DocumentActivityLog, Guid>>();
        if (activityLogRepo == null) return;

        await activityLogRepo.InsertAsync(new DocumentActivityLog(
            GuidGenerator.Create(), "ProformaInvoice", proforma.Id,
            action, proforma.CompanyId,
            proforma.ProformaNumber, fromStatus, toStatus, CurrentUser.Id,
            description, CurrentTenant.Id));
    }

    /// <summary>
    /// The dialog sends back the template text it was filled with. Unchanged template text keeps its HTML,
    /// with the document's values encoded; anything the user typed is plain text and gets encoded.
    /// </summary>
    private async Task<string> BuildEmailBodyAsync(
        ProformaInvoice proforma, string customerName, string? salesOrderNumber, string? typedMessage, string defaultMessage)
    {
        var isDefault = string.IsNullOrWhiteSpace(typedMessage)
            || NormalizeNewLines(typedMessage) == NormalizeNewLines(defaultMessage);
        var template = isDefault ? await FindEmailTemplateAsync() : null;
        if (template != null)
        {
            var encoded = GetEmailVariables(proforma, customerName, salesOrderNumber)
                .ToDictionary(v => v.Key, v => WebUtility.HtmlEncode(v.Value));
            return template.RenderBody(encoded);
        }

        var text = NormalizeNewLines(isDefault ? defaultMessage : typedMessage!);
        return $"<p>{WebUtility.HtmlEncode(text).Replace("\n", "<br>")}</p>";
    }

    private static string NormalizeNewLines(string text) => text.Trim().Replace("\r\n", "\n");

    private static ProformaInvoicePdfData BuildPdfData(
        ProformaInvoice proforma, Company company, Customer customer, string? salesOrderNumber)
        => new()
        {
            CompanyName = company.Name,
            CompanyAddress = company.Address,
            ProformaNumber = proforma.ProformaNumber,
            ProformaDate = proforma.ProformaDate,
            SalesOrderNumber = salesOrderNumber,
            CustomerName = customer.Name,
            CustomerAddress = customer.Address,
            Currency = proforma.CurrencyCode ?? company.CurrencyCode,
            HideItemQty = proforma.HideItemQty,
            NetTotal = proforma.Items.Sum(i => i.Amount),
            GrandTotal = proforma.GrandTotal,
            Items = proforma.Items.Select(i => new ProformaInvoicePdfLineItem
            {
                ItemName = string.IsNullOrWhiteSpace(i.ItemName) ? i.ItemCode : i.ItemName,
                Description = i.Description,
                Quantity = i.Quantity,
                Uom = i.Uom,
                Rate = i.Rate,
                Amount = i.Amount,
            }).ToList(),
        };

    private async Task<EmailTemplate?> FindEmailTemplateAsync()
    {
        var templateSetting = await _settingProvider.GetOrNullAsync(MyERPSettings.Selling.ProformaEmailTemplate);
        EmailTemplate? template = null;
        if (!string.IsNullOrWhiteSpace(templateSetting))
        {
            var templateRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<EmailTemplate, Guid>>();
            if (Guid.TryParse(templateSetting, out var templateId))
            {
                template = await templateRepo.FindAsync(templateId);
            }
            if (template == null)
            {
                var queryable = await templateRepo.GetQueryableAsync();
                template = queryable.FirstOrDefault(t => t.Name == templateSetting);
            }
        }

        return template;
    }

    private static Dictionary<string, string> GetEmailVariables(
        ProformaInvoice proforma, string? customer, string? salesOrderNumber)
    {
        var customerName = customer ?? string.Empty;
        var soNumber = salesOrderNumber ?? string.Empty;
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["doc.name"] = proforma.ProformaNumber,
            ["name"] = proforma.ProformaNumber,
            ["proforma_number"] = proforma.ProformaNumber,
            ["doc.sales_order"] = soNumber,
            ["sales_order"] = soNumber,
            ["sales_order_number"] = soNumber,
            ["doc.customer"] = customerName,
            ["doc.customer_name"] = customerName,
            ["customer_name"] = customerName,
            ["customer"] = customerName,
            ["doc.grand_total"] = proforma.GrandTotal.ToString("F2"),
            ["grand_total"] = proforma.GrandTotal.ToString("F2"),
        };
    }

    private async Task<ProformaInvoiceDto> MapToDtoAsync(ProformaInvoice entity)
    {
        string? customerName = null;
        string? soNumber = null;

        var customer = await _customerRepository.FindAsync(entity.CustomerId);
        if (customer != null) customerName = customer.Name;

        var so = await _salesOrderRepository.FindAsync(entity.SalesOrderId);
        if (so != null) soNumber = so.OrderNumber;

        return new ProformaInvoiceDto
        {
            Id = entity.Id,
            ProformaNumber = entity.ProformaNumber,
            ProformaDate = entity.ProformaDate,
            SalesOrderId = entity.SalesOrderId,
            SalesOrderNumber = soNumber,
            CustomerId = entity.CustomerId,
            CustomerName = customerName,
            BasedOn = entity.BasedOn,
            HideItemQty = entity.HideItemQty,
            CurrencyCode = entity.CurrencyCode,
            GrandTotal = entity.GrandTotal,
            TotalQty = entity.TotalQty,
            Status = entity.Status,
            ProformaPdfUrl = entity.ProformaPdfUrl,
            SentOn = entity.SentOn,
            EmailedTo = entity.EmailedTo,
            Items = entity.Items.Select(i => new ProformaInvoiceItemDto
            {
                Id = i.Id,
                SalesOrderItemId = i.SalesOrderItemId,
                ItemId = i.ItemId,
                ItemCode = i.ItemCode,
                ItemName = i.ItemName,
                Description = i.Description,
                Uom = i.Uom,
                Quantity = i.Quantity,
                Rate = i.Rate,
                Amount = i.Amount
            }).ToList()
        };
    }

    private async Task CheckSalesOrderReadPermissionAsync()
    {
        // Per ERPNext PR #62405 (commit e5455f7fef): check Sales Order read permission
        await AuthorizationService.CheckAsync(MyERPPermissions.SalesOrders.Default);
    }
}
