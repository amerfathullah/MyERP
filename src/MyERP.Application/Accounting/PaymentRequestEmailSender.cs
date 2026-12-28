using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Mail;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Localization;
using Volo.Abp.Authorization;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Emailing;

namespace MyERP.Accounting;

/// <summary>
/// Emails a customer how to pay a Payment Request: the bank details or the payment link, with the
/// invoice or order attached. ERPNext: payment_request.py <c>get_email_problem</c> / <c>send_email</c>.
/// </summary>
public class PaymentRequestEmailSender : ITransientDependency
{
    private readonly IEmailSender _emailSender;
    private readonly IRepository<BankAccount, Guid> _bankAccountRepository;
    private readonly IDocumentPrintAppService _printService;
    private readonly IStringLocalizer<MyERPResource> _l;
    private readonly ILogger<PaymentRequestEmailSender> _logger;

    public PaymentRequestEmailSender(
        IEmailSender emailSender,
        IRepository<BankAccount, Guid> bankAccountRepository,
        IDocumentPrintAppService printService,
        IStringLocalizer<MyERPResource> localizer,
        ILogger<PaymentRequestEmailSender> logger)
    {
        _emailSender = emailSender;
        _bankAccountRepository = bankAccountRepository;
        _printService = printService;
        _l = localizer;
        _logger = logger;
    }

    /// <summary>Sends the email. Returns the reason, for the user, when it did not go out.</summary>
    public async Task<string?> TrySendAsync(PaymentRequest request)
    {
        // Debug builds register a sender that drops every email
        if (_emailSender is NullEmailSender)
            return _l["PaymentRequestEmail:NoOutgoingAccount"];

        var recipients = (request.EmailTo ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (recipients.Length == 0 || recipients.Any(r => !MailAddress.TryCreate(r, out _)))
            return _l["PaymentRequestEmail:InvalidRecipient"];

        var usesGateway = !string.IsNullOrWhiteSpace(request.PaymentGateway);
        BankAccount? bankAccount = null;
        if (usesGateway)
        {
            if (!IsWebLink(request.PaymentUrl))
                return _l["PaymentRequestEmail:NoPaymentLink"];
        }
        else
        {
            bankAccount = request.BankAccountId.HasValue ? await _bankAccountRepository.FindAsync(request.BankAccountId.Value) : null;
            if (bankAccount == null)
                return _l["PaymentRequestEmail:NoBankAccount"];
            if (string.IsNullOrWhiteSpace(bankAccount.BankAccountNo) && string.IsNullOrWhiteSpace(bankAccount.Iban))
                return _l["PaymentRequestEmail:NoBankAccountNumber", bankAccount.AccountName];
        }

        if (string.IsNullOrWhiteSpace(request.Subject))
            return _l["PaymentRequestEmail:NoSubject"];
        if (string.IsNullOrWhiteSpace(request.Message))
            return _l["PaymentRequestEmail:NoMessage"];

        try
        {
            var arguments = new AdditionalEmailSendingArgs { Attachments = await GetAttachmentsAsync(request) };
            var body = BuildBody(request, bankAccount);
            foreach (var recipient in recipients)
            {
                await _emailSender.SendAsync(recipient, request.Subject, body, isBodyHtml: true, additionalEmailSendingArgs: arguments);
            }

            return null;
        }
        catch (AbpAuthorizationException)
        {
            return _l["PaymentRequestEmail:CannotReadReference", request.ReferenceNumber ?? request.ReferenceDoctype];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Payment request email failed for {PaymentRequestId}", request.Id);
            return _l["PaymentRequestEmail:SendFailed"];
        }
    }

    private async Task<List<EmailAttachment>> GetAttachmentsAsync(PaymentRequest request)
    {
        var print = request.ReferenceDoctype switch
        {
            "SalesInvoice" => await _printService.GetSalesInvoicePrintAsync(request.ReferenceId),
            "SalesOrder" => await _printService.GetSalesOrderPrintAsync(request.ReferenceId),
            _ => null
        };
        return print == null ? [] : [new EmailAttachment { Name = print.FileName, File = print.PdfBytes }];
    }

    private string BuildBody(PaymentRequest request, BankAccount? bankAccount)
    {
        var amount = $"{request.Currency} {request.OutstandingAmount.ToString("N2", CultureInfo.InvariantCulture)}";
        var document = $"{_l[request.ReferenceDoctype]} {request.ReferenceNumber}".Trim();

        var html = new StringBuilder();
        html.Append("<p>").Append(Encode(request.Message).Replace("\r\n", "\n").Replace("\n", "<br/>")).Append("</p>");

        if (bankAccount == null)
        {
            html.Append("<p>").Append(Encode(_l["PaymentRequestEmail:PayOnline", amount, document])).Append("</p>");
            html.Append("<p><a href=\"").Append(Encode(request.PaymentUrl)).Append("\">")
                .Append(Encode(_l["PaymentRequestEmail:MakePayment"])).Append("</a></p>");
        }
        else
        {
            html.Append("<p>").Append(Encode(_l["PaymentRequestEmail:PayByTransfer", amount, document])).Append("</p><ul>");
            foreach (var (label, value) in new[]
                     {
                         ("BankName", bankAccount.BankName),
                         ("AccountName", bankAccount.AccountName),
                         ("BankAccountNo", bankAccount.BankAccountNo),
                         ("Iban", bankAccount.Iban),
                         ("BranchCode", bankAccount.BranchCode),
                         ("SwiftCode", bankAccount.SwiftCode)
                     })
            {
                if (!string.IsNullOrWhiteSpace(value))
                    html.Append("<li>").Append(Encode(_l[label])).Append(": ").Append(Encode(value)).Append("</li>");
            }
            html.Append("</ul>");
            if (!string.IsNullOrWhiteSpace(request.ReferenceNumber))
                html.Append("<p>").Append(Encode(_l["PaymentRequestEmail:QuoteReference", request.ReferenceNumber])).Append("</p>");
        }

        return html.ToString();
    }

    private static bool IsWebLink(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    private static string Encode(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);
}
