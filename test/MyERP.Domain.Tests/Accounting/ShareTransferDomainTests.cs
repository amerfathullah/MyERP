using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP.Accounting;

public class ShareTransferDomainTests
{
    [Fact]
    public void CheckRangeOwnership_DetectsStrictInteriorOverlapAsPartial()
    {
        var shareTypeId = Guid.NewGuid();
        var holder = new Shareholder(Guid.NewGuid(), Guid.NewGuid(), "Company Treasury", isCompany: true);
        holder.AddShareBalance(shareTypeId, fromNo: 20, toNo: 50, rate: 10m, isCompany: true);

        // Querying [1, 100] strictly wraps [20, 50] -> must be Partial, NOT Outside
        holder.CheckRangeOwnership(shareTypeId, 1, 100).ShouldBe("Partial");
        holder.CheckRangeOwnership(shareTypeId, 20, 50).ShouldBe("Complete");
        holder.CheckRangeOwnership(shareTypeId, 25, 40).ShouldBe("Complete");
        holder.CheckRangeOwnership(shareTypeId, 51, 100).ShouldBe("Outside");
    }

    [Fact]
    public async Task SubmitAndCancel_EnforceStatusTransitions_CompanyMatch_AndAutoFolio()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var shareTypeId = Guid.NewGuid();

        var holderA = new Shareholder(Guid.NewGuid(), companyA, "Investor A");
        var holderB = new Shareholder(Guid.NewGuid(), companyB, "Foreign Investor");
        var holders = new List<Shareholder> { holderA, holderB };

        var repo = Substitute.For<IRepository<Shareholder, Guid>>();
        repo.GetQueryableAsync().Returns(_ => Task.FromResult(holders.AsQueryable()));
        repo.GetAsync(Arg.Any<Guid>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(holders.First(h => h.Id == ci.Arg<Guid>())));
        repo.InsertAsync(Arg.Any<Shareholder>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => { var h = ci.Arg<Shareholder>(); holders.Add(h); return Task.FromResult(h); });
        repo.UpdateAsync(Arg.Any<Shareholder>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<Shareholder>()));

        var service = new ShareTransferService(repo);

        // Cross-company shareholder rejected
        var foreignTransfer = new ShareTransfer(Guid.NewGuid(), companyA, ShareTransferType.Issue, DateTime.UtcNow.Date,
            shareTypeId, 1, 10, 10m)
        {
            ToShareholderId = holderB.Id,
        };
        var exCross = await Should.ThrowAsync<BusinessException>(() => service.SubmitAsync(foreignTransfer, "Company A"));
        exCross.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);

        // Valid Issue auto-assigns folio and submits
        var issue = new ShareTransfer(Guid.NewGuid(), companyA, ShareTransferType.Issue, DateTime.UtcNow.Date,
            shareTypeId, 20, 50, 10m)
        {
            ToShareholderId = holderA.Id,
        };
        await service.SubmitAsync(issue, "Company A");
        issue.Status.ShouldBe(DocumentStatus.Submitted);
        issue.ToFolioNo.ShouldNotBeNullOrWhiteSpace();
        holderA.FolioNo.ShouldBe(issue.ToFolioNo);

        // Re-submitting submitted transfer rejected
        (await Should.ThrowAsync<BusinessException>(() => service.SubmitAsync(issue, "Company A")))
            .Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);

        // Issuing [1, 100] overlapping interior [20, 50] must throw ShareTransferSharesAlreadyExist
        var overlappingIssue = new ShareTransfer(Guid.NewGuid(), companyA, ShareTransferType.Issue, DateTime.UtcNow.Date,
            shareTypeId, 1, 100, 10m)
        {
            ToShareholderId = holderA.Id,
        };
        (await Should.ThrowAsync<BusinessException>(() => service.SubmitAsync(overlappingIssue, "Company A")))
            .Code.ShouldBe(MyERPDomainErrorCodes.ShareTransferSharesAlreadyExist);

        // Cancel submitted -> Cancelled; re-cancel throws InvalidStatusTransition
        await service.CancelAsync(issue, "Company A");
        issue.Status.ShouldBe(DocumentStatus.Cancelled);
        (await Should.ThrowAsync<BusinessException>(() => service.CancelAsync(issue, "Company A")))
            .Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);
    }
}
