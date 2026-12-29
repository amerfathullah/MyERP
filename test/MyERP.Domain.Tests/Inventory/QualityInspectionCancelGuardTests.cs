using System;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Dtos;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Settings;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.ObjectMapping;
using Volo.Abp.Settings;
using Volo.Abp.Users;
using Xunit;

namespace MyERP.Inventory;

public class QualityInspectionCancelGuardTests
{
    private static (QualityInspectionAppService Service, IAbpLazyServiceProvider Lazy) CreateService(
        QualityInspection qi)
    {
        var qiRepo = Substitute.For<IRepository<QualityInspection, Guid>>();
        qiRepo.GetAsync(qi.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(qi);
        qiRepo.UpdateAsync(Arg.Any<QualityInspection>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.ArgAt<QualityInspection>(0)));

        var numberGen = Substitute.For<IDocumentNumberGenerator>();
        var settingProvider = Substitute.For<ISettingProvider>();
        settingProvider.GetOrNullAsync(MyERPSettings.Stock.AllowToMakeQualityInspectionAfterPurchaseOrDelivery)
            .Returns("false");

        var activityRepo = Substitute.For<IRepository<DocumentActivityLog, Guid>>();
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var currentUser = Substitute.For<ICurrentUser>();
        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<QualityInspection, QualityInspectionDto>(Arg.Any<QualityInspection>())
            .Returns(ci => new QualityInspectionDto
            {
                Id = ci.ArgAt<QualityInspection>(0).Id,
                DocStatus = ci.ArgAt<QualityInspection>(0).DocStatus,
            });

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<ISettingProvider>().Returns(settingProvider);
        lazy.LazyGetService<ISettingProvider>(Arg.Any<Func<IServiceProvider, object>>()).Returns(settingProvider);
        lazy.LazyGetRequiredService<IRepository<DocumentActivityLog, Guid>>().Returns(activityRepo);
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentUser>().Returns(currentUser);
        lazy.LazyGetService<ICurrentUser>(Arg.Any<Func<IServiceProvider, object>>()).Returns(currentUser);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);

        var service = new QualityInspectionAppService(qiRepo, numberGen)
        {
            LazyServiceProvider = lazy,
        };

        return (service, lazy);
    }

    [Fact]
    public async Task CancelAsync_BlocksWhenLinkedToCompletedWorkOrder()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var woId = Guid.NewGuid();
        var wo = new WorkOrder(woId, companyId, "WO-0001", itemId, Guid.NewGuid(), 10m);
        wo.Submit();
        wo.Start();
        wo.RecordProduction(10m);

        var qi = new QualityInspection(Guid.NewGuid(), companyId, itemId, InspectionType.InProcess, DateTime.UtcNow)
        {
            ReferenceType = "WorkOrder",
            ReferenceId = woId,
            ManualInspection = true,
        };
        qi.AddReading("Visual", "OK", null, null, "OK", false);
        qi.SetStatus(InspectionStatus.Accepted);
        qi.Submit();

        var (service, lazy) = CreateService(qi);
        var woRepo = Substitute.For<IRepository<WorkOrder, Guid>>();
        woRepo.FindAsync(woId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(wo);
        lazy.LazyGetService<IRepository<WorkOrder, Guid>>().Returns(woRepo);

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CancelAsync(qi.Id));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.QualityInspectionNotAllowedAfterSubmission);
    }

    [Fact]
    public async Task CancelAsync_AllowsSubmittedStockEntry_BlocksPostedStockEntry()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var seId = Guid.NewGuid();
        var se = new StockEntry(seId, companyId, StockEntryType.MaterialIssue, DateTime.UtcNow)
        {
            EntryNumber = "SE-0001",
        };
        se.AddItem(itemId, 5m, sourceWarehouseId: Guid.NewGuid());
        se.Submit();

        var qi = new QualityInspection(Guid.NewGuid(), companyId, itemId, InspectionType.Outgoing, DateTime.UtcNow)
        {
            ReferenceType = "StockEntry",
            ReferenceId = seId,
            ManualInspection = true,
        };
        qi.AddReading("Visual", "OK", null, null, "OK", false);
        qi.SetStatus(InspectionStatus.Accepted);
        qi.Submit();

        var (service, lazy) = CreateService(qi);
        var seRepo = Substitute.For<IRepository<StockEntry, Guid>>();
        seRepo.FindAsync(seId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(se);
        lazy.LazyGetService<IRepository<StockEntry, Guid>>().Returns(seRepo);

        var cancelled = await service.CancelAsync(qi.Id);
        cancelled.DocStatus.ShouldBe(DocumentStatus.Cancelled);

        // Once StockEntry is Posted, cancelling a linked QI must be blocked.
        se.Post();
        var qi2 = new QualityInspection(Guid.NewGuid(), companyId, itemId, InspectionType.Outgoing, DateTime.UtcNow)
        {
            ReferenceType = "StockEntry",
            ReferenceId = seId,
            ManualInspection = true,
        };
        qi2.AddReading("Visual", "OK", null, null, "OK", false);
        qi2.SetStatus(InspectionStatus.Accepted);
        qi2.Submit();

        var (service2, lazy2) = CreateService(qi2);
        lazy2.LazyGetService<IRepository<StockEntry, Guid>>().Returns(seRepo);
        var ex = await Should.ThrowAsync<BusinessException>(() => service2.CancelAsync(qi2.Id));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.QualityInspectionNotAllowedAfterSubmission);
    }

    [Fact]
    public async Task CancelAsync_BlocksWhenLinkedToSubmittedSubcontractingReceipt()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var scrId = Guid.NewGuid();
        var scr = new SubcontractingReceipt(scrId, companyId, "SCR-0001", DateTime.UtcNow, Guid.NewGuid(), Guid.NewGuid());
        scr.AddItem(new SubcontractingReceiptItem(Guid.NewGuid(), scrId, itemId, "Widget", 5m, 10m));
        scr.Submit();

        var qi = new QualityInspection(Guid.NewGuid(), companyId, itemId, InspectionType.Incoming, DateTime.UtcNow)
        {
            ReferenceType = "SubcontractingReceipt",
            ReferenceId = scrId,
            ManualInspection = true,
        };
        qi.AddReading("Visual", "OK", null, null, "OK", false);
        qi.SetStatus(InspectionStatus.Accepted);
        qi.Submit();

        var (service, lazy) = CreateService(qi);
        var scrRepo = Substitute.For<IRepository<SubcontractingReceipt, Guid>>();
        scrRepo.FindAsync(scrId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(scr);
        lazy.LazyGetService<IRepository<SubcontractingReceipt, Guid>>().Returns(scrRepo);

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CancelAsync(qi.Id));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.QualityInspectionNotAllowedAfterSubmission);
    }
}
