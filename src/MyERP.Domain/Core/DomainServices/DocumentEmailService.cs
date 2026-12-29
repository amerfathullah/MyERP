using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MyERP.Core.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;
using Volo.Abp.Emailing;

namespace MyERP.Core.DomainServices;

/// <summary>
/// Document Email Service — sends transactional emails with PDF attachments.
/// Implements ERPNext's "Send Email" functionality on document detail views.
/// 
/// Workflow:
/// 1. User clicks "Send Email" on submitted SI/PO/Quotation
/// 2. System loads the email template for that document type
/// 3. Variables are substituted from document data
/// 4. PDF is generated from the document
/// 5. Email sent with PDF attachment
/// 
/// Also used by automated notifications:
/// - Invoice submitted → email to customer
/// - PO submitted → email to supplier
/// - Overdue invoice → payment reminder
/// - Quotation → email to prospect/customer
/// </summary>
public class DocumentEmailService : DomainService
{
    private readonly IEmailSender _emailSender;
    private readonly IRepository<EmailTemplate, Guid> _templateRepository;
    private readonly IRepository<Company, Guid> _companyRepository;
    private readonly IDocumentPdfService _pdfService;

    public DocumentEmailService(
        IEmailSender emailSender,
        IRepository<EmailTemplate, Guid> templateRepository,
        IRepository<Company, Guid> companyRepository,
        IDocumentPdfService pdfService)
    {
        _emailSender = emailSender;
        _templateRepository = templateRepository;
        _companyRepository = companyRepository;
        _pdfService = pdfService;
    }

    /// <summary>
    /// Send a Sales Invoice email to the customer with PDF attachment.
    /// </summary>
    /// <returns>False when the mail server refused the message.</returns>
    public async Task<bool> SendSalesInvoiceEmailAsync(SendDocumentEmailInput input)
    {
        var template = await ResolveTemplateAsync("SalesInvoice", input.TemplateId);

        var subject = SubstituteVariables(template.Subject, input.Variables);
        var body = SubstituteVariables(template.Body, input.Variables);

        // Generate PDF attachment
        byte[]? pdfBytes = null;
        string? attachmentName = null;
        if (input.AttachPdf && input.PdfData != null)
        {
            pdfBytes = await _pdfService.GenerateSalesInvoicePdfAsync(input.PdfData);
            attachmentName = PdfFileName(input.PdfData.InvoiceNumber, "Invoice");
        }

        return await SendEmailAsync(input.RecipientEmail, subject, body, pdfBytes, attachmentName, input.CcEmails);
    }

    /// <summary>
    /// Send a Purchase Order email to the supplier.
    /// </summary>
    /// <returns>False when the mail server refused the message.</returns>
    public async Task<bool> SendPurchaseOrderEmailAsync(SendPurchaseOrderEmailInput input)
    {
        var template = await ResolveTemplateAsync("PurchaseOrder", input.TemplateId);

        var subject = SubstituteVariables(template.Subject, input.Variables);
        var body = SubstituteVariables(template.Body, input.Variables);

        byte[]? pdfBytes = null;
        string? attachmentName = null;
        if (input.AttachPdf && input.PdfData != null)
        {
            pdfBytes = await _pdfService.GeneratePurchaseOrderPdfAsync(input.PdfData);
            attachmentName = PdfFileName(input.PdfData.OrderNumber, "PurchaseOrder");
        }

        return await SendEmailAsync(input.RecipientEmail, subject, body, pdfBytes, attachmentName, input.CcEmails);
    }

    /// <summary>
    /// Send a Sales Order confirmation email to the customer.
    /// </summary>
    /// <returns>False when the mail server refused the message.</returns>
    public async Task<bool> SendSalesOrderEmailAsync(SendSalesOrderEmailInput input)
    {
        var template = await ResolveTemplateAsync("SalesOrder", input.TemplateId);

        var subject = SubstituteVariables(template.Subject, input.Variables);
        var body = SubstituteVariables(template.Body, input.Variables);

        byte[]? pdfBytes = null;
        string? attachmentName = null;
        if (input.AttachPdf && input.PdfData != null)
        {
            pdfBytes = await _pdfService.GenerateSalesOrderPdfAsync(input.PdfData);
            attachmentName = PdfFileName(input.PdfData.OrderNumber, "SalesOrder");
        }

        return await SendEmailAsync(input.RecipientEmail, subject, body, pdfBytes, attachmentName, input.CcEmails);
    }

    /// <summary>
    /// Send a Quotation email to the customer/prospect.
    /// </summary>
    /// <returns>False when the mail server refused the message.</returns>
    public async Task<bool> SendQuotationEmailAsync(SendQuotationEmailInput input)
    {
        var template = await ResolveTemplateAsync("Quotation", input.TemplateId);

        var subject = SubstituteVariables(template.Subject, input.Variables);
        var body = SubstituteVariables(template.Body, input.Variables);

        byte[]? pdfBytes = null;
        string? attachmentName = null;
        if (input.AttachPdf && input.PdfData != null)
        {
            pdfBytes = await _pdfService.GenerateQuotationPdfAsync(input.PdfData);
            attachmentName = PdfFileName(input.PdfData.QuotationNumber, "Quotation");
        }

        return await SendEmailAsync(input.RecipientEmail, subject, body, pdfBytes, attachmentName, input.CcEmails);
    }

    /// <summary>
    /// Send a Delivery Note email to the customer.
    /// </summary>
    /// <returns>False when the mail server refused the message.</returns>
    public async Task<bool> SendDeliveryNoteEmailAsync(SendDeliveryNoteEmailInput input)
    {
        var template = await ResolveTemplateAsync("DeliveryNote", input.TemplateId);

        var subject = SubstituteVariables(template.Subject, input.Variables);
        var body = SubstituteVariables(template.Body, input.Variables);

        byte[]? pdfBytes = null;
        string? attachmentName = null;
        if (input.AttachPdf && input.PdfData != null)
        {
            pdfBytes = await _pdfService.GenerateDeliveryNotePdfAsync(input.PdfData);
            attachmentName = PdfFileName(input.PdfData.DeliveryNumber, "DeliveryNote");
        }

        return await SendEmailAsync(input.RecipientEmail, subject, body, pdfBytes, attachmentName, input.CcEmails);
    }

    /// <summary>
    /// Send a Statement of Accounts to a customer, with the PDF when <see cref="SendStatementEmailInput.PdfData"/> is set.
    /// </summary>
    /// <returns>False when the mail server refused the message.</returns>
    public async Task<bool> SendStatementEmailAsync(SendStatementEmailInput input)
    {
        // Wording per ERPNext process_statement_of_accounts, used until the user adds a template
        var intro = input.PdfData != null ? "Please find attached your" : "This is a summary of your";
        var fallback = new EmailTemplate(Guid.Empty,
            "Default Statement of Accounts Template",
            "Statement of Accounts for {{ party_name }}",
            $"<p>Dear {{{{ party_name }}}},</p><p>{intro} Statement of Accounts from {{{{ from_date }}}} to {{{{ to_date }}}}.</p>" +
            "<p>Closing balance: <strong>{{ closing_balance }}</strong></p><p>Best regards,<br/>{{ company_name }}</p>");
        var template = await ResolveTemplateAsync("StatementOfAccounts", null, fallback);

        var subject = SubstituteVariables(template.Subject, input.Variables);
        var body = SubstituteVariables(template.Body, input.Variables);

        byte[]? pdfBytes = null;
        string? attachmentName = null;
        if (input.PdfData != null)
        {
            pdfBytes = await _pdfService.GenerateStatementPdfAsync(input.PdfData);
            // Party names may hold characters that mail clients refuse in a file name
            var party = string.Join("_", input.PdfData.CustomerName.Split('\\', '/', ':', '*', '?', '"', '<', '>', '|', '\r', '\n'));
            attachmentName = PdfFileName($"Statement of Accounts - {party}", "Statement of Accounts");
        }

        return await SendEmailAsync(input.RecipientEmail, subject, body, pdfBytes, attachmentName, input.CcEmails);
    }

    /// <summary>
    /// Send a payment reminder email for overdue invoices.
    /// </summary>
    /// <returns>False when the mail server refused the message.</returns>
    public async Task<bool> SendPaymentReminderAsync(SendPaymentReminderInput input)
    {
        var template = await ResolveTemplateAsync("PaymentReminder", input.TemplateId);

        var subject = SubstituteVariables(template.Subject, input.Variables);
        var body = SubstituteVariables(template.Body, input.Variables);

        return await SendEmailAsync(input.RecipientEmail, subject, body, ccEmails: input.CcEmails);
    }

    /// <summary>
    /// Send a generic document email with custom subject/body (no template).
    /// </summary>
    /// <returns>False when the mail server refused the message.</returns>
    public async Task<bool> SendCustomEmailAsync(string recipientEmail, string subject, string body,
        byte[]? attachment = null, string? attachmentName = null, string[]? ccEmails = null)
    {
        return await SendEmailAsync(recipientEmail, subject, body, attachment, attachmentName, ccEmails);
    }

    private async Task<EmailTemplate> ResolveTemplateAsync(string documentType, Guid? templateId, EmailTemplate? fallback = null)
    {
        if (templateId.HasValue)
        {
            return await _templateRepository.GetAsync(templateId.Value);
        }

        // Find default template for document type
        var query = await _templateRepository.GetQueryableAsync();
        var template = query
            .Where(t => t.DocumentType == documentType && t.IsEnabled)
            .OrderByDescending(t => t.CreationTime)
            .FirstOrDefault();

        if (template == null)
        {
            // Return a fallback template
            return fallback ?? new EmailTemplate(Guid.Empty,
                $"Default {documentType} Template",
                $"{{{{ company_name }}}} - {documentType} {{{{ document_number }}}}",
                $"<p>Dear {{{{ party_name }}}},</p><p>Please find attached the {documentType}.</p><p>Best regards,<br/>{{{{ company_name }}}}</p>")
            { DocumentType = documentType };
        }

        return template;
    }

    /// <summary>
    /// Substitute {{ variable_name }} patterns in text with actual values.
    /// Uses a simple regex-free approach for security (no eval/injection risk).
    /// </summary>
    private static string SubstituteVariables(string text, Dictionary<string, string> variables)
    {
        if (string.IsNullOrEmpty(text) || variables == null) return text ?? "";

        foreach (var kvp in variables)
        {
            text = text.Replace($"{{{{ {kvp.Key} }}}}", kvp.Value);
            text = text.Replace($"{{{{{kvp.Key}}}}}", kvp.Value);
        }
        return text;
    }

    private static string PdfFileName(string documentNumber, string fallback)
        => $"{(string.IsNullOrWhiteSpace(documentNumber) ? fallback : documentNumber)}.pdf";

    private async Task<bool> SendEmailAsync(string recipientEmail, string subject, string body,
        byte[]? attachment = null, string? attachmentName = null, string[]? ccEmails = null)
    {
        if (string.IsNullOrWhiteSpace(recipientEmail))
            throw new BusinessException(MyERPDomainErrorCodes.RecipientEmailRequired)
                .WithData("reason", "Recipient email address is required");

        try
        {
            var additionalArgs = new AdditionalEmailSendingArgs();
            if (ccEmails is { Length: > 0 })
                additionalArgs.CC = ccEmails.ToList();
            if (attachment is { Length: > 0 })
                additionalArgs.Attachments = [new EmailAttachment { Name = attachmentName ?? "Document.pdf", File = attachment }];

            await _emailSender.SendAsync(
                to: recipientEmail,
                subject: subject,
                body: body,
                isBodyHtml: true,
                additionalEmailSendingArgs: additionalArgs);

            return true;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to send email to {Recipient}: {Subject}", recipientEmail, subject);
            // Soft failure: the caller decides whether to tell the user or carry on
            return false;
        }
    }
}

// --- Input DTOs ---

public class SendDocumentEmailInput
{
    public string RecipientEmail { get; set; } = "";
    public string[]? CcEmails { get; set; }
    public Guid? TemplateId { get; set; }
    public Dictionary<string, string> Variables { get; set; } = new();
    public bool AttachPdf { get; set; } = true;
    public SalesInvoicePdfData? PdfData { get; set; }
}

public class SendPurchaseOrderEmailInput
{
    public string RecipientEmail { get; set; } = "";
    public string[]? CcEmails { get; set; }
    public Guid? TemplateId { get; set; }
    public Dictionary<string, string> Variables { get; set; } = new();
    public bool AttachPdf { get; set; } = true;
    public PurchaseOrderPdfData? PdfData { get; set; }
}

public class SendQuotationEmailInput
{
    public string RecipientEmail { get; set; } = "";
    public string[]? CcEmails { get; set; }
    public Guid? TemplateId { get; set; }
    public Dictionary<string, string> Variables { get; set; } = new();
    public bool AttachPdf { get; set; } = true;
    public QuotationPdfData? PdfData { get; set; }
}

public class SendSalesOrderEmailInput
{
    public string RecipientEmail { get; set; } = "";
    public string[]? CcEmails { get; set; }
    public Guid? TemplateId { get; set; }
    public Dictionary<string, string> Variables { get; set; } = new();
    public bool AttachPdf { get; set; } = true;
    public SalesOrderPdfData? PdfData { get; set; }
}

public class SendDeliveryNoteEmailInput
{
    public string RecipientEmail { get; set; } = "";
    public string[]? CcEmails { get; set; }
    public Guid? TemplateId { get; set; }
    public Dictionary<string, string> Variables { get; set; } = new();
    public bool AttachPdf { get; set; } = true;
    public DeliveryNotePdfData? PdfData { get; set; }
}

public class SendStatementEmailInput
{
    public string RecipientEmail { get; set; } = "";
    public string[]? CcEmails { get; set; }
    public Dictionary<string, string> Variables { get; set; } = new();
    /// <summary>Null sends the email without a PDF.</summary>
    public StatementPdfData? PdfData { get; set; }
}

public class SendPaymentReminderInput
{
    public string RecipientEmail { get; set; } = "";
    public string[]? CcEmails { get; set; }
    public Guid? TemplateId { get; set; }
    public Dictionary<string, string> Variables { get; set; } = new();
}
