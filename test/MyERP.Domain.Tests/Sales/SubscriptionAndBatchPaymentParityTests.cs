using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.BackgroundJobs;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Xunit;

namespace MyERP.Sales;

public class SubscriptionAndBatchPaymentParityTests
{
    [Fact]
    public async Task SubscriptionBillingJob_CatchUpMultipleMissedPeriods_GeneratesAllMissedInvoicesWithCompanyCurrency()
    {
        var companyId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var sub = new Subscription(Guid.NewGuid(), companyId, Guid.NewGuid(), "Customer", new DateTime(2026, 1, 1), "Monthly", tenantId)
        {
            SubscriptionNumber = "CATCH-01",
            CurrentInvoiceStart = new DateTime(2026, 1, 1),
            CurrentInvoiceEnd = new DateTime(2026, 1, 31),
        };
        sub.AddPlan(itemId, 1m, 100m, "Cloud Plan");

        var inserted = new List<SalesInvoice>();
        var subRepo = Substitute.For<IRepository<Subscription, Guid>>();
        subRepo.WithDetailsAsync(Arg.Any<Expression<Func<Subscription, object>>[]>())
            .Returns(Task.FromResult(new[] { sub }.AsQueryable()));

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.InsertAsync(Arg.Do<SalesInvoice>(si => inserted.Add(si)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<SalesInvoice>()));

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new Company(companyId, "USD Co", tenantId) { CurrencyCode = "USD" });

        var glRepost = Substitute.For<GlRepostService>(null!, null!, null!, null!, null!, null!);
        glRepost.RebuildSalesInvoiceGlAsync(Arg.Any<SalesInvoice>()).Returns(Task.FromResult((JournalEntry)null!));
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());

        var job = new SubscriptionBillingJob(
            subRepo,
            siRepo,
            null,
            companyRepo,
            new SubscriptionBillingEngine(subRepo),
            glRepost,
            guidGen,
            NullLogger<SubscriptionBillingJob>.Instance);

        // 3 months behind (Jan, Feb, Mar) -> previously blocked on period 0 by IsWithinLateFireCap
        await job.ExecuteAsync(new SubscriptionBillingJobArgs
        {
            CompanyId = companyId,
            TenantId = tenantId,
            AsOfDate = new DateTime(2026, 4, 15),
        });

        inserted.Count.ShouldBe(3);
        inserted.Select(i => i.InvoiceNumber).ShouldBe(new[]
        {
            "SUB-CATCH-01-20260101",
            "SUB-CATCH-01-20260201",
            "SUB-CATCH-01-20260301",
        });
        inserted.All(i => i.CurrencyCode == "USD").ShouldBeTrue();
    }

    [Fact]
    public async Task SubscriptionBillingJob_SupplierSubscriptionWithoutPiRepo_DoesNotFallThroughToSalesInvoice()
    {
        var companyId = Guid.NewGuid();
        var sub = new Subscription(Guid.NewGuid(), companyId, Guid.NewGuid(), "Supplier", new DateTime(2026, 1, 1), "Monthly")
        {
            SubscriptionNumber = "SUP-01",
        };
        sub.AddPlan(Guid.NewGuid(), 1m, 200m, "Hosting");

        var insertedSi = new List<SalesInvoice>();
        var subRepo = Substitute.For<IRepository<Subscription, Guid>>();
        subRepo.WithDetailsAsync(Arg.Any<Expression<Func<Subscription, object>>[]>())
            .Returns(Task.FromResult(new[] { sub }.AsQueryable()));
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.InsertAsync(Arg.Do<SalesInvoice>(si => insertedSi.Add(si)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<SalesInvoice>()));

        var glRepost = Substitute.For<GlRepostService>(null!, null!, null!, null!, null!, null!);
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());

        var job = new SubscriptionBillingJob(
            subRepo,
            siRepo,
            purchaseInvoiceRepository: null,
            new SubscriptionBillingEngine(subRepo),
            glRepost,
            guidGen,
            NullLogger<SubscriptionBillingJob>.Instance);

        await job.ExecuteAsync(new SubscriptionBillingJobArgs
        {
            CompanyId = companyId,
            AsOfDate = new DateTime(2026, 1, 1),
        });

        insertedSi.ShouldBeEmpty();
    }

    [Fact]
    public async Task BatchPaymentService_PopulatesPaymentNumberCurrencyReceivedAmountExchangeRateAndReferences()
    {
        var companyId = Guid.NewGuid();
        var partyId = Guid.NewGuid();
        var inv1 = Guid.NewGuid();
        var inv2 = Guid.NewGuid();
        var paidFrom = Guid.NewGuid();
        var paidTo = Guid.NewGuid();

        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.InsertAsync(Arg.Any<PaymentEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<PaymentEntry>()));

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new Company(companyId, "SGD Co") { CurrencyCode = "SGD" });

        var seq = 0;
        var numGen = Substitute.For<IDocumentNumberGenerator>();
        numGen.GenerateAsync("PaymentEntry", companyId, Arg.Any<DateTime?>())
            .Returns(_ => Task.FromResult($"PAY-2026-{++seq:D4}"));

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(Substitute.For<ICurrentTenant>());
        lazy.LazyGetService<IDocumentNumberGenerator>().Returns(numGen);

        var service = new BatchPaymentService(peRepo, companyRepo)
        {
            LazyServiceProvider = lazy,
        };

        // 1) Grouped mode
        var groupedResult = await service.CreateBatchPaymentEntriesAsync(new BatchPaymentInput
        {
            CompanyId = companyId,
            PaymentType = PaymentType.Pay,
            PartyType = "Supplier",
            PaidFromAccountId = paidFrom,
            PaidToAccountId = paidTo,
            PostingDate = new DateTime(2026, 5, 1),
            GroupByParty = true,
            Items =
            [
                new BatchPaymentItem { PartyId = partyId, InvoiceId = inv1, InvoiceType = "PurchaseInvoice", TotalAmount = 500m, Outstanding = 500m, Amount = 300m, ExchangeRate = 3.2m },
                new BatchPaymentItem { PartyId = partyId, InvoiceId = inv2, InvoiceType = "PurchaseInvoice", TotalAmount = 400m, Outstanding = 400m, Amount = 400m, ExchangeRate = 3.2m },
            ],
        });

        groupedResult.HasErrors.ShouldBeFalse();
        groupedResult.CreatedEntries.Count.ShouldBe(1);
        var groupedPe = groupedResult.CreatedEntries[0];
        groupedPe.PaymentNumber.ShouldBe("PAY-2026-0001");
        groupedPe.CurrencyCode.ShouldBe("SGD");
        groupedPe.PaidAmount.ShouldBe(700m);
        groupedPe.ReceivedAmount.ShouldBe(700m);
        groupedPe.ExchangeRate.ShouldBe(3.2m);
        groupedPe.SourceExchangeRate.ShouldBe(3.2m);
        groupedPe.TargetExchangeRate.ShouldBe(3.2m);
        groupedPe.References.Count.ShouldBe(2);

        // 2) Ungrouped (single) mode — also populates References + ReceivedAmount + PaymentNumber
        var singleResult = await service.CreateBatchPaymentEntriesAsync(new BatchPaymentInput
        {
            CompanyId = companyId,
            PaymentType = PaymentType.Receive,
            PartyType = "Customer",
            PaidFromAccountId = paidFrom,
            PaidToAccountId = paidTo,
            PostingDate = new DateTime(2026, 5, 2),
            CurrencyCode = "USD",
            GroupByParty = false,
            Items =
            [
                new BatchPaymentItem { PartyId = partyId, InvoiceId = inv1, InvoiceType = "SalesInvoice", TotalAmount = 250m, Outstanding = 250m, Amount = 250m, ExchangeRate = 4.5m },
            ],
        });

        singleResult.HasErrors.ShouldBeFalse();
        singleResult.CreatedEntries.Count.ShouldBe(1);
        var singlePe = singleResult.CreatedEntries[0];
        singlePe.PaymentNumber.ShouldBe("PAY-2026-0002");
        singlePe.CurrencyCode.ShouldBe("USD");
        singlePe.PaidAmount.ShouldBe(250m);
        singlePe.ReceivedAmount.ShouldBe(250m);
        singlePe.ExchangeRate.ShouldBe(4.5m);
        singlePe.References.Count.ShouldBe(1);
        singlePe.References.Single().ReferenceId.ShouldBe(inv1);
        singlePe.TotalAllocatedAmount.ShouldBe(250m);
    }
}
