using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.CRM;
using MyERP.CRM.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Emailing;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Volo.Abp.ObjectMapping;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 80:
/// - ShipmentAppService.CreateAsync converts FX DeliveryNote GrandTotal via ExchangeRate.
/// - MasterProductionScheduleAppService.FetchSalesOrdersAsync converts FX SalesOrder GrandTotal
///   to base currency via ExchangeRate.
/// - DeliveryTripAppService.GetStopsFromDeliveryNotesAsync converts FX DeliveryNote GrandTotal
///   to base currency via ExchangeRate.
/// </summary>
public class UpstreamBatch80ParityTests
{
    [Fact]
    public async Task ShipmentAndDeliveryTrip_FxDeliveryNote_ConvertsGrandTotalToBase()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var customer = new Customer(customerId, companyId, "US Buyer") { Address = "123 Export St" };

        // USD DeliveryNote: 2 * 100 USD @ 4.5 = 900 MYR
        var usdDn = new DeliveryNote(Guid.NewGuid(), companyId, customerId, warehouseId, "DN-SHIP-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            ShippingAddress = "Port Klang",
        };
        usdDn.AddItem(itemId, "Export Widget", 2m, 100m, 0m);
        usdDn.Submit();

        // 1. ShipmentAppService.CreateAsync
        Shipment? insertedShipment = null;
        var shipRepo = Substitute.For<IRepository<Shipment, Guid>>();
        shipRepo.InsertAsync(Arg.Do<Shipment>(s => insertedShipment = s), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<Shipment>()));
        var numGen = Substitute.For<IDocumentNumberGenerator>();
        numGen.GenerateAsync("SHIP", companyId).Returns("SHIP-0001");
        var dnRepo = Substitute.For<IRepository<DeliveryNote, Guid>>();
        dnRepo.FindAsync(usdDn.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<DeliveryNote?>(usdDn));
        dnRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdDn }.AsQueryable()));
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { customer }.AsQueryable()));

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var currentTenant = Substitute.For<ICurrentTenant>();

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<DeliveryNote, Guid>>().Returns(dnRepo);
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(currentTenant);

        var shipmentSvc = new ShipmentAppService(shipRepo, numGen) { LazyServiceProvider = lazy };
        await shipmentSvc.CreateAsync(new CreateShipmentDto
        {
            CompanyId = companyId,
            PickupDate = today,
            DeliveryNoteIds = new List<Guid> { usdDn.Id },
        });
        insertedShipment.ShouldNotBeNull();
        insertedShipment.DeliveryNotes.ShouldHaveSingleItem().GrandTotal.ShouldBe(900m);

        // 2. DeliveryTripAppService.GetStopsFromDeliveryNotesAsync
        var tripSvc = new DeliveryTripAppService(
            Substitute.For<IRepository<DeliveryTrip, Guid>>(),
            dnRepo,
            custRepo,
            Substitute.For<IEmailSender>());
        var stops = await tripSvc.GetStopsFromDeliveryNotesAsync(new GetStopsFromDeliveryNotesInput
        {
            CompanyId = companyId,
            DeliveryNoteIds = new List<Guid> { usdDn.Id },
        });
        stops.ShouldHaveSingleItem().GrandTotal.ShouldBe(900m);
    }

    [Fact]
    public async Task MasterProductionSchedule_FetchSalesOrders_ConvertsFxGrandTotalToBase()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var schedule = new MasterProductionSchedule(
            Guid.NewGuid(), companyId, "MPS-0001", today, today.AddDays(30));

        // Open USD SalesOrder: 3 * 100 USD @ 4.0 = 1200 MYR
        var usdSo = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-MPS-USD", today)
        {
            DeliveryDate = today.AddDays(5),
            CurrencyCode = "USD",
            ExchangeRate = 4.0m,
        };
        usdSo.AddItem(itemId, "Export Widget", 3m, 100m, 0m);
        usdSo.Submit();

        var mpsRepo = Substitute.For<IRepository<MasterProductionSchedule, Guid>>();
        mpsRepo.GetAsync(schedule.Id, true, Arg.Any<CancellationToken>()).Returns(Task.FromResult(schedule));
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesOrder, object>>[]>())
            .Returns(Task.FromResult(new[] { usdSo }.AsQueryable()));

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<MasterProductionSchedule, MasterProductionScheduleDto>(Arg.Any<MasterProductionSchedule>())
            .Returns(ci => new MasterProductionScheduleDto { Id = ci.Arg<MasterProductionSchedule>().Id });

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);

        var mpsSvc = new MasterProductionScheduleAppService(
            mpsRepo,
            soRepo,
            Substitute.For<IRepository<MaterialRequest, Guid>>(),
            Substitute.For<IRepository<ProductionPlan, Guid>>(),
            Substitute.For<IRepository<BillOfMaterials, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            null!)
        {
            LazyServiceProvider = lazy,
        };

        await mpsSvc.FetchSalesOrdersAsync(schedule.Id, new FetchSalesOrdersDto());

        schedule.SalesOrders.ShouldHaveSingleItem().GrandTotal.ShouldBe(1200m);
    }
}
