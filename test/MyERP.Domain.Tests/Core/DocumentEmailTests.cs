using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Mail;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using MyERP.Sales.BackgroundJobs;
using Microsoft.Extensions.Logging.Abstractions;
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
        _customer = new Customer(Guid.NewGuid(), _company.Id, "Acme") { Email = Recipient };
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

        // One posted invoice of 20 before the statement period and one of 30 inside it
        _pdf.GenerateStatementPdfAsync(Arg.Is<StatementPdfData>(d => d.CompanyName == "My Co" && d.CustomerName == "Acme"
            && d.OpeningBalance == 20m && d.TotalDebit == 30m && d.TotalCredit == 0m && d.ClosingBalance == 50m
            && d.Entries.Single().DocumentNumber == "SI-NEW" && d.Entries.Single().Balance == 50m)).Returns(Pdf);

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

    private DocumentEmailService CreateEmailService(IEmailSender? sender = null, EmailTemplate? template = null)
    {
        var templates = Substitute.For<IRepository<EmailTemplate, Guid>>();
        templates.GetQueryableAsync().Returns((template == null ? [] : new[] { template }).AsQueryable());
        return new DocumentEmailService(sender ?? _mail, templates, Substitute.For<IRepository<Company, Guid>>(), _pdf)
        {
            LazyServiceProvider = _lazy,
        };
    }

    private StatementEmailSender CreateStatementSender(EmailTemplate? template = null)
    {
        var invoices = Substitute.For<IRepository<SalesInvoice, Guid>>();
        invoices.GetQueryableAsync().Returns(StatementInvoices());
        return new StatementEmailSender(invoices, NoPayments(), CreateEmailService(template: template));
    }

    private IQueryable<SalesInvoice> StatementInvoices()
        => new[] { PostedInvoice("SI-OLD", Today.AddMonths(-2), 20m), PostedInvoice("SI-NEW", Today, 30m) }.AsQueryable();

    private SalesInvoice PostedInvoice(string number, DateTime date, decimal amount)
    {
        var invoice = new SalesInvoice(Guid.NewGuid(), _company.Id, _customer.Id, number, date);
        invoice.AddItem(Guid.NewGuid(), "Pump", 1m, amount, 0m);
        invoice.Submit();
        invoice.Post();
        return invoice;
    }

    private static IRepository<PaymentEntry, Guid> NoPayments()
    {
        var payments = Substitute.For<IRepository<PaymentEntry, Guid>>();
        payments.WithDetailsAsync(Arg.Any<System.Linq.Expressions.Expression<Func<PaymentEntry, object>>[]>())
            .Returns(Array.Empty<PaymentEntry>().AsQueryable());
        return payments;
    }

    private Task SendAsync(string documentType, bool attachPdf = true)
    {
        var service = new DocumentEmailAppService(CreateEmailService(), _pdf, RepositoryWith(_invoice),
            RepositoryWith(_quotation), RepositoryWith(_deliveryNote), RepositoryWith(_customer), RepositoryWith(_company))
        {
            LazyServiceProvider = _lazy,
        };
        var statementSender = CreateStatementSender();
        _lazy.LazyGetRequiredService<StatementEmailSender>().Returns(statementSender);
        string[] cc = [Copy];

        return documentType switch
        {
            "SalesInvoice" => service.SendSalesInvoiceEmailAsync(new() { InvoiceId = _invoice.Id, RecipientEmail = Recipient, CcEmails = cc, AttachPdf = attachPdf }),
            "Quotation" => service.SendQuotationEmailAsync(new() { QuotationId = _quotation.Id, RecipientEmail = Recipient, CcEmails = cc, AttachPdf = attachPdf }),
            "DeliveryNote" => service.SendDeliveryNoteEmailAsync(new() { DocumentId = _deliveryNote.Id, RecipientEmail = Recipient, CcEmails = cc, AttachPdf = attachPdf }),
            "SalesOrder" => service.SendSalesOrderEmailAsync(new() { DocumentId = _salesOrder.Id, RecipientEmail = Recipient, CcEmails = cc, AttachPdf = attachPdf }),
            "PurchaseOrder" => service.SendPurchaseOrderEmailAsync(new() { DocumentId = _purchaseOrder.Id, RecipientEmail = Recipient, CcEmails = cc, AttachPdf = attachPdf }),
            "Statement" => service.SendStatementEmailAsync(new() { CompanyId = _company.Id, CustomerId = _customer.Id, FromDate = Today, ToDate = Today, RecipientEmail = Recipient, CcEmails = cc, AttachPdf = attachPdf }),
            _ => throw new ArgumentOutOfRangeException(nameof(documentType)),
        };
    }

    private AdditionalEmailSendingArgs SentArgs()
    {
        var arguments = _mail.ReceivedCalls().Single().GetArguments();
        arguments[0].ShouldBe(Recipient);
        return arguments[4].ShouldBeOfType<AdditionalEmailSendingArgs>();
    }

    private (string Subject, string Body) SentText()
    {
        var arguments = _mail.ReceivedCalls().Single().GetArguments();
        return ((string)arguments[1]!, (string)arguments[2]!);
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
    [InlineData("Statement", "Statement of Accounts - Acme.pdf")]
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
    [InlineData("Statement")]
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

    [Theory]
    [InlineData(true, "Please find attached your Statement of Accounts from 29/12/2026 to 29/12/2026")]
    [InlineData(false, "This is a summary of your Statement of Accounts from 29/12/2026 to 29/12/2026")]
    public async Task Statement_IsWordedAsAStatement(bool attachPdf, string wording)
    {
        await SendAsync("Statement", attachPdf);

        var (subject, body) = SentText();
        subject.ShouldBe("Statement of Accounts for Acme");
        body.ShouldContain(wording);
        body.ShouldContain("MYR 50.00");
        body.ShouldNotContain("{{");
    }

    [Fact]
    public async Task Statement_UsesTheStatementTemplate_NotTheInvoiceOne()
    {
        var template = new EmailTemplate(Guid.NewGuid(), "Mine", "Balance {{ closing_balance }}", "Opening {{ opening_balance }}") { DocumentType = "StatementOfAccounts" };
        await CreateStatementSender(template).SendAsync(_company, _customer, Today, Today, Recipient);
        SentText().ShouldBe(("Balance MYR 50.00", "Opening MYR 20.00"));

        _mail.ClearReceivedCalls();
        template.DocumentType = "SalesInvoice";
        await CreateStatementSender(template).SendAsync(_company, _customer, Today, Today, Recipient);
        SentText().Subject.ShouldBe("Statement of Accounts for Acme");
    }

    [Fact]
    public async Task Statement_FileNameDropsCharactersMailClientsRefuse()
    {
        var customer = new Customer(_customer.Id, _company.Id, "A/B: Trading");

        // Not matched by the generator above, so give this one its own answer
        _pdf.GenerateStatementPdfAsync(Arg.Is<StatementPdfData>(d => d.CustomerName == "A/B: Trading")).Returns(Pdf);
        await CreateStatementSender().SendAsync(_company, customer, Today, Today, Recipient);

        SentArgs().Attachments!.Single().Name.ShouldBe("Statement of Accounts - A_B_ Trading.pdf");
    }

    [Fact]
    public async Task ScheduledStatement_CoversTheLastMonth_AndCarriesThePdf()
    {
        var customers = Substitute.For<IRepository<Customer, Guid>>();
        customers.GetAsync(_customer.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(_customer);
        customers.GetQueryableAsync().Returns(new[] { _customer }.AsQueryable());
        _customer.Email = Recipient;
        _customer.SetStatementSchedule(StatementFrequency.Monthly, Today);
        var companies = Substitute.For<IRepository<Company, Guid>>();
        companies.FindAsync(_company.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(_company);
        var invoices = Substitute.For<IRepository<SalesInvoice, Guid>>();
        invoices.GetQueryableAsync().Returns(StatementInvoices());
        var job = new StatementAutoEmailJob(customers, invoices, companies, CreateStatementSender(),
            Substitute.For<Volo.Abp.Uow.IUnitOfWorkManager>(), NullLogger<StatementAutoEmailJob>.Instance);

        await job.ExecuteAsync(new() { CompanyId = _company.Id, AsOfDate = Today });

        SentText().Subject.ShouldBe("Statement of Accounts for Acme");
        SentText().Body.ShouldContain("from 29/11/2026 to 29/12/2026");
        SentArgs().Attachments!.Single().File.ShouldBe(Pdf);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(200)] // runs over several pages
    public async Task StatementPdf_Renders(int entryCount)
    {
        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;

        var pdf = await new DocumentPdfService().GenerateStatementPdfAsync(new StatementPdfData
        {
            CompanyName = "My Co",
            CustomerName = "Acme",
            FromDate = Today,
            ToDate = Today,
            Entries = Enumerable.Range(1, entryCount)
                .Select(i => new StatementPdfEntry { Date = Today, DocumentType = "Sales Invoice", DocumentNumber = $"SI-{i}", Debit = i, Balance = i })
                .ToList(),
        });

        pdf.Take(4).ShouldBe(Pdf);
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
