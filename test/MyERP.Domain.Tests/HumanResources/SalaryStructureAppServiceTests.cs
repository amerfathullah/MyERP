using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.HumanResources.Entities;
using MyERP.Shared;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Volo.Abp.ObjectMapping;
using Xunit;

namespace MyERP.HumanResources;

public class SalaryStructureAppServiceTests
{
    private static (SalaryStructureAppService Service, List<SalaryStructure> Store) CreateService(
        List<SalaryComponent>? components = null)
    {
        var store = new List<SalaryStructure>();
        var repo = Substitute.For<IRepository<SalaryStructure, Guid>>();
        repo.WithDetailsAsync().Returns(_ => Task.FromResult(store.AsQueryable()));
        repo.GetQueryableAsync().Returns(_ => Task.FromResult(store.AsQueryable()));
        repo.GetAsync(Arg.Any<Guid>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(store.First(x => x.Id == ci.ArgAt<Guid>(0))));
        repo.InsertAsync(Arg.Any<SalaryStructure>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var entity = ci.ArgAt<SalaryStructure>(0);
                store.Add(entity);
                return Task.FromResult(entity);
            });
        repo.UpdateAsync(Arg.Any<SalaryStructure>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.ArgAt<SalaryStructure>(0)));

        var compRepo = Substitute.For<IRepository<SalaryComponent, Guid>>();
        var compList = components ?? new List<SalaryComponent>();
        compRepo.GetListAsync(Arg.Any<Expression<Func<SalaryComponent, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var pred = ci.ArgAt<Expression<Func<SalaryComponent, bool>>>(0).Compile();
                return Task.FromResult(compList.Where(pred).ToList());
            });

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());

        var currentTenant = Substitute.For<ICurrentTenant>();
        currentTenant.Id.Returns((Guid?)null);

        var mapper = Substitute.For<IObjectMapper>();
        var realMapper = new SalaryStructureMapper();
        mapper.Map<SalaryStructure, SalaryStructureDto>(Arg.Any<SalaryStructure>())
            .Returns(ci => realMapper.Map(ci.ArgAt<SalaryStructure>(0)));

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(currentTenant);
        lazy.LazyGetService<ICurrentTenant>(Arg.Any<Func<IServiceProvider, object>>()).Returns(currentTenant);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);
        lazy.LazyGetService<IRepository<SalaryComponent, Guid>>().Returns(compRepo);

        var service = new SalaryStructureAppService(repo)
        {
            LazyServiceProvider = lazy,
        };

        return (service, store);
    }

    [Fact]
    public async Task CreateAndUpdate_ResolvesComponentTypes_ReplacesDetails_AndRespectsIsActive()
    {
        var companyId = Guid.NewGuid();
        var epf = new SalaryComponent(Guid.NewGuid(), "EPF Employee", SalaryComponentType.Deduction);
        var basic = new SalaryComponent(Guid.NewGuid(), "Basic Salary", SalaryComponentType.Earning);
        var (service, _) = CreateService(new List<SalaryComponent> { epf, basic });

        var created = await service.CreateAsync(new CreateSalaryStructureDto
        {
            CompanyId = companyId,
            Name = "Standard Staff",
            PayrollFrequency = "Monthly",
            Details =
            [
                new CreateSalaryStructureDetailDto
                {
                    SalaryComponentId = basic.Id,
                    ComponentName = "Basic Salary",
                    Amount = 4000m,
                },
                new CreateSalaryStructureDetailDto
                {
                    SalaryComponentId = epf.Id,
                    ComponentName = string.Empty,
                    Amount = 0m,
                    Formula = "B * 0.11",
                    Condition = "base > 0",
                    IsStatisticalComponent = true,
                },
            ],
        });

        created.Details.Length.ShouldBe(2);
        created.Details[0].ComponentType.ShouldBe(SalaryComponentType.Earning);
        created.Details[0].IsFormulaBasedAmount.ShouldBeFalse();
        created.Details[1].ComponentName.ShouldBe("EPF Employee");
        created.Details[1].ComponentType.ShouldBe(SalaryComponentType.Deduction);
        created.Details[1].IsFormulaBasedAmount.ShouldBeTrue();
        created.Details[1].IsStatisticalComponent.ShouldBeTrue();
        created.Details[1].Condition.ShouldBe("base > 0");

        var updated = await service.UpdateAsync(created.Id, new CreateSalaryStructureDto
        {
            CompanyId = companyId,
            Name = "Standard Staff v2",
            PayrollFrequency = "Weekly",
            IsActive = false,
            Details =
            [
                new CreateSalaryStructureDetailDto
                {
                    SalaryComponentId = Guid.Empty,
                    ComponentName = "PCB Tax",
                    ComponentType = SalaryComponentType.Deduction,
                    Amount = 150m,
                },
            ],
        });

        updated.Name.ShouldBe("Standard Staff v2");
        updated.IsActive.ShouldBeFalse();
        updated.Details.Length.ShouldBe(1);
        updated.Details[0].ComponentName.ShouldBe("PCB Tax");
        updated.Details[0].ComponentType.ShouldBe(SalaryComponentType.Deduction);
    }

    [Fact]
    public async Task GetListAsync_FiltersByCompanyStatusAndSearchTerm()
    {
        var coA = Guid.NewGuid();
        var coB = Guid.NewGuid();
        var (service, _) = CreateService();

        await service.CreateAsync(new CreateSalaryStructureDto { CompanyId = coA, Name = "Executive Monthly", IsActive = true });
        await service.CreateAsync(new CreateSalaryStructureDto { CompanyId = coA, Name = "Legacy Weekly", IsActive = false });
        await service.CreateAsync(new CreateSalaryStructureDto { CompanyId = coB, Name = "Executive OtherCo", IsActive = true });

        var coAResult = await service.GetListAsync(new CompanyFilteredPagedRequestDto
        {
            CompanyId = coA,
            Status = "Active",
            Filter = "exec",
            MaxResultCount = 20,
        });

        coAResult.TotalCount.ShouldBe(1);
        coAResult.Items[0].Name.ShouldBe("Executive Monthly");
    }
}
