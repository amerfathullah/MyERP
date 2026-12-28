using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.EInvoice.Entities;
using MyERP.EInvoice.Services;
using MyERP.Sales.Entities;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP.EInvoice;

/// <summary>
/// LHDN accepts a document first and validates it afterwards (myinvois original.py submit_xml, status_submission).
/// </summary>
public class EInvoiceSubmissionLifecycleTests
{
    private readonly ILhdnApiClient _api = Substitute.For<ILhdnApiClient>();
    private readonly IRepository<EInvoiceSubmission, Guid> _submissions = Substitute.For<IRepository<EInvoiceSubmission, Guid>>();
    private readonly IRepository<LhdnSuccessLog, Guid> _logs = Substitute.For<IRepository<LhdnSuccessLog, Guid>>();

    private Task<EInvoiceSubmission> SubmitAsync()
        => new EInvoiceService(_api, _submissions, _logs).SubmitAsync(
            Guid.NewGuid(), "SalesInvoice", Guid.NewGuid(), "<Invoice/>", "token", LhdnEnvironment.Sandbox);

    private void LhdnAccepts() => _api.SubmitDocumentAsync("token", "<Invoice/>", LhdnEnvironment.Sandbox)
        .Returns(new LhdnSubmissionResponse { IsSuccess = true, StatusCode = 202, SubmissionUid = "SUB", DocumentUuid = "UUID" });

    private void LhdnReports(LhdnStatusResponse status)
        => _api.GetDocumentStatusAsync("token", "SUB", LhdnEnvironment.Sandbox).Returns(status);

    [Fact]
    public async Task Accepted_document_waits_for_validation()
    {
        LhdnAccepts();
        LhdnReports(new LhdnStatusResponse { Status = "in progress" });

        var submission = await SubmitAsync();

        submission.Status.ShouldBe(EInvoiceConsts.InProgressStatus);
        submission.ValidatedAt.ShouldBeNull();
        submission.QrCodeUrl.ShouldBeNull();
        EInvoiceConsts.AwaitingValidationStatuses.ShouldContain(submission.Status);
    }

    [Fact]
    public async Task Validation_finished_by_the_first_query_brings_the_qr_code()
    {
        LhdnAccepts();
        LhdnReports(new LhdnStatusResponse { Status = "Valid", DocumentUuid = "UUID", LongId = "LONG" });
        LhdnSuccessLog? log = null;
        await _logs.InsertAsync(Arg.Do<LhdnSuccessLog>(l => log = l), Arg.Any<bool>(), Arg.Any<CancellationToken>());

        var submission = await SubmitAsync();

        submission.Status.ShouldBe(EInvoiceConsts.ValidStatus);
        submission.ValidatedAt.ShouldNotBeNull();
        submission.QrCodeUrl.ShouldBe("https://preprod.myinvois.hasil.gov.my/UUID/share/LONG");
        log!.QrCodeUrl.ShouldBe(submission.QrCodeUrl);
        log.ValidatedAt.ShouldBe(submission.ValidatedAt);
    }

    [Fact]
    public async Task Document_failing_validation_is_not_shown_as_valid()
    {
        LhdnAccepts();
        LhdnReports(new LhdnStatusResponse { Status = "Invalid", DocumentUuid = "UUID", ErrorMessage = "Bad TIN" });

        var submission = await SubmitAsync();

        submission.Status.ShouldBe(EInvoiceConsts.InvalidStatus);
        submission.Reason.ShouldBe("Bad TIN");
        submission.ValidatedAt.ShouldBeNull();
    }

    [Fact]
    public async Task Unreadable_status_does_not_undo_an_accepted_submission()
    {
        LhdnAccepts();
        _api.GetDocumentStatusAsync("token", "SUB", LhdnEnvironment.Sandbox).ThrowsAsync(new HttpRequestException("reset"));

        (await SubmitAsync()).Status.ShouldBe(EInvoiceConsts.SubmittedStatus);
    }

    [Fact]
    public async Task Unreachable_lhdn_leaves_a_failed_submission_with_the_reason()
    {
        _api.SubmitDocumentAsync("token", "<Invoice/>", LhdnEnvironment.Sandbox)
            .ThrowsAsync(new TaskCanceledException("timed out"));

        var submission = await SubmitAsync();

        submission.Status.ShouldBe(EInvoiceConsts.FailedStatus);
        submission.Reason!.ShouldContain("timed out");
        await _submissions.Received(1).InsertAsync(submission, Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await _logs.DidNotReceiveWithAnyArgs().InsertAsync(default!, default, default);
    }

    [Fact]
    public void Reason_is_cut_to_what_the_column_holds()
    {
        var submission = new EInvoiceSubmission(Guid.NewGuid(), Guid.NewGuid(), "SalesInvoice", Guid.NewGuid());
        submission.MarkRejected(new string('x', 4000), null);
        submission.Reason!.Length.ShouldBe(EInvoiceConsts.MaxReasonLength);
    }

    [Theory]
    [InlineData("valid", "Valid")]
    [InlineData(" In Progress ", "InProgress")]
    [InlineData("Submitted", "Submitted")]
    [InlineData("Partially Valid", "Partially Valid")]
    [InlineData(null, "Unknown")]
    public void Status_spelling_is_normalized(string? fromLhdn, string stored)
        => EInvoiceConsts.NormalizeStatus(fromLhdn).ShouldBe(stored);

    [Fact]
    public void EInvoice_only_document_owes_nothing_cannot_post_and_can_be_cancelled()
    {
        var invoice = new SalesInvoice(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "SI-1", DateTime.Today);
        invoice.AddItem(Guid.NewGuid(), "Crane", 1m, 12000m, 0m);
        invoice.SubmitAsEInvoiceOnly();

        invoice.OutstandingAmount.ShouldBe(0m);
        Should.Throw<BusinessException>(() => invoice.Post()).Code.ShouldBe(MyERPDomainErrorCodes.EInvoiceOnlyDocument);

        invoice.Cancel();
        invoice.Status.ShouldBe(DocumentStatus.Cancelled);
        invoice.AmountPaid.ShouldBe(0m);
    }
}
