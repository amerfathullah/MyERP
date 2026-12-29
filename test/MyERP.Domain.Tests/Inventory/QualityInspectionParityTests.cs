using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Dtos;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using MyERP.Settings;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Volo.Abp.ObjectMapping;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP.Inventory;

public class QualityInspectionParityTests
{
    private static QualityInspection CreateSubmittedAcceptedQi(
        Guid companyId, Guid itemId, InspectionType type, string referenceType, Guid referenceId)
    {
        var qi = new QualityInspection(Guid.NewGuid(), companyId, itemId, type, DateTime.Today)
        {
            ReferenceType = referenceType,
            ReferenceId = referenceId,
            SampleSize = 1m,
        };
        qi.AddReading("Visual", "OK", null, null, "OK", manualInspection: true, status: InspectionStatus.Accepted);
        qi.Submit();
        return qi;
    }

    [Fact]
    public async Task ValidateForDeliveryNote_RejectsIncomingQiAndAcceptsOutgoingQi()
    {
        var dnId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var companyId = Guid.NewGuid();

        var item = new Item(itemId, companyId, "ITEM-QI", "Inspected Widget", ItemType.Goods)
        {
            InspectionRequiredBeforeDelivery = true,
        };

        var incomingQi = CreateSubmittedAcceptedQi(companyId, itemId, InspectionType.Incoming, "DeliveryNote", dnId);
        var qis = new List<QualityInspection> { incomingQi };

        var qiRepo = Substitute.For<IRepository<QualityInspection, Guid>>();
        qiRepo.GetQueryableAsync().Returns(_ => Task.FromResult(qis.AsQueryable()));

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetListAsync(Arg.Any<Expression<Func<Item, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Item> { item }));

        var settings = Substitute.For<ISettingProvider>();
        settings.GetOrNullAsync(Arg.Any<string>()).Returns(Task.FromResult<string?>(null));

        var svc = new QualityInspectionEnforcementService(qiRepo, itemRepo, settings);

        // Incoming QI must NOT satisfy Outgoing DeliveryNote requirement
        var ex = await Should.ThrowAsync<BusinessException>(() =>
            svc.ValidateForDeliveryNoteAsync(dnId, new[] { itemId }, null));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.QualityInspectionRequired);

        // Adding a matching Outgoing Accepted QI satisfies the check
        qis.Add(CreateSubmittedAcceptedQi(companyId, itemId, InspectionType.Outgoing, "DeliveryNote", dnId));

        await svc.ValidateForDeliveryNoteAsync(dnId, new[] { itemId }, null);
    }

    [Fact]
    public async Task ValidateForPurchaseInvoiceAndSubcontractingReceipt_EnforceIncomingQiAndHonorAllowAfterSetting()
    {
        var piId = Guid.NewGuid();
        var scrId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var companyId = Guid.NewGuid();

        var item = new Item(itemId, companyId, "ITEM-IN", "Raw Material", ItemType.Goods)
        {
            InspectionRequiredBeforePurchase = true,
        };

        var qis = new List<QualityInspection>();
        var qiRepo = Substitute.For<IRepository<QualityInspection, Guid>>();
        qiRepo.GetQueryableAsync().Returns(_ => Task.FromResult(qis.AsQueryable()));

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetListAsync(Arg.Any<Expression<Func<Item, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Item> { item }));

        var settings = Substitute.For<ISettingProvider>();
        settings.GetOrNullAsync(MyERPSettings.Stock.AllowToMakeQualityInspectionAfterPurchaseOrDelivery)
            .Returns(Task.FromResult<string?>("false"));
        settings.GetOrNullAsync(MyERPSettings.Stock.ActionIfQualityInspectionNotSubmitted)
            .Returns(Task.FromResult<string?>("Stop"));

        var svc = new QualityInspectionEnforcementService(qiRepo, itemRepo, settings);

        (await Should.ThrowAsync<BusinessException>(() =>
            svc.ValidateForPurchaseInvoiceAsync(piId, new[] { itemId }, null)))
            .Code.ShouldBe(MyERPDomainErrorCodes.QualityInspectionRequired);

        (await Should.ThrowAsync<BusinessException>(() =>
            svc.ValidateForSubcontractingReceiptAsync(scrId, new[] { itemId }, null)))
            .Code.ShouldBe(MyERPDomainErrorCodes.QualityInspectionRequired);

        // Allow after purchase/delivery bypasses pre-submit block for both PI and SCR
        settings.GetOrNullAsync(MyERPSettings.Stock.AllowToMakeQualityInspectionAfterPurchaseOrDelivery)
            .Returns(Task.FromResult<string?>("true"));

        await svc.ValidateForPurchaseInvoiceAsync(piId, new[] { itemId }, null);
        await svc.ValidateForSubcontractingReceiptAsync(scrId, new[] { itemId }, null);
    }

    [Fact]
    public async Task QualityInspectionAppService_AllowsCreatingQiForSubmittedStockEntry_BlocksPosted()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var whId = Guid.NewGuid();

        var se = new StockEntry(Guid.NewGuid(), companyId, StockEntryType.MaterialIssue, DateTime.Today)
        {
            EntryNumber = "SE-001",
        };
        se.AddItem(itemId, 5m, sourceWarehouseId: whId, valuationRate: 10m);
        se.Submit(); // Draft -> Submitted (QI enforcement fires on PostAsync, not SubmitAsync)

        var qiRepo = Substitute.For<IRepository<QualityInspection, Guid>>();
        qiRepo.InsertAsync(Arg.Any<QualityInspection>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<QualityInspection>()));

        var seRepo = Substitute.For<IRepository<StockEntry, Guid>>();
        seRepo.FindAsync(se.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<StockEntry?>(se));

        var item = new Item(itemId, companyId, "W-1", "Widget", ItemType.Goods)
        {
            InspectionRequiredBeforeDelivery = true,
        };
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.FindAsync(itemId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Item?>(item));
        itemRepo.GetListAsync(Arg.Any<Expression<Func<Item, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Item> { item }));

        var restrictionRepo = Substitute.For<IRepository<CompanyRestrictionEntry, Guid>>();
        restrictionRepo.GetListAsync(Arg.Any<Expression<Func<CompanyRestrictionEntry, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<CompanyRestrictionEntry>()));

        var settings = Substitute.For<ISettingProvider>();
        settings.GetOrNullAsync(MyERPSettings.Stock.AllowToMakeQualityInspectionAfterPurchaseOrDelivery)
            .Returns(Task.FromResult<string?>("false"));

        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<QualityInspection, QualityInspectionDto>(Arg.Any<QualityInspection>())
            .Returns(ci => new QualityInspectionDto
            {
                Id = ci.Arg<QualityInspection>().Id,
                ReferenceType = ci.Arg<QualityInspection>().ReferenceType,
                ReferenceId = ci.Arg<QualityInspection>().ReferenceId,
            });

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());

        var numGen = Substitute.For<IDocumentNumberGenerator>();
        numGen.GenerateAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<DateTime?>())
            .Returns(Task.FromResult("QI-2026-0001"));

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<ItemTransactionValidationService>()
            .Returns(new ItemTransactionValidationService(itemRepo));
        lazy.LazyGetRequiredService<CompanyRestrictionValidationService>()
            .Returns(new CompanyRestrictionValidationService(
                restrictionRepo,
                itemRepo,
                Substitute.For<IRepository<Customer, Guid>>(),
                Substitute.For<IRepository<Supplier, Guid>>(),
                Substitute.For<IRepository<Account, Guid>>(),
                Substitute.For<IRepository<Warehouse, Guid>>()));
        lazy.LazyGetRequiredService<IRepository<StockEntry, Guid>>().Returns(seRepo);
        lazy.LazyGetRequiredService<IRepository<Item, Guid>>().Returns(itemRepo);
        lazy.LazyGetRequiredService<ISettingProvider>().Returns(settings);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);
        lazy.LazyGetService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(Substitute.For<ICurrentTenant>());

        var appService = new QualityInspectionAppService(qiRepo, numGen)
        {
            LazyServiceProvider = lazy,
        };

        // Submitted StockEntry MUST allow QI creation (prevents Submit -> Post deadlock)
        var created = await appService.CreateAsync(new CreateQualityInspectionDto
        {
            CompanyId = companyId,
            InspectionType = InspectionType.Outgoing,
            ReferenceType = "StockEntry",
            ReferenceId = se.Id,
            ItemId = itemId,
            SampleSize = 1m,
        });
        created.ReferenceId.ShouldBe(se.Id);

        // Once Posted, QI creation is blocked when AllowToMakeQualityInspectionAfterPurchaseOrDelivery is false
        se.Post();
        var ex = await Should.ThrowAsync<BusinessException>(() => appService.CreateAsync(new CreateQualityInspectionDto
        {
            CompanyId = companyId,
            InspectionType = InspectionType.Outgoing,
            ReferenceType = "StockEntry",
            ReferenceId = se.Id,
            ItemId = itemId,
            SampleSize = 1m,
        }));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.QualityInspectionNotAllowedAfterSubmission);
    }
}
