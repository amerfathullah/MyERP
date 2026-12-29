using System;
using System.Linq;
using System.Net.Mail;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Sales.Entities;
using MyERP.Settings;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using QuestPDF.Infrastructure;
using Shouldly;
using Volo.Abp;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Entities;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Emailing;
using Volo.Abp.MultiTenancy;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP.Sales;

public class ProformaInvoiceEmailTests
{
    private const string Recipient = "buyer@example.com";
    private static readonly byte[] Pdf = [0x25, 0x50, 0x44, 0x46];

    private readonly IEmailSender _mail = Substitute.For<IEmailSender>();
    private readonly IDocumentPdfService _pdf = Substitute.For<IDocumentPdfService>();
    private readonly ISettingProvider _settings = Substitute.For<ISettingProvider>();
    private readonly IRepository<EmailTemplate, Guid> _templates = Substitute.For<IRepository<EmailTemplate, Guid>>();
    private readonly IRepository<ProformaInvoice, Guid> _proformas;
    private readonly Company _company = new(Guid.NewGuid(), "My Co");
    private readonly Customer _customer;
    private readonly SalesOrder _order;
    private readonly ProformaInvoice _proforma;
    private ProformaInvoicePdfData? _printed;

    public ProformaInvoiceEmailTests()
    {
        _customer = new Customer(Guid.NewGuid(), _company.Id, "Tom & <b>Co</b>");
        _order = new SalesOrder(Guid.NewGuid(), _company.Id, _customer.Id, "SO-1", new DateTime(2026, 12, 1));
        // Amount basis: 100 over 3 units gives a rate of 33.3333, and 3 x 33.3333 is not 100
        _proforma = new ProformaInvoice(Guid.NewGuid(), _company.Id, _order.Id, _customer.Id,
            new DateTime(2026, 12, 29), ProformaInvoiceBasis.Amount, "USD")
        {
            ProformaNumber = "PRO-1",
            HideItemQty = true,
        };
        _proforma.AddItem(Guid.NewGuid(), Guid.NewGuid(), "PUMP", "Pump", 3m, 33.3333m, "Nos", "First stage", 100m);
        _proforma.SetGrandTotal(108m);
        _proforma.Submit();

        _proformas = RepositoryWith(_proforma);
        _templates.GetQueryableAsync().Returns(Array.Empty<EmailTemplate>().AsQueryable());
        _pdf.GenerateProformaInvoicePdfAsync(Arg.Do<ProformaInvoicePdfData>(d => _printed = d)).Returns(Pdf);
    }

    private static IRepository<T, Guid> RepositoryWith<T>(T entity) where T : class, IEntity<Guid>
    {
        var repository = Substitute.For<IRepository<T, Guid>>();
        repository.GetAsync(entity.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(entity);
        repository.FindAsync(entity.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(entity);
        return repository;
    }

    private ProformaInvoiceAppService CreateService(IEmailSender? sender = null)
    {
        var companies = RepositoryWith(_company);
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        var mailer = new DocumentEmailService(sender ?? _mail, _templates, companies, _pdf) { LazyServiceProvider = lazy };
        lazy.LazyGetRequiredService<IRepository<Company, Guid>>().Returns(companies);
        lazy.LazyGetRequiredService<IRepository<EmailTemplate, Guid>>().Returns(_templates);
        lazy.LazyGetRequiredService<IDocumentPdfService>().Returns(_pdf);
        lazy.LazyGetRequiredService<DocumentEmailService>().Returns(mailer);
        return new ProformaInvoiceAppService(_proformas, RepositoryWith(_order), RepositoryWith(_customer),
            Substitute.For<IDocumentNumberGenerator>(), _settings)
        {
            LazyServiceProvider = lazy,
        };
    }

    private Task SendAsync(string recipients = Recipient, string? subject = null, string? message = null)
        => CreateService().SendEmailAsync(_proforma.Id,
            new SendProformaEmailDto { Recipients = recipients, Subject = subject, Message = message });

    private void UseTemplate(string subject, string body)
    {
        _settings.GetOrNullAsync(MyERPSettings.Selling.ProformaEmailTemplate).Returns("Proforma");
        _templates.GetQueryableAsync().Returns(
            new[] { new EmailTemplate(Guid.NewGuid(), "Proforma", subject, body) }.AsQueryable());
    }

    private (string To, string Subject, string Body, AdditionalEmailSendingArgs Args) Sent()
    {
        var a = _mail.ReceivedCalls().Single().GetArguments();
        a[3].ShouldBe(true);
        return ((string)a[0]!, (string)a[1]!, (string)a[2]!, a[4].ShouldBeOfType<AdditionalEmailSendingArgs>());
    }

    private void ShouldBeUnmarked()
    {
        _proforma.SentOn.ShouldBeNull();
        _proforma.EmailedTo.ShouldBeNull();
        _proformas.DidNotReceiveWithAnyArgs().UpdateAsync(default!);
    }

    [Fact]
    public async Task Send_AttachesTheProformaPdf_AndMarksItEmailed()
    {
        await SendAsync();

        var (to, subject, body, args) = Sent();
        to.ShouldBe(Recipient);
        subject.ShouldBe("Proforma Invoice PRO-1");
        body.ShouldBe("<p>Please find attached the proforma invoice PRO-1.</p>");
        var attachment = args.Attachments!.Single();
        attachment.Name.ShouldBe("PRO-1.pdf");
        attachment.File.ShouldBe(Pdf);
        _proforma.EmailedTo.ShouldBe(Recipient);
        _proforma.SentOn.ShouldNotBeNull();
        await _proformas.ReceivedWithAnyArgs(1).UpdateAsync(default!);
    }

    [Fact]
    public async Task Pdf_ShowsTheStoredAmountsOfTheProforma()
    {
        await SendAsync();

        var d = _printed.ShouldNotBeNull();
        d.CompanyName.ShouldBe("My Co");
        d.CustomerName.ShouldBe("Tom & <b>Co</b>");
        d.ProformaNumber.ShouldBe("PRO-1");
        d.SalesOrderNumber.ShouldBe("SO-1");
        d.Currency.ShouldBe("USD");
        d.HideItemQty.ShouldBeTrue();
        d.NetTotal.ShouldBe(100m);
        d.TaxesAndCharges.ShouldBe(8m);
        d.GrandTotal.ShouldBe(108m);
        var line = d.Items.Single();
        line.ItemName.ShouldBe("Pump");
        line.Description.ShouldBe("First stage");
        line.Amount.ShouldBe(100m);
    }

    [Fact]
    public async Task EveryRecipient_IsOnTheRealMessage()
    {
        var sender = new CapturingEmailSender();

        await CreateService(sender).SendEmailAsync(_proforma.Id,
            new SendProformaEmailDto { Recipients = " a@example.com, b@example.com,,c@example.com " });

        sender.To.ShouldBe(["a@example.com", "b@example.com", "c@example.com"]);
        sender.AttachmentName.ShouldBe("PRO-1.pdf");
        _proforma.EmailedTo.ShouldBe("a@example.com,b@example.com,c@example.com");
    }

    [Fact]
    public async Task FailedSend_IsShownToTheUser_AndLeavesTheProformaUnmarked()
    {
        _mail.SendAsync(default!, default, default, default, default).ThrowsAsyncForAnyArgs(new SmtpException("refused"));

        var error = await Should.ThrowAsync<BusinessException>(() => SendAsync());

        error.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        error.Data["detail"]!.ToString()!.ShouldContain(Recipient);
        ShouldBeUnmarked();
    }

    [Theory]
    [InlineData(" , ", MyERPDomainErrorCodes.RecipientEmailRequired)]
    [InlineData("a@example.com, not-an-address", MyERPDomainErrorCodes.ValidationFailed)]
    public async Task UnusableRecipients_SendNothing(string recipients, string code)
    {
        (await Should.ThrowAsync<BusinessException>(() => SendAsync(recipients))).Code.ShouldBe(code);

        _mail.ReceivedCalls().ShouldBeEmpty();
        ShouldBeUnmarked();
    }

    [Fact]
    public async Task CancelledProforma_IsNotSent()
    {
        _proforma.Cancel();

        await Should.ThrowAsync<BusinessException>(() => SendAsync());

        _mail.ReceivedCalls().ShouldBeEmpty();
        ShouldBeUnmarked();
    }

    [Fact]
    public async Task TypedMessage_IsEncoded()
    {
        await SendAsync(subject: "Deposit & terms", message: "Hi <script>x</script>\r\nPay 50% & confirm");

        Sent().Subject.ShouldBe("Deposit & terms");
        Sent().Body.ShouldBe("<p>Hi &lt;script&gt;x&lt;/script&gt;<br>Pay 50% &amp; confirm</p>");
    }

    [Fact]
    public async Task UnchangedTemplateText_KeepsItsHtml_WithEncodedValues()
    {
        UseTemplate("Proforma {{ doc.name }}", "<p>Dear {{ customer_name }},</p>\n<p>For {{ sales_order }}</p>");
        var content = await CreateService().GetEmailContentAsync(_proforma.Id);

        await SendAsync(subject: content.Subject, message: content.Message);

        Sent().Subject.ShouldBe("Proforma PRO-1");
        Sent().Body.ShouldBe("<p>Dear Tom &amp; &lt;b&gt;Co&lt;/b&gt;,</p>\n<p>For SO-1</p>");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PdfLayout_Renders(bool hideItemQty)
    {
        QuestPDF.Settings.License = LicenseType.Community;

        var bytes = await new DocumentPdfService().GenerateProformaInvoicePdfAsync(new ProformaInvoicePdfData
        {
            CompanyName = "My Co",
            CompanyAddress = "1 Jalan Satu, Kuala Lumpur",
            ProformaNumber = "PRO-1",
            ProformaDate = new DateTime(2026, 12, 29),
            SalesOrderNumber = "SO-1",
            CustomerName = "Acme",
            HideItemQty = hideItemQty,
            NetTotal = 100m,
            GrandTotal = 108m,
            Items = [new() { ItemName = "Pump", Description = "First stage", Quantity = 3m, Uom = "Nos", Rate = 33.3333m, Amount = 100m }],
        });

        bytes.Take(4).ShouldBe(Pdf);
    }

    private class CapturingEmailSender() : EmailSenderBase(
        Substitute.For<ICurrentTenant>(), Substitute.For<IEmailSenderConfiguration>(), Substitute.For<IBackgroundJobManager>())
    {
        public string[] To { get; private set; } = [];
        public string? AttachmentName { get; private set; }

        protected override Task NormalizeMailAsync(MailMessage mail)
        {
            mail.From = new MailAddress("noreply@example.com");
            return Task.CompletedTask;
        }

        protected override Task SendEmailAsync(MailMessage mail)
        {
            To = mail.To.Select(t => t.Address).ToArray();
            AttachmentName = mail.Attachments.Single().Name;
            return Task.CompletedTask;
        }
    }
}
