using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Threading.Tasks;
using MyERP.Inventory.Entities;
using MyERP.Maintenance;
using MyERP.Maintenance.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP.Domain.Tests.Maintenance;

public class WarrantyClaimParityDomainTests
{
    private readonly IRepository<WarrantyClaim, Guid> _claimRepo = Substitute.For<IRepository<WarrantyClaim, Guid>>();
    private readonly IRepository<Customer, Guid> _customerRepo = Substitute.For<IRepository<Customer, Guid>>();
    private readonly IRepository<Item, Guid> _itemRepo = Substitute.For<IRepository<Item, Guid>>();
    private readonly IRepository<MaintenanceVisit, Guid> _visitRepo = Substitute.For<IRepository<MaintenanceVisit, Guid>>();

    [Fact]
    public void GetWarrantyAmcStatus_EvaluatesOnComplaintDate_WithERPNextPriority()
    {
        var complaintDate = new DateTime(2025, 6, 15, 0, 0, 0, DateTimeKind.Utc);
        var claim = new WarrantyClaim(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), complaintDate);

        // No dates -> null
        claim.GetWarrantyAmcStatus().ShouldBeNull();

        // Both valid on complaintDate (even though in the past relative to UtcNow) -> Under Warranty wins
        claim.WarrantyExpiryDate = new DateTime(2025, 6, 15, 0, 0, 0, DateTimeKind.Utc);
        claim.AmcExpiryDate = new DateTime(2025, 12, 31, 0, 0, 0, DateTimeKind.Utc);
        claim.GetWarrantyAmcStatus().ShouldBe("Under Warranty");
        claim.IsUnderWarranty(claim.ComplaintDate).ShouldBeTrue();

        // Warranty expired before complaintDate, AMC still valid -> Under AMC
        claim.WarrantyExpiryDate = new DateTime(2025, 6, 14, 0, 0, 0, DateTimeKind.Utc);
        claim.GetWarrantyAmcStatus().ShouldBe("Under AMC");
        claim.IsUnderWarranty(claim.ComplaintDate).ShouldBeTrue();

        // Both expired -> Out of AMC wins over Out of Warranty (matches ERPNext set_warranty_amc_status)
        claim.AmcExpiryDate = new DateTime(2025, 6, 10, 0, 0, 0, DateTimeKind.Utc);
        claim.GetWarrantyAmcStatus().ShouldBe("Out of AMC");
        claim.IsUnderWarranty(claim.ComplaintDate).ShouldBeFalse();

        // Only expired Warranty, no AMC -> Out of Warranty
        claim.AmcExpiryDate = null;
        claim.GetWarrantyAmcStatus().ShouldBe("Out of Warranty");
    }

    [Fact]
    public void UpdateDetails_AllowedInOpenOrWip_BlockedInClosedOrCancelled()
    {
        var claim = new WarrantyClaim(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTime.UtcNow.Date);
        var newCustomer = Guid.NewGuid();
        var newItem = Guid.NewGuid();
        var newSerial = Guid.NewGuid();

        claim.UpdateDetails(newCustomer, newItem, DateTime.UtcNow.Date.AddDays(-1), newSerial, null, null, null, "Updated complaint");
        claim.CustomerId.ShouldBe(newCustomer);
        claim.ItemId.ShouldBe(newItem);
        claim.SerialNoId.ShouldBe(newSerial);
        claim.Complaint.ShouldBe("Updated complaint");

        claim.StartWork();
        claim.UpdateDetails(newCustomer, newItem, DateTime.UtcNow.Date, newSerial, null, null, null, "WIP update");
        claim.Complaint.ShouldBe("WIP update");

        claim.Close("Fixed");
        Should.Throw<BusinessException>(() =>
            claim.UpdateDetails(newCustomer, newItem, DateTime.UtcNow.Date, null, null, null, null, "Post-close"));

        var cancelled = new WarrantyClaim(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTime.UtcNow.Date);
        cancelled.Cancel();
        Should.Throw<BusinessException>(() =>
            cancelled.UpdateDetails(newCustomer, newItem, DateTime.UtcNow.Date, null, null, null, null, "Post-cancel"));
    }

    [Fact]
    public async Task CreateMaintenanceVisitAsync_BlocksClosedCancelledOrAlreadyCompletedVisit()
    {
        var appService = new WarrantyClaimAppService(_claimRepo, _customerRepo, _itemRepo, _visitRepo);
        var claimId = Guid.NewGuid();

        var closedClaim = new WarrantyClaim(claimId, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTime.UtcNow);
        closedClaim.Close("Done");
        _claimRepo.GetAsync(claimId).Returns(closedClaim);

        await Should.ThrowAsync<BusinessException>(() => appService.CreateMaintenanceVisitAsync(claimId));

        var openClaim = new WarrantyClaim(claimId, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTime.UtcNow);
        _claimRepo.GetAsync(claimId).Returns(openClaim);

        var completedVisit = new MaintenanceVisit(Guid.NewGuid(), openClaim.CompanyId, DateTime.UtcNow, "Breakdown")
        {
            WarrantyClaimId = claimId
        };
        completedVisit.Complete();

        _visitRepo.GetListAsync(Arg.Any<Expression<Func<MaintenanceVisit, bool>>>())
            .Returns(new List<MaintenanceVisit> { completedVisit });

        var ex = await Should.ThrowAsync<BusinessException>(() => appService.CreateMaintenanceVisitAsync(claimId));
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("already been completed");
    }

    [Fact]
    public async Task ReopenAsync_And_DeleteAsync_EnforceStatusAndVisitGuards()
    {
        var appService = new WarrantyClaimAppService(_claimRepo, _customerRepo, _itemRepo, _visitRepo);
        var claimId = Guid.NewGuid();
        var claim = new WarrantyClaim(claimId, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTime.UtcNow)
        {
            ClaimNumber = "WC-TEST-001"
        };
        _claimRepo.GetAsync(claimId).Returns(claim);
        _visitRepo.GetListAsync(Arg.Any<Expression<Func<MaintenanceVisit, bool>>>())
            .Returns(new List<MaintenanceVisit>());

        // Reopen while Open throws
        await Should.ThrowAsync<BusinessException>(() => appService.ReopenAsync(claimId));

        // Close -> Reopen succeeds and clears ResolutionDate
        claim.Close("Replaced unit");
        claim.ResolutionDate.ShouldNotBeNull();
        await appService.ReopenAsync(claimId);
        claim.Status.ShouldBe(WarrantyClaimStatus.Open);
        claim.ResolutionDate.ShouldBeNull();

        // Delete while Open with no active visits succeeds
        await appService.DeleteAsync(claimId);
        await _claimRepo.Received(1).DeleteAsync(claim);

        // Delete while WIP throws
        claim.StartWork();
        await Should.ThrowAsync<BusinessException>(() => appService.DeleteAsync(claimId));
    }
}
