using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Mail;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;
using Volo.Abp;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Entities;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Emailing;
using Volo.Abp.MultiTenancy;
using Xunit;

namespace MyERP.Core;

public class DocumentEmailTests
{
    private const string Recipient = "party@example.com";
    private const string Copy = "copy@example.com";
    private static readonly byte[] Pdf = [0x25, 0x50, 0x44, 0x46];
    private static readonly DateTime Today = new(2026, 12, 29);

    private readonly IEmailSender _mail = Substitute.For<IEmailSender>();
    private readonly IDocumentPdfService _pdf = Substitute.For<IDocumentPdfService>();
    private readonly IAbpLazyServiceProvider _lazy = Substitute.For<IAbpLazyServiceProvider>();
    private readonly Company _company = new(Guid.NewGuid(), "My Co");
    private readonly Customer _customer;
    private readonly SalesInvoice _invoice;
    private readonly Quotation _quotation;
    private readonly DeliveryNote _deliveryNote;
    private readonly SalesOrder _salesOrder;
    private readonly PurchaseOrder _purchaseOrder;

    public DocumentEmailTests()
    {
        var item = Guid.NewGuid();
        _customer = new Customer(Guid.NewGuid(), _company.Id, "Acme");
        var supplier = new Supplier(Guid.NewGuid(), _company.Id, "Vendor");

        _invoice = new SalesInvoice(Guid.NewGuid(), _company.Id, _customer.Id, "SI-1", Today);
        _invoice.AddItem(item, "Pump", 2m, 10m, 0m);
        _quotation = new Quotation(Guid.NewGuid(), _company.Id, _customer.Id, "QT-1", Today);
        _quotation.AddItem(item, "Pump", 2m, 10m, 0m);
        _deliveryNote = new DeliveryNote(Guid.NewGuid(), _company.Id, _customer.Id, Guid.NewGuid(), "DN-1", Today);
        _deliveryNote.AddItem(item, "Pump", 2m, 10m, 0m);
        _salesOrder = new SalesOrder(Guid.NewGuid(), _company.Id, _customer.Id, "SO-1", Today);
        _salesOrder.AddItem(item, "Pump", 2m, 10m, 0m);
        _purchaseOrder = new PurchaseOrder(Guid.NewGuid(), _company.Id, supplier.Id, "PO-1", Today);
        _purchaseOrder.AddItem(item, "Pump", 2m, 10m, 0m);

        // Each generator answers only for a document that has its number and its lines
        _pdf.GenerateSalesInvoicePdfAsync(Arg.Is<SalesInvoicePdfData>(d => d.InvoiceNumber == "SI-1" && d.Items.Count == 1)).Returns(Pdf);
        _pdf.GenerateQuotationPdfAsync(Arg.Is<QuotationPdfData>(d => d.QuotationNumber == "QT-1" && d.Items.Count == 1)).Returns(Pdf);
        _pdf.GenerateDeliveryNotePdfAsync(Arg.Is<DeliveryNotePdfData>(d => d.DeliveryNumber == "DN-1" && d.Items.Count == 1)).Returns(Pdf);
        _pdf.GenerateSalesOrderPdfAsync(Arg.Is<SalesOrderPdfData>(d => d.OrderNumber == "SO-1" && d.CustomerName == "Acme" && d.GrandTotal == 20m && d.Items.Count == 1)).Returns(Pdf);
        _pdf.GeneratePurchaseOrderPdfAsync(Arg.Is<PurchaseOrderPdfData>(d => d.OrderNumber == "PO-1" && d.SupplierName == "Vendor" && d.GrandTotal == 20m && d.Items.Count == 1)).Returns(Pdf);

        Provide(_salesOrder);
        Provide(_purchaseOrder);
        Provide(supplier);
        Provide(_customer);
        Provide(_company);
    }

    private static IRepository<T, Guid> RepositoryWith<T>(T entity) where T : class, IEntity<Guid>
    {
        var repository = Substitute.For<IRepository<T, Guid>>();
        repository.GetAsync(entity.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(entity);
        return repository;
    }

    private void Provide<T>(T entity) where T : class, IEntity<Guid>
    {
        var repository = RepositoryWith(entity);
        _lazy.LazyGetRequiredService<IRepository<T, Guid>>().Returns(repository);
    }

    private DocumentEmailService CreateEmailService(IEmailSender? sender = null)
    {
        var templates = Substitute.For<IRepository<EmailTemplate, Guid>>();
        templates.GetQueryableAsync().Returns(Array.Empty<EmailTemplate>().AsQueryable());
        return new DocumentEmailService(sender ?? _mail, templates, Substitute.For<IRepository<Company, Guid>>(), _pdf)
        {
            LazyServiceProvider = _lazy,
        };
    }

    private Task SendAsync(string documentType, bool attachPdf = true)
    {
        var service = new DocumentEmailAppService(CreateEmailService(), _pdf, RepositoryWith(_invoice),
            RepositoryWith(_quotation), RepositoryWith(_deliveryNote), RepositoryWith(_customer), RepositoryWith(_company))
        {
            LazyServiceProvider = _lazy,
        };
        string[] cc = [Copy];

        return documentType switch
        {
            "SalesInvoice" => service.SendSalesInvoiceEmailAsync(new() { InvoiceId = _invoice.Id, RecipientEmail = Recipient, CcEmails = cc, AttachPdf = attachPdf }),
            "Quotation" => service.SendQuotationEmailAsync(new() { QuotationId = _quotation.Id, RecipientEmail = Recipient, CcEmails = cc, AttachPdf = attachPdf }),
            "DeliveryNote" => service.SendDeliveryNoteEmailAsync(new() { DocumentId = _deliveryNote.Id, RecipientEmail = Recipient, CcEmails = cc, AttachPdf = attachPdf }),
            "SalesOrder" => service.SendSalesOrderEmailAsync(new() { DocumentId = _salesOrder.Id, RecipientEmail = Recipient, CcEmails = cc, AttachPdf = attachPdf }),
            "PurchaseOrder" => service.SendPurchaseOrderEmailAsync(new() { DocumentId = _purchaseOrder.Id, RecipientEmail = Recipient, CcEmails = cc, AttachPdf = attachPdf }),
            "Statement" => service.SendStatementEmailAsync(new() { CompanyId = _company.Id, CustomerId = _customer.Id, FromDate = Today, ToDate = Today, RecipientEmail = Recipient, CcEmails = cc }),
            _ => throw new ArgumentOutOfRangeException(nameof(documentType)),
        };
    }

    private AdditionalEmailSendingArgs SentArgs()
    {
        var arguments = _mail.ReceivedCalls().Single().GetArguments();
        arguments[0].ShouldBe(Recipient);
        return arguments[4].ShouldBeOfType<AdditionalEmailSendingArgs>();
    }

    private void RefuseMail(string? to = null)
        => _mail.SendAsync(to ?? Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<AdditionalEmailSendingArgs>())
            .ThrowsAsync(new SmtpException("refused"));

    [Theory]
    [InlineData("SalesInvoice", "SI-1.pdf")]
    [InlineData("Quotation", "QT-1.pdf")]
    [InlineData("DeliveryNote", "DN-1.pdf")]
    [InlineData("SalesOrder", "SO-1.pdf")]
    [InlineData("PurchaseOrder", "PO-1.pdf")]
    public async Task PdfFileNameAndCopies_ReachTheMailSender(string documentType, string fileName)
    {
        await SendAsync(documentType);

        var args = SentArgs();
        args.CC.ShouldBe([Copy]);
        var attachment = args.Attachments!.Single();
        attachment.Name.ShouldBe(fileName);
        attachment.File.ShouldBe(Pdf);
    }

    [Theory]
    [InlineData("SalesInvoice")]
    [InlineData("Quotation")]
    [InlineData("DeliveryNote")]
    [InlineData("SalesOrder")]
    [InlineData("PurchaseOrder")]
    public async Task NoPdfRequested_SendsNoAttachment(string documentType)
    {
        await SendAsync(documentType, attachPdf: false);

        SentArgs().Attachments.ShouldBeNull();
    }

    [Theory]
    [InlineData("SalesInvoice")]
    [InlineData("Quotation")]
    [InlineData("DeliveryNote")]
    [InlineData("SalesOrder")]
    [InlineData("PurchaseOrder")]
    [InlineData("Statement")]
    public async Task FailedSend_IsShownToTheUser(string documentType)
    {
        RefuseMail();

        var error = await Should.ThrowAsync<BusinessException>(() => SendAsync(documentType));

        error.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        error.Data["detail"]!.ToString()!.ShouldContain(Recipient);
    }

    [Fact]
    public async Task PaymentReminder_PassesCopiesOn_AndReportsAFailedSend()
    {
        var input = new DomainServices.SendPaymentReminderInput { RecipientEmail = Recipient, CcEmails = [Copy] };

        (await CreateEmailService().SendPaymentReminderAsync(input)).ShouldBeTrue();
        SentArgs().CC.ShouldBe([Copy]);

        RefuseMail();
        (await CreateEmailService().SendPaymentReminderAsync(input)).ShouldBeFalse();
    }

    [Fact]
    public async Task CustomEmail_PassesTheAttachmentOn()
    {
        (await CreateEmailService().SendCustomEmailAsync(Recipient, "Hello", "Body", Pdf, "Letter.pdf")).ShouldBeTrue();

        var attachment = SentArgs().Attachments!.Single();
        attachment.Name.ShouldBe("Letter.pdf");
        attachment.File.ShouldBe(Pdf);
    }

    [Fact]
    public async Task AbpPutsThePdfAndCopiesOnTheRealMessage()
    {
        var sender = new CapturingEmailSender();

        (await CreateEmailService(sender).SendCustomEmailAsync(Recipient, "Hello", "Body", Pdf, "Letter.pdf", [Copy])).ShouldBeTrue();

        sender.Copies.ShouldBe([Copy]);
        sender.AttachmentName.ShouldBe("Letter.pdf");
        sender.AttachmentBytes.ShouldBe(Pdf);
    }

    [Fact]
    public async Task Digest_NamesTheRecipientsThatFailed_AndIsNotMarkedSent()
    {
        var settings = new EmailDigestSettings(Guid.NewGuid(), _company.Id)
        {
            Recipients = "ok@example.com, bad@example.com",
            IncludeOpenSalesOrders = false,
            IncludeOverdueInvoices = false,
            IncludeLowStockItems = false,
        };
        var settingsRepository = Substitute.For<IRepository<EmailDigestSettings, Guid>>();
        settingsRepository.GetQueryableAsync().Returns(new[] { settings }.AsQueryable());
        var service = new EmailDigestAppService(settingsRepository, Substitute.For<IRepository<SalesOrder, Guid>>(),
            Substitute.For<IRepository<SalesInvoice, Guid>>(), Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<Bin, Guid>>(), CreateEmailService());
        RefuseMail("bad@example.com");

        var error = await Should.ThrowAsync<BusinessException>(() => service.SendNowAsync(new() { CompanyId = _company.Id }));

        error.Data["detail"]!.ToString()!.ShouldContain("bad@example.com");
        error.Data["detail"]!.ToString()!.ShouldNotContain("ok@example.com");
        settings.LastSentAt.ShouldBeNull();
    }

    private class CapturingEmailSender() : EmailSenderBase(
        Substitute.For<ICurrentTenant>(), Substitute.For<IEmailSenderConfiguration>(), Substitute.For<IBackgroundJobManager>())
    {
        public List<string> Copies { get; private set; } = [];
        public string? AttachmentName { get; private set; }
        public byte[]? AttachmentBytes { get; private set; }

        protected override Task NormalizeMailAsync(MailMessage mail)
        {
            mail.From = new MailAddress("noreply@example.com");
            return Task.CompletedTask;
        }

        protected override async Task SendEmailAsync(MailMessage mail)
        {
            Copies = mail.CC.Select(c => c.Address).ToList();
            var attachment = mail.Attachments.Single();
            AttachmentName = attachment.Name;
            using var buffer = new MemoryStream();
            await attachment.ContentStream.CopyToAsync(buffer);
            AttachmentBytes = buffer.ToArray();
        }
    }
}
