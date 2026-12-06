using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 84:
/// - LoyaltyPointService.DeleteEntriesForInvoiceAsync removes earned and redeemed entries
///   for a cancelled invoice (ERPNext sales_invoice/services/loyalty.py delete_loyalty_point_entry)
///   while blocking cancellation with MyERP:03014 if earned points were already redeemed.
/// </summary>
public class UpstreamBatch84ParityTests
{
    [Fact]
    public async Task LoyaltyPointService_DeleteEntriesForInvoice_RemovesEarnedAndRedeemedEntries()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var programId = Guid.NewGuid();
        var cancelledInvoiceId = Guid.NewGuid();
        var otherInvoiceId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var earnedEntry = new LoyaltyPointEntry(
            Guid.NewGuid(), companyId, customerId, programId, points: 100, today)
        {
            InvoiceType = "SalesInvoice",
            InvoiceId = cancelledInvoiceId,
        };
        var redeemedEntry = new LoyaltyPointEntry(
            Guid.NewGuid(), companyId, customerId, programId, points: -50, today)
        {
            InvoiceType = "SalesInvoice",
            InvoiceId = cancelledInvoiceId,
            RedeemAgainstId = Guid.NewGuid(),
        };
        var otherEntry = new LoyaltyPointEntry(
            Guid.NewGuid(), companyId, customerId, programId, points: 80, today)
        {
            InvoiceType = "SalesInvoice",
            InvoiceId = otherInvoiceId,
        };

        var deleted = new List<LoyaltyPointEntry>();
        var programRepo = Substitute.For<IRepository<LoyaltyProgram, Guid>>();
        var entryRepo = Substitute.For<IRepository<LoyaltyPointEntry, Guid>>();
        entryRepo.GetQueryableAsync()
            .Returns(Task.FromResult(new[] { earnedEntry, redeemedEntry, otherEntry }.AsQueryable()));
        entryRepo.DeleteAsync(Arg.Do<LoyaltyPointEntry>(e => deleted.Add(e)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var service = new LoyaltyPointService(programRepo, entryRepo);
        var removedCount = await service.DeleteEntriesForInvoiceAsync(cancelledInvoiceId, "SalesInvoice", "SI-CANCEL-84");

        removedCount.ShouldBe(2);
        deleted.Select(e => e.Id).ShouldBe(new[] { earnedEntry.Id, redeemedEntry.Id }, ignoreOrder: true);
        deleted.ShouldNotContain(e => e.Id == otherEntry.Id);
    }

    [Fact]
    public async Task LoyaltyPointService_DeleteEntriesForInvoice_BlocksWhenEarnedPointsAlreadyRedeemed()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var programId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var earnedEntry = new LoyaltyPointEntry(
            Guid.NewGuid(), companyId, customerId, programId, points: 100, today.AddDays(-5))
        {
            InvoiceType = "SalesInvoice",
            InvoiceId = invoiceId,
        };
        var subsequentRedemption = new LoyaltyPointEntry(
            Guid.NewGuid(), companyId, customerId, programId, points: -40, today)
        {
            InvoiceType = "SalesInvoice",
            InvoiceId = Guid.NewGuid(),
            RedeemAgainstId = earnedEntry.Id,
        };

        var programRepo = Substitute.For<IRepository<LoyaltyProgram, Guid>>();
        var entryRepo = Substitute.For<IRepository<LoyaltyPointEntry, Guid>>();
        entryRepo.GetQueryableAsync()
            .Returns(Task.FromResult(new[] { earnedEntry, subsequentRedemption }.AsQueryable()));

        var service = new LoyaltyPointService(programRepo, entryRepo);

        var ex = await Should.ThrowAsync<BusinessException>(
            () => service.DeleteEntriesForInvoiceAsync(invoiceId, "SalesInvoice", "SI-LOCKED-84"));

        ex.Code.ShouldBe("MyERP:03014");
        ex.Data["invoiceNumber"]!.ToString()!.ShouldBe("SI-LOCKED-84");
        await entryRepo.DidNotReceiveWithAnyArgs().DeleteAsync(default(LoyaltyPointEntry)!, default, default);
    }
}
