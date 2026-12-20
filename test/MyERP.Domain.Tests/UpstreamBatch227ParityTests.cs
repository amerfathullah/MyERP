using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Dtos;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.Linq;
using Volo.Abp.ObjectMapping;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Batch 227 parity tests covering:
/// - ERPNext PR #72226: WorkOrder user-picked header source warehouse overrides BOM item warehouse
/// - ERPNext PR #71712: PurchaseInvoice standalone paid debit note defaults negative paid amount
/// - ERPNext PR #72288: PurchaseInvoice/SalesInvoice validate write-off magnitude against invoice total
/// - ERPNext PR #72083: CashierClosing includes timestamped same-day invoices and excludes Rejected status
/// - ERPNext PR #72269: QualityInspection for JobCard inspects semi-finished good and rejects cancelled/mismatch
/// </summary>
public class UpstreamBatch227ParityTests
{
    [Fact]
    public void WorkOrder_ResolveRequiredItemSourceWarehouse_UserPickOverridesBomItemWarehouse_PR72226()
    {
        var bomDefaultWh = Guid.NewGuid();
        var bomItemWh = Guid.NewGuid();
        var userPickedWh = Guid.NewGuid();
        var itemDefaultWh = Guid.NewGuid();

        // User changed header source warehouse away from BOM default -> header wins over BOM item warehouse
        WorkOrder.ResolveRequiredItemSourceWarehouse(
            headerSourceWarehouseId: userPickedWh,
            bomDefaultSourceWarehouseId: bomDefaultWh,
            bomItemSourceWarehouseId: bomItemWh,
            itemDefaultWarehouseId: itemDefaultWh)
            .ShouldBe(userPickedWh);

        // Header still equals BOM default -> BOM item warehouse wins
        WorkOrder.ResolveRequiredItemSourceWarehouse(
            headerSourceWarehouseId: bomDefaultWh,
            bomDefaultSourceWarehouseId: bomDefaultWh,
            bomItemSourceWarehouseId: bomItemWh,
            itemDefaultWarehouseId: itemDefaultWh)
            .ShouldBe(bomItemWh);

        // BOM default is null, user picked header -> header wins over BOM item warehouse
        WorkOrder.ResolveRequiredItemSourceWarehouse(
            headerSourceWarehouseId: userPickedWh,
            bomDefaultSourceWarehouseId: null,
            bomItemSourceWarehouseId: bomItemWh,
            itemDefaultWarehouseId: itemDefaultWh)
            .ShouldBe(userPickedWh);

        // Both header and BOM item null -> falls back to item default
        WorkOrder.ResolveRequiredItemSourceWarehouse(
            headerSourceWarehouseId: null,
            bomDefaultSourceWarehouseId: null,
            bomItemSourceWarehouseId: null,
            itemDefaultWarehouseId: itemDefaultWh)
            .ShouldBe(itemDefaultWh);
    }

    [Fact]
    public void PurchaseInvoice_ComputeDefaultPaidAmountInInvoiceCurrency_SupportsNegativeStandaloneDebitNote_PR71712()
    {
        // Standalone paid FX debit note (USD invoice, MYR payable account, rate 4.50, outstanding -450 MYR)
        var fx = PurchaseInvoice.ComputeDefaultPaidAmountInInvoiceCurrency(
            outstandingAmount: -450m,
            partyAccountCurrency: "MYR",
            invoiceCurrency: "USD",
            conversionRate: 4.50m);

        fx.PaidAmount.ShouldBe(-100m);
        fx.BasePaidAmount.ShouldBe(-450m);
        fx.RemainingOutstanding.ShouldBe(0m);

        // Same-currency standalone paid debit note
        var same = PurchaseInvoice.ComputeDefaultPaidAmountInInvoiceCurrency(
            outstandingAmount: -125.50m,
            partyAccountCurrency: "MYR",
            invoiceCurrency: "MYR",
            conversionRate: 1m);

        same.PaidAmount.ShouldBe(-125.50m);
        same.BasePaidAmount.ShouldBe(-125.50m);
        same.RemainingOutstanding.ShouldBe(0m);

        // Zero outstanding stays zero
        var zero = PurchaseInvoice.ComputeDefaultPaidAmountInInvoiceCurrency(
            outstandingAmount: 0m,
            partyAccountCurrency: "MYR",
            invoiceCurrency: "MYR",
            conversionRate: 1m);

        zero.PaidAmount.ShouldBe(0m);
        zero.BasePaidAmount.ShouldBe(0m);
        zero.RemainingOutstanding.ShouldBe(0m);
    }

    [Fact]
    public void Invoice_ValidateWriteOffAmount_ComparesMagnitudeAgainstEffectiveTotal_PR72288()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var pi = new PurchaseInvoice(Guid.NewGuid(), companyId, Guid.NewGuid(), "PI-WO-1", DateTime.UtcNow.Date);
        pi.AddItem(itemId, "Goods", 1m, 100.40m, 0m);
        pi.DisableRoundedTotal = false;
        pi.ApplyRounding(); // RoundedTotal = 100

        // Up to effective total passes
        Should.NotThrow(() => pi.ValidateWriteOffAmount(100m));
        // Exceeding rounded total fails
        var piEx = Should.Throw<BusinessException>(() => pi.ValidateWriteOffAmount(100.50m));
        piEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        piEx.Data["detail"]!.ToString()!.ShouldContain("100.00");

        // Negative return debit note validates by absolute value
        var piReturn = new PurchaseInvoice(Guid.NewGuid(), companyId, Guid.NewGuid(), "PI-RET-1", DateTime.UtcNow.Date)
        {
            IsReturn = true,
            DisableRoundedTotal = true,
        };
        piReturn.AddItem(itemId, "Return Goods", -1m, 200m, 0m); // GrandTotal = -200
        Should.NotThrow(() => piReturn.ValidateWriteOffAmount(-200m));
        Should.Throw<BusinessException>(() => piReturn.ValidateWriteOffAmount(-201m));

        // SalesInvoice mirrors the exact magnitude guard
        var si = new SalesInvoice(Guid.NewGuid(), companyId, Guid.NewGuid(), "SI-WO-1", DateTime.UtcNow.Date)
        {
            DisableRoundedTotal = true,
        };
        si.AddItem(itemId, "Service", 1m, 150m, 0m);
        Should.NotThrow(() => si.ValidateWriteOffAmount(150m));
        Should.Throw<BusinessException>(() => si.ValidateWriteOffAmount(150.01m));
    }

    [Fact]
    public async Task CashierClosingAppService_CalculateShiftTotals_IncludesTimestampedInvoicesAndExcludesRejected_PR72083()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var cashierId = Guid.NewGuid();
        var shiftDay = new DateTime(2026, 12, 20);
        var shiftTime = shiftDay.AddHours(11).AddMinutes(30);

        // Timestamped same-day posted invoice: 100 MYR, 40 paid, 60 outstanding
        var timestampedPosted = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-POS-TS", shiftDay.AddHours(11).AddMinutes(30))
        {
            AmountPaid = 40m,
        };
        timestampedPosted.AddItem(itemId, "POS Item", 1m, 100m, 0m);
        timestampedPosted.Submit();
        timestampedPosted.Post();
        typeof(SalesInvoice).GetProperty("CreatorId")!.SetValue(timestampedPosted, cashierId);
        typeof(SalesInvoice).GetProperty("CreationTime")!.SetValue(timestampedPosted, shiftTime);

        // Rejected invoice must be excluded
        var rejectedInv = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-POS-REJ", shiftDay.AddHours(11))
        {
            AmountPaid = 200m,
        };
        rejectedInv.AddItem(itemId, "Rejected Item", 1m, 500m, 0m);
        typeof(SalesInvoice).GetProperty("Status")!.SetValue(rejectedInv, DocumentStatus.Rejected);
        typeof(SalesInvoice).GetProperty("CreatorId")!.SetValue(rejectedInv, cashierId);
        typeof(SalesInvoice).GetProperty("CreationTime")!.SetValue(rejectedInv, shiftTime);

        // Next-day invoice at midnight must be excluded
        var nextDayInv = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-POS-NEXT", shiftDay.AddDays(1))
        {
            AmountPaid = 999m,
        };
        nextDayInv.AddItem(itemId, "Next Day", 1m, 999m, 0m);
        nextDayInv.Submit();
        nextDayInv.Post();
        typeof(SalesInvoice).GetProperty("CreatorId")!.SetValue(nextDayInv, cashierId);
        typeof(SalesInvoice).GetProperty("CreationTime")!.SetValue(nextDayInv, shiftTime);

        var closingRepo = Substitute.For<IRepository<CashierClosing, Guid>>();
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { timestampedPosted, rejectedInv, nextDayInv }.AsQueryable()));

        var asyncExecuter = Substitute.For<IAsyncQueryableExecuter>();
        asyncExecuter.ToListAsync(Arg.Any<IQueryable<SalesInvoice>>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<IQueryable<SalesInvoice>>().ToList()));

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IAsyncQueryableExecuter>().Returns(asyncExecuter);

        var svc = new CashierClosingAppService(closingRepo, siRepo) { LazyServiceProvider = lazy };
        var totals = await svc.CalculateShiftTotalsAsync(new CalculateCashierClosingTotalsRequestDto
        {
            Date = shiftDay,
            FromTime = new TimeSpan(8, 0, 0),
            ToTime = new TimeSpan(16, 0, 0),
            UserId = cashierId,
        });

        totals.OutstandingAmount.ShouldBe(60m);
        totals.SuggestedPayments.ShouldHaveSingleItem();
        totals.SuggestedPayments[0].Amount.ShouldBe(40m);
    }

    [Fact]
    public async Task QualityInspectionAppService_JobCard_InspectsSemiFinishedGoodAndRejectsCancelledOrMismatch_PR72269()
    {
        var companyId = Guid.NewGuid();
        var fgItemId = Guid.NewGuid();
        var semiFgItemId = Guid.NewGuid();
        var wrongItemId = Guid.NewGuid();
        var woId = Guid.NewGuid();
        var bomId = Guid.NewGuid();
        var opId = Guid.NewGuid();

        var fgItem = new Item(fgItemId, companyId, "FG-01", "Finished Good", ItemType.Goods);
        var semiFgItem = new Item(semiFgItemId, companyId, "SFG-01", "Semi-Finished Good", ItemType.Goods);
        var wrongItem = new Item(wrongItemId, companyId, "OTHER-01", "Other Item", ItemType.Goods);
        var allItems = new List<Item> { fgItem, semiFgItem, wrongItem };

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(allItems.AsQueryable()));
        itemRepo.GetListAsync(Arg.Any<Expression<Func<Item, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(allItems.Where(ci.Arg<Expression<Func<Item, bool>>>().Compile()).ToList()));
        itemRepo.FindAsync(Arg.Any<Guid>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(allItems.FirstOrDefault(i => i.Id == ci.Arg<Guid>())));

        var restrictionRepo = Substitute.For<IRepository<CompanyRestrictionEntry, Guid>>();
        restrictionRepo.GetQueryableAsync().Returns(Task.FromResult(Enumerable.Empty<CompanyRestrictionEntry>().AsQueryable()));
        restrictionRepo.GetListAsync(Arg.Any<Expression<Func<CompanyRestrictionEntry, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<CompanyRestrictionEntry>()));

        var itemValidation = new ItemTransactionValidationService(itemRepo);
        var companyRestriction = new CompanyRestrictionValidationService(
            restrictionRepo,
            itemRepo,
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<Account, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>());

        var wo = new WorkOrder(woId, companyId, "WO-001", fgItemId, bomId, 5m);
        var woRepo = Substitute.For<IRepository<WorkOrder, Guid>>();
        woRepo.FindAsync(woId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<WorkOrder?>(wo));

        var semiFgJcId = Guid.NewGuid();
        var semiFgJc = new JobCard(semiFgJcId, companyId, woId, opId, 5m, sequenceId: 1)
        {
            FinishedGoodItemId = semiFgItemId,
        };
        semiFgJc.ResolveProducedItemId(fgItemId).ShouldBe(semiFgItemId);

        var finalJcId = Guid.NewGuid();
        var finalJc = new JobCard(finalJcId, companyId, woId, opId, 5m, sequenceId: 2);
        finalJc.ResolveProducedItemId(fgItemId).ShouldBe(fgItemId);

        var cancelledJcId = Guid.NewGuid();
        var cancelledJc = new JobCard(cancelledJcId, companyId, woId, opId, 5m, sequenceId: 3);
        cancelledJc.Cancel();

        var jcRepo = Substitute.For<IRepository<JobCard, Guid>>();
        jcRepo.FindAsync(semiFgJcId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<JobCard?>(semiFgJc));
        jcRepo.FindAsync(finalJcId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<JobCard?>(finalJc));
        jcRepo.FindAsync(cancelledJcId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<JobCard?>(cancelledJc));

        var settings = Substitute.For<ISettingProvider>();
        settings.GetOrNullAsync(MyERP.Settings.MyERPSettings.Stock.AllowToMakeQualityInspectionAfterPurchaseOrDelivery)
            .Returns(Task.FromResult<string?>("false"));

        var templateRepo = Substitute.For<IRepository<QualityInspectionTemplate, Guid>>();
        templateRepo.WithDetailsAsync().Returns(Task.FromResult(Enumerable.Empty<QualityInspectionTemplate>().AsQueryable()));

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());

        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<QualityInspection, QualityInspectionDto>(Arg.Any<QualityInspection>())
            .Returns(ci => new QualityInspectionDto
            {
                Id = ci.Arg<QualityInspection>().Id,
                ItemId = ci.Arg<QualityInspection>().ItemId,
                ReferenceType = ci.Arg<QualityInspection>().ReferenceType,
                ReferenceId = ci.Arg<QualityInspection>().ReferenceId,
            });

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<ItemTransactionValidationService>().Returns(itemValidation);
        lazy.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(companyRestriction);
        lazy.LazyGetRequiredService<IRepository<JobCard, Guid>>().Returns(jcRepo);
        lazy.LazyGetService<IRepository<WorkOrder, Guid>>().Returns(woRepo);
        lazy.LazyGetRequiredService<IRepository<Item, Guid>>().Returns(itemRepo);
        lazy.LazyGetRequiredService<IRepository<QualityInspectionTemplate, Guid>>().Returns(templateRepo);
        lazy.LazyGetRequiredService<ISettingProvider>().Returns(settings);
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);
        lazy.LazyGetService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);

        var qiRepo = Substitute.For<IRepository<QualityInspection, Guid>>();
        var numGen = Substitute.For<IDocumentNumberGenerator>();
        numGen.GenerateAsync("QI", companyId).Returns(Task.FromResult("QI-0001"));

        var svc = new QualityInspectionAppService(qiRepo, numGen) { LazyServiceProvider = lazy };

        // Cancelled JobCard is rejected
        var cancelledEx = await Should.ThrowAsync<BusinessException>(() => svc.CreateAsync(new CreateQualityInspectionDto
        {
            CompanyId = companyId,
            ItemId = fgItemId,
            InspectionType = InspectionType.InProcess,
            InspectionDate = DateTime.UtcNow.Date,
            ReferenceType = "JobCard",
            ReferenceId = cancelledJcId,
        }));
        cancelledEx.Data["detail"]!.ToString()!.ShouldContain("cancelled");

        // Semi-FG JobCard rejects QI against the Work Order's final production item
        var mismatchEx = await Should.ThrowAsync<BusinessException>(() => svc.CreateAsync(new CreateQualityInspectionDto
        {
            CompanyId = companyId,
            ItemId = fgItemId,
            InspectionType = InspectionType.InProcess,
            InspectionDate = DateTime.UtcNow.Date,
            ReferenceType = "JobCard",
            ReferenceId = semiFgJcId,
        }));
        mismatchEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        mismatchEx.Data["expectedItemId"].ShouldBe(semiFgItemId);

        // Semi-FG JobCard accepts QI against its semi-finished good
        var semiFgDto = await svc.CreateAsync(new CreateQualityInspectionDto
        {
            CompanyId = companyId,
            ItemId = semiFgItemId,
            InspectionType = InspectionType.InProcess,
            InspectionDate = DateTime.UtcNow.Date,
            ReferenceType = "JobCard",
            ReferenceId = semiFgJcId,
        });
        semiFgDto.ItemId.ShouldBe(semiFgItemId);

        // Final-op JobCard (no FinishedGoodItemId) rejects unrelated item and accepts WO ItemId
        await Should.ThrowAsync<BusinessException>(() => svc.CreateAsync(new CreateQualityInspectionDto
        {
            CompanyId = companyId,
            ItemId = wrongItemId,
            InspectionType = InspectionType.InProcess,
            InspectionDate = DateTime.UtcNow.Date,
            ReferenceType = "JobCard",
            ReferenceId = finalJcId,
        }));

        var finalDto = await svc.CreateAsync(new CreateQualityInspectionDto
        {
            CompanyId = companyId,
            ItemId = fgItemId,
            InspectionType = InspectionType.InProcess,
            InspectionDate = DateTime.UtcNow.Date,
            ReferenceType = "JobCard",
            ReferenceId = finalJcId,
        });
        finalDto.ItemId.ShouldBe(fgItemId);
    }
}
