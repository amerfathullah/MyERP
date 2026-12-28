using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Inventory.DomainServices;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Volo.Abp.ObjectMapping;
using Volo.Abp.Users;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch240ParityTests
{
    [Fact]
    public async Task PaymentRequestAppService_CreateAsync_SubtractsOrderAmountsPaidOnInvoices_WithoutDoubleCountingMovedAdvances_Pr72137()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var paidPrId = Guid.NewGuid();
        var postedPeId = Guid.NewGuid();
        var draftPeId = Guid.NewGuid();

        var order = new SalesOrder(orderId, companyId, customerId, "SO-240", new DateTime(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc))
        {
            GrandTotal = 1000m,
            AdvancePaid = 200m,
            CurrencyCode = "MYR",
            ExchangeRate = 1m,
        };

        var priorPaidPr = new PaymentRequest(paidPrId, companyId, "SalesOrder", orderId, customerId, "Customer", 500m);
        priorPaidPr.Submit();
        priorPaidPr.RecordPaymentIdempotent(postedPeId);

        var postedPe = new PaymentEntry(postedPeId, companyId, PaymentType.Receive, DateTime.UtcNow.Date, 500m, Guid.NewGuid(), Guid.NewGuid());
        postedPe.Submit();
        postedPe.Post();

        var draftPe = new PaymentEntry(draftPeId, companyId, PaymentType.Receive, DateTime.UtcNow.Date, 400m, Guid.NewGuid(), Guid.NewGuid());

        // 1) Direct invoice payment via the order's PR (must reduce remaining requestable amount by 300)
        var directInvoiceRef = new PaymentEntryReference(Guid.NewGuid(), postedPeId, "SalesInvoice", invoiceId, 500m, 500m, 300m)
        {
            PaymentRequestId = paidPrId,
        };
        // 2) Advance moved from SO to SI (AdvanceVoucherId == orderId -> already in order.AdvancePaid, must NOT double-count)
        var movedAdvanceRef = new PaymentEntryReference(Guid.NewGuid(), postedPeId, "SalesInvoice", invoiceId, 500m, 200m, 200m)
        {
            PaymentRequestId = paidPrId,
            AdvanceVoucherType = "SalesOrder",
            AdvanceVoucherId = orderId,
        };
        // 3) Draft PE reference (docstatus != 1 -> must NOT be counted)
        var draftPeRef = new PaymentEntryReference(Guid.NewGuid(), draftPeId, "SalesInvoice", invoiceId, 400m, 400m, 400m)
        {
            PaymentRequestId = paidPrId,
        };

        var prList = new List<PaymentRequest> { priorPaidPr };
        var peRefList = new List<PaymentEntryReference> { directInvoiceRef, movedAdvanceRef, draftPeRef };
        var peList = new List<PaymentEntry> { postedPe, draftPe };

        PaymentRequest? insertedPr = null;
        var prRepo = Substitute.For<IRepository<PaymentRequest, Guid>>();
        prRepo.GetQueryableAsync().Returns(_ => Task.FromResult(prList.AsQueryable()));
        prRepo.InsertAsync(Arg.Do<PaymentRequest>(p => insertedPr = p), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<PaymentRequest>()));

        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.FindAsync(orderId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(order);

        var peRefRepo = Substitute.For<IRepository<PaymentEntryReference, Guid>>();
        peRefRepo.GetQueryableAsync().Returns(_ => Task.FromResult(peRefList.AsQueryable()));

        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.GetQueryableAsync().Returns(_ => Task.FromResult(peList.AsQueryable()));

        var logRepo = Substitute.For<IRepository<DocumentActivityLog, Guid>>();
        logRepo.InsertAsync(Arg.Any<DocumentActivityLog>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<DocumentActivityLog>()));

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<PaymentRequest, PaymentRequestDto>(Arg.Any<PaymentRequest>())
            .Returns(ci =>
            {
                var e = ci.Arg<PaymentRequest>();
                return new PaymentRequestDto
                {
                    Id = e.Id,
                    GrandTotal = e.GrandTotal,
                    OutstandingAmount = e.OutstandingAmount,
                    ReferenceNumber = e.ReferenceNumber,
                    EmailTo = e.EmailTo,
                };
            });

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<PaymentRequestSettlement, Guid>>().Returns((IRepository<PaymentRequestSettlement, Guid>?)null);
        lazy.LazyGetRequiredService<IRepository<SalesOrder, Guid>>().Returns(soRepo);
        lazy.LazyGetService<IRepository<PaymentEntryReference, Guid>>().Returns(peRefRepo);
        lazy.LazyGetService<IRepository<PaymentEntry, Guid>>().Returns(peRepo);
        lazy.LazyGetRequiredService<IRepository<DocumentActivityLog, Guid>>().Returns(logRepo);
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentUser>().Returns(Substitute.For<ICurrentUser>());
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(Substitute.For<ICurrentTenant>());
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);

        var svc = new PaymentRequestAppService(prRepo) { LazyServiceProvider = lazy };

        // maxPayable = 1000 - 200 = 800; paidOnInvoices = 300 => 500m is left, and 800m is refused
        CreatePaymentRequestDto Request(decimal amount) => new()
        {
            CompanyId = companyId,
            ReferenceDoctype = "SalesOrder",
            ReferenceId = orderId,
            PartyId = customerId,
            PartyType = "Customer",
            PartyName = "Acme Corp",
            GrandTotal = amount,
            Currency = "MYR",
            EmailTo = "ap@acme.test",
        };
        var tooMuch = await Should.ThrowAsync<BusinessException>(() => svc.CreateAsync(Request(800m)));
        tooMuch.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        insertedPr.ShouldBeNull();

        var created = await svc.CreateAsync(Request(500m));

        insertedPr.ShouldNotBeNull();
        insertedPr!.GrandTotal.ShouldBe(500m);
        insertedPr.ReferenceNumber.ShouldBe("SO-240");
        created.GrandTotal.ShouldBe(500m);
        created.ReferenceNumber.ShouldBe("SO-240");
        created.EmailTo.ShouldBe("ap@acme.test");

        // Now mark the remaining 500m as paid against another invoice -> re-requesting must throw PaymentRequestAlreadyCreated
        peRefList.Add(new PaymentEntryReference(Guid.NewGuid(), postedPeId, "SalesInvoice", Guid.NewGuid(), 500m, 500m, 500m)
        {
            PaymentRequestId = paidPrId,
        });

        var ex = await Should.ThrowAsync<BusinessException>(() => svc.CreateAsync(new CreatePaymentRequestDto
        {
            CompanyId = companyId,
            ReferenceDoctype = "SalesOrder",
            ReferenceId = orderId,
            PartyId = customerId,
            PartyType = "Customer",
            GrandTotal = 100m,
            Currency = "MYR",
        }));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.PaymentRequestAlreadyCreated);
    }

    [Fact]
    public async Task PaymentRequestAppService_PayAsync_DuplicateConfirmationRecordsPaymentOnlyOnce_Pr72137()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var bankGlId = Guid.NewGuid();
        var receivableGlId = Guid.NewGuid();
        var firstPeId = Guid.NewGuid();

        var company = new Company(companyId, "Demo Co")
        {
            CurrencyCode = "MYR",
            DefaultBankAccountId = bankGlId,
            DefaultReceivableAccountId = receivableGlId,
        };

        var pr = new PaymentRequest(Guid.NewGuid(), companyId, "SalesInvoice", Guid.NewGuid(), customerId, "Customer", 350m)
        {
            PaymentRequestType = "Inward",
            Currency = "MYR",
        };
        pr.Submit();

        // Direct entity idempotency check
        var secondPr = new PaymentRequest(Guid.NewGuid(), companyId, "SalesInvoice", Guid.NewGuid(), customerId, "Customer", 100m);
        secondPr.Submit();
        secondPr.RecordPaymentIdempotent(firstPeId).ShouldBeTrue();
        secondPr.RecordPaymentIdempotent(Guid.NewGuid()).ShouldBeFalse();
        secondPr.PaymentEntryId.ShouldBe(firstPeId);
        secondPr.Status.ShouldBe(PaymentRequestStatus.Paid);
        secondPr.OutstandingAmount.ShouldBe(0m);

        // AppService PayAsync idempotency check: second call sees Paid + PaymentEntryId and does not create a second PE
        var prRepo = Substitute.For<IRepository<PaymentRequest, Guid>>();
        prRepo.GetAsync(pr.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(pr);
        prRepo.UpdateAsync(Arg.Any<PaymentRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<PaymentRequest>()));

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var peService = Substitute.For<IPaymentEntryAppService>();
        peService.CreateAsync(Arg.Any<CreatePaymentEntryDto>())
            .Returns(Task.FromResult(new PaymentEntryDto { Id = firstPeId, PaymentNumber = "PE-240" }));
        peService.SubmitAsync(firstPeId).Returns(Task.FromResult(new PaymentEntryDto { Id = firstPeId }));
        peService.PostAsync(firstPeId).Returns(Task.FromResult(new PaymentEntryDto { Id = firstPeId }));

        var logRepo = Substitute.For<IRepository<DocumentActivityLog, Guid>>();
        logRepo.InsertAsync(Arg.Any<DocumentActivityLog>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<DocumentActivityLog>()));

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<PaymentRequest, PaymentRequestDto>(Arg.Any<PaymentRequest>())
            .Returns(ci =>
            {
                var e = ci.Arg<PaymentRequest>();
                return new PaymentRequestDto
                {
                    Id = e.Id,
                    Status = (int)e.Status,
                    OutstandingAmount = e.OutstandingAmount,
                    PaymentEntryId = e.PaymentEntryId,
                };
            });

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<Company, Guid>>().Returns(companyRepo);
        lazy.LazyGetRequiredService<IPaymentEntryAppService>().Returns(peService);
        lazy.LazyGetRequiredService<IRepository<DocumentActivityLog, Guid>>().Returns(logRepo);
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentUser>().Returns(Substitute.For<ICurrentUser>());
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(Substitute.For<ICurrentTenant>());
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);

        var svc = new PaymentRequestAppService(prRepo) { LazyServiceProvider = lazy };

        var firstResult = await svc.PayAsync(pr.Id);
        var secondResult = await svc.PayAsync(pr.Id);

        firstResult.PaymentEntryId.ShouldBe(firstPeId);
        secondResult.PaymentEntryId.ShouldBe(firstPeId);
        secondResult.Status.ShouldBe((int)PaymentRequestStatus.Paid);
        await peService.Received(1).CreateAsync(Arg.Any<CreatePaymentEntryDto>());
        await peService.Received(1).PostAsync(firstPeId);
    }

    [Fact]
    public void BinService_StockLedgerOutgoingRateAndIncludeUomConversion_Pr72201_Pr72202()
    {
        // PR #72201: keep full unrounded outgoing rate before UOM conversion (0.1234 * 1000 == 123.4, not 120)
        var unroundedRate = BinService.CalculateStockLedgerOutgoingRate(-0.1234m, -1m);
        unroundedRate.ShouldBe(0.1234m);
        BinService.ConvertReportValueToIncludeUom(unroundedRate, 1000m, isRate: true).ShouldBe(123.4m);

        // Positive or zero qty has no outgoing rate
        BinService.CalculateStockLedgerOutgoingRate(50m, 5m).ShouldBe(0m);
        BinService.CalculateStockLedgerOutgoingRate(0m, 0m).ShouldBe(0m);

        // PR #72202: missing or non-positive conversion factor returns null (blank cell) instead of defaulting to 1.0
        BinService.ConvertReportValueToIncludeUom(25m, null, isRate: false).ShouldBeNull();
        BinService.ConvertReportValueToIncludeUom(25m, 0m, isRate: true).ShouldBeNull();
        BinService.ConvertReportValueToIncludeUom(25m, -2m, isRate: false).ShouldBeNull();

        // Valid qty conversion divides by conversion factor
        BinService.ConvertReportValueToIncludeUom(100m, 10m, isRate: false).ShouldBe(10m);
    }
}
