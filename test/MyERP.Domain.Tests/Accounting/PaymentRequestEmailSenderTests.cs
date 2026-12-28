using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Mail;
using System.Threading.Tasks;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Localization;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Emailing;
using Xunit;

namespace MyERP.Accounting;

public class PaymentRequestEmailSenderTests
{
    private readonly IEmailSender _mail = Substitute.For<IEmailSender>();
    private readonly IRepository<BankAccount, Guid> _banks = Substitute.For<IRepository<BankAccount, Guid>>();
    private readonly IDocumentPrintAppService _print = Substitute.For<IDocumentPrintAppService>();
    private readonly PaymentRequestEmailSender _sender;
    private readonly BankAccount _bank;
    private readonly PaymentRequest _request;

    public PaymentRequestEmailSenderTests()
    {
        var localizer = Substitute.For<IStringLocalizer<MyERPResource>>();
        localizer[Arg.Any<string>()].Returns(c => new LocalizedString(c.Arg<string>(), c.Arg<string>()));
        localizer[Arg.Any<string>(), Arg.Any<object[]>()]
            .Returns(c => new LocalizedString(c.Arg<string>(), $"{c.Arg<string>()} {string.Join(" ", c.Arg<object[]>())}"));

        _bank = new BankAccount(Guid.NewGuid(), Guid.NewGuid(), "Main <Account>", Guid.NewGuid(), "Maybank") { BankAccountNo = "5140-1234" };
        _banks.FindAsync(_bank.Id).ReturnsForAnyArgs(_bank);
        _print.GetSalesInvoicePrintAsync(Arg.Any<Guid>())
            .Returns(new DocumentPrintResult { PdfBytes = [1, 2, 3], FileName = "SI-1.pdf" });
        _sender = new PaymentRequestEmailSender(_mail, _banks, _print, localizer, NullLogger<PaymentRequestEmailSender>.Instance);

        _request = new PaymentRequest(Guid.NewGuid(), _bank.CompanyId, "SalesInvoice", Guid.NewGuid(), Guid.NewGuid(), "Customer", 1250m)
        {
            Currency = "MYR",
            ReferenceNumber = "SI-1",
            BankAccountId = _bank.Id,
            EmailTo = "ap@acme.test, cfo@acme.test",
            Subject = "Please pay",
            Message = "Hello <b>there</b>",
        };
    }

    private (string Body, AdditionalEmailSendingArgs Args)[] Sent() => _mail.ReceivedCalls()
        .Select(c => c.GetArguments())
        .Select(a => ((string)a[2]!, (AdditionalEmailSendingArgs)a[4]!))
        .ToArray();

    [Fact]
    public async Task SendsBankDetailsAndTheInvoiceToEveryRecipient()
    {
        (await _sender.TrySendAsync(_request)).ShouldBeNull();

        var sent = Sent();
        sent.Length.ShouldBe(2);
        sent[0].Body.ShouldContain("5140-1234");
        sent[0].Body.ShouldContain("MYR 1,250.00");
        sent[0].Args.Attachments!.Single().Name.ShouldBe("SI-1.pdf");
    }

    [Fact]
    public async Task EncodesWhatUsersTyped()
    {
        await _sender.TrySendAsync(_request);

        var body = Sent()[0].Body;
        body.ShouldNotContain("<b>");
        body.ShouldContain("Main &lt;Account&gt;");
    }

    [Fact]
    public async Task GatewayRequest_SendsTheLinkInsteadOfBankDetails()
    {
        _request.PaymentGateway = "FPX";
        _request.PaymentUrl = "https://pay.test/1";

        (await _sender.TrySendAsync(_request)).ShouldBeNull();

        var body = Sent()[0].Body;
        body.ShouldContain("https://pay.test/1");
        body.ShouldNotContain("5140-1234");
    }

    [Theory]
    [InlineData("recipient", "PaymentRequestEmail:InvalidRecipient")]
    [InlineData("second recipient", "PaymentRequestEmail:InvalidRecipient")]
    [InlineData("account number", "PaymentRequestEmail:NoBankAccountNumber")]
    [InlineData("script link", "PaymentRequestEmail:NoPaymentLink")]
    [InlineData("subject", "PaymentRequestEmail:NoSubject")]
    [InlineData("message", "PaymentRequestEmail:NoMessage")]
    public async Task ReportsWhatIsMissing_AndSendsNothing(string missing, string expected)
    {
        switch (missing)
        {
            case "recipient": _request.EmailTo = null; break;
            case "second recipient": _request.EmailTo = "ap@acme.test, nobody"; break;
            case "account number": _bank.BankAccountNo = null; break;
            case "script link": _request.PaymentGateway = "FPX"; _request.PaymentUrl = "javascript:alert(1)"; break;
            case "subject": _request.Subject = " "; break;
            case "message": _request.Message = null; break;
        }

        (await _sender.TrySendAsync(_request)).ShouldStartWith(expected);
        Sent().ShouldBeEmpty();
    }

    [Fact]
    public async Task MailServerFailure_IsReportedNotSwallowed()
    {
        _mail.SendAsync(default!, default, default, default, default).ThrowsAsyncForAnyArgs(new SmtpException("refused"));

        (await _sender.TrySendAsync(_request)).ShouldBe("PaymentRequestEmail:SendFailed");
    }
}
