using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Emailing;
using Xunit;

namespace MyERP.Sales;

public class DunningResolutionRulesTests
{
    private static readonly Guid Company = Guid.NewGuid();
    private static readonly Guid Customer = Guid.NewGuid();
    private static readonly Guid Invoice = Guid.NewGuid();
    private static readonly DateTime Due = new(2026, 11, 1);

    private static Dunning Notice(int day, decimal fee, Guid? invoice = null)
    {
        var dunning = new Dunning(Guid.NewGuid(), Company, Customer, new DateTime(2026, 12, day), 1) { DunningFee = fee };
        dunning.AddOverduePayment(invoice ?? Invoice, 100m, Due, 30);
        dunning.Submit();
        return dunning;
    }

    [Fact]
    public void ResolvingByHand_WaivesChargesUntilTheInvoiceIsOwedAgain()
    {
        var notice = Notice(1, 50m);
        notice.Resolve();

        notice.RefreshResolution(false, null, respectManualResolution: true).ShouldBeFalse();
        notice.Status.ShouldBe(DocumentStatus.Posted);

        notice.RefreshResolution(true, null, respectManualResolution: true).ShouldBeTrue();
        notice.Status.ShouldBe(DocumentStatus.Submitted);
    }

    [Theory]
    [InlineData(50, true)]  // covers the charges of the first notice
    [InlineData(20, false)] // charges less, so the first notice is still owed
    public void LaterPaidNotice_CoversOnlyChargesUpToItsOwn(int laterFee, bool covered)
    {
        var first = Notice(1, 50m);
        var later = Notice(10, laterFee);
        later.RecordDunningPayment(laterFee);

        DunningManager.RefreshResolutions([first, later], [first, later], _ => false, _ => false);

        later.Status.ShouldBe(DocumentStatus.Posted);
        first.Status.ShouldBe(covered ? DocumentStatus.Posted : DocumentStatus.Submitted);
        first.SupersededById.ShouldBe(covered ? later.Id : null);
    }

    [Fact]
    public void LaterPaidNoticeForAnotherInvoice_CoversNothing()
    {
        var first = Notice(1, 50m);
        var other = Notice(10, 50m, Guid.NewGuid());
        other.RecordDunningPayment(50m);

        DunningManager.FindSettledSuccessor(first, new[] { first, other }, _ => false).ShouldBeNull();
    }

    [Fact]
    public void Email_EncodesTextAndShowsWhatIsStillDue()
    {
        var notice = Notice(1, 50m);
        notice.BodyText = "Dear <b>Acme</b>,\nplease pay.";
        notice.RecordDunningPayment(20m);

        var html = DunningEmailBuilder.Build(notice, "Acme", "My Co",
            new List<DunningEmailRow> { new("SI-1", Due, 30, 80m) });

        html.ShouldContain("Dear &lt;b&gt;Acme&lt;/b&gt;,<br>please pay.");
        html.ShouldContain("MYR 110.00"); // 80 + 50 - 20
        html.ShouldContain("Regards,<br>My Co");
    }

    [Fact]
    public async Task CustomEmail_PassesCopiesOn_AndReportsAFailedSend()
    {
        var sender = Substitute.For<IEmailSender>();
        var service = new DocumentEmailService(
            sender,
            Substitute.For<IRepository<EmailTemplate, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>(),
            Substitute.For<IDocumentPdfService>())
        {
            LazyServiceProvider = Substitute.For<IAbpLazyServiceProvider>(),
        };

        (await service.SendCustomEmailAsync("a@example.com", "Reminder", "Body", ccEmails: ["b@example.com"])).ShouldBeTrue();
        await sender.Received(1).SendAsync("a@example.com", "Reminder", "Body", true,
            Arg.Is<AdditionalEmailSendingArgs>(a => a.CC!.Single() == "b@example.com"));

        sender.SendAsync(default!, default, default, default, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("no SMTP"));
        (await service.SendCustomEmailAsync("a@example.com", "Reminder", "Body")).ShouldBeFalse();
    }
}
