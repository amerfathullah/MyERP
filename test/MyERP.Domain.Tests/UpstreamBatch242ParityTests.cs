using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Purchasing.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch242ParityTests
{
    [Fact]
    public async Task PaymentOrderAppService_GetAsync_TracksFulfillmentStatusAcrossLifecycle_CommitFcc9eec2()
    {
        var companyId = Guid.NewGuid();
        var bankAccountId = Guid.NewGuid();
        var supA = Guid.NewGuid();
        var supB = Guid.NewGuid();
        var prAId = Guid.NewGuid();
        var prBId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc);

        // 1) PaymentEntry-based Payment Order is immediately Completed upon submit
        var peOrder = new PaymentOrder(Guid.NewGuid(), companyId, PaymentOrderType.PaymentEntry, postingDate, bankAccountId)
        {
            OrderNumber = "PO-PE-242",
        };
        peOrder.AddReference("PaymentEntry", Guid.NewGuid(), 400m, supA, "Bank Transfer", bankAccountId);
        PaymentOrder.ResolveFulfillmentStatus(peOrder.Status, peOrder.PaymentOrderType, null).ShouldBe("Draft");
        peOrder.Submit();
        PaymentOrder.ResolveFulfillmentStatus(peOrder.Status, peOrder.PaymentOrderType, null).ShouldBe("Completed");
        peOrder.Cancel();
        PaymentOrder.ResolveFulfillmentStatus(peOrder.Status, peOrder.PaymentOrderType, null).ShouldBe("Cancelled");

        // 2) PaymentRequest-based Payment Order transitions: Pending -> Partially Paid -> Completed
        var prOrder = new PaymentOrder(Guid.NewGuid(), companyId, PaymentOrderType.PaymentRequest, postingDate, bankAccountId)
        {
            OrderNumber = "PO-PR-242",
        };
        prOrder.AddReference("PaymentRequest", prAId, 500m, supA, "Bank Transfer", bankAccountId);
        prOrder.AddReference("PaymentRequest", prBId, 300m, supB, "Bank Transfer", bankAccountId);
        prOrder.Submit();

        var prA = new PaymentRequest(prAId, companyId, "PurchaseInvoice", Guid.NewGuid(), supA, "Supplier", 500m);
        prA.Submit();
        var prB = new PaymentRequest(prBId, companyId, "PurchaseInvoice", Guid.NewGuid(), supB, "Supplier", 300m);
        prB.Submit();

        var prList = new List<PaymentRequest> { prA, prB };
        var jeList = new List<JournalEntry>();

        var orderRepo = Substitute.For<IRepository<PaymentOrder, Guid>>();
        orderRepo.WithDetailsAsync().Returns(_ => Task.FromResult(new[] { prOrder }.AsQueryable()));

        var prRepo = Substitute.For<IRepository<PaymentRequest, Guid>>();
        prRepo.GetQueryableAsync().Returns(_ => Task.FromResult(prList.AsQueryable()));

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.WithDetailsAsync(Arg.Any<System.Linq.Expressions.Expression<Func<JournalEntry, object>>[]>())
            .Returns(_ => Task.FromResult(jeList.AsQueryable()));
        jeRepo.GetQueryableAsync().Returns(_ => Task.FromResult(jeList.AsQueryable()));

        var svc = new PaymentOrderAppService(
            orderRepo,
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<BankAccount, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            jeRepo,
            prRepo,
            Substitute.For<IRepository<PaymentEntry, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>());

        // Both PRs still unpaid -> Pending
        var pendingDto = await svc.GetAsync(prOrder.Id);
        pendingDto.FulfillmentStatus.ShouldBe("Pending");

        // Partially pay prA -> Partially Paid
        prA.OutstandingAmount = 200m;
        var partialDto = await svc.GetAsync(prOrder.Id);
        partialDto.FulfillmentStatus.ShouldBe("Partially Paid");

        // Fully pay prA, leave prB unpaid -> still Partially Paid
        prA.RecordPaymentIdempotent(Guid.NewGuid());
        var onePaidDto = await svc.GetAsync(prOrder.Id);
        onePaidDto.FulfillmentStatus.ShouldBe("Partially Paid");

        // Submitted JE for supB covers prB -> Completed (even if PR status wasn't flipped directly)
        var jeForB = new JournalEntry(Guid.NewGuid(), companyId, Guid.NewGuid(), postingDate)
        {
            ReferenceType = "PaymentOrder",
            ReferenceId = prOrder.Id,
        };
        jeForB.AddLine(Guid.NewGuid(), 300m, isDebit: true, partyId: supB, partyType: "Supplier");
        jeForB.AddLine(Guid.NewGuid(), 300m, isDebit: false);
        jeForB.Post();
        jeList.Add(jeForB);

        var completedDto = await svc.GetAsync(prOrder.Id);
        completedDto.FulfillmentStatus.ShouldBe("Completed");

        var summary = await svc.GetSummaryAsync(prOrder.Id);
        summary.FulfillmentStatus.ShouldBe("Completed");
    }

    [Fact]
    public void PaymentRequest_UnpaidPaymentTermsValidationAndSplitAllocation_CommitB9338516()
    {
        var term1 = Guid.NewGuid();
        var term2 = Guid.NewGuid();
        var term3 = Guid.NewGuid();

        // Non-term Payment Entry blocks schedule-based PR creation; term-linked PEs do NOT block it
        PaymentRequest.IsPaidOutsidePaymentSchedule(new Guid?[] { term1, term2 }).ShouldBeFalse();
        PaymentRequest.IsPaidOutsidePaymentSchedule(new Guid?[] { term1, null }).ShouldBeTrue();
        PaymentRequest.IsPaidOutsidePaymentSchedule(new Guid?[] { Guid.Empty }).ShouldBeTrue();
        PaymentRequest.IsPaidOutsidePaymentSchedule(Array.Empty<Guid?>()).ShouldBeFalse();

        // Split allocation only touches requested unpaid terms (skips unrequested term2)
        var unpaidTerms = new (Guid PaymentTermId, decimal UnpaidAmount)[]
        {
            (term1, 100m),
            (term2, 200m),
            (term3, 150m),
        };
        var requested = new HashSet<Guid> { term1, term3 };

        var (allocations, isFullyAllocated) = PaymentRequest.SplitAllocationByRequestedTerms(250m, unpaidTerms, requested);
        isFullyAllocated.ShouldBeTrue();
        allocations.Count.ShouldBe(2);
        allocations[0].ShouldBe((term1, 100m));
        allocations[1].ShouldBe((term3, 150m));

        // Amount exceeding unpaid requested terms reports IsFullyAllocated = false
        var (partialAllocations, fullyCovered) = PaymentRequest.SplitAllocationByRequestedTerms(300m, unpaidTerms, requested);
        fullyCovered.ShouldBeFalse();
        partialAllocations.Sum(a => a.AllocatedAmount).ShouldBe(250m);
    }
}
