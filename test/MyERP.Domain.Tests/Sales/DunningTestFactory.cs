using System;
using System.Linq;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using NSubstitute;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;

namespace MyERP.Sales;

public static class DunningTestFactory
{
    public static DunningDraftService CreateDraftService(
        IRepository<Dunning, Guid> dunningRepository,
        IRepository<SalesInvoice, Guid> invoiceRepository,
        DunningType? defaultType = null,
        params PaymentScheduleEntry[] schedules)
    {
        var scheduleRepository = Substitute.For<IRepository<PaymentScheduleEntry, Guid>>();
        scheduleRepository.GetQueryableAsync().Returns(schedules.AsQueryable());
        var typeRepository = Substitute.For<IRepository<DunningType, Guid>>();
        typeRepository.GetQueryableAsync()
            .Returns((defaultType == null ? [] : new[] { defaultType }).AsQueryable());

        var guidGenerator = Substitute.For<IGuidGenerator>();
        guidGenerator.Create().Returns(_ => Guid.NewGuid());
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGenerator);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<IGuidGenerator>()).Returns(guidGenerator);

        return new DunningDraftService(
            dunningRepository,
            invoiceRepository,
            scheduleRepository,
            typeRepository,
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>())
        {
            LazyServiceProvider = lazy,
        };
    }
}
