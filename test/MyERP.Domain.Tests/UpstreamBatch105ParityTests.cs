using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.CRM;
using MyERP.CRM.Entities;
using MyERP.HumanResources.Entities;
using MyERP.Manufacturing;
using MyERP.Manufacturing.Entities;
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

public class UpstreamBatch105ParityTests
{
    private static IAbpLazyServiceProvider BuildLazy()
    {
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var tenant = Substitute.For<ICurrentTenant>();
        tenant.Id.Returns((Guid?)null);
        var user = Substitute.For<ICurrentUser>();
        user.Id.Returns((Guid?)null);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<IGuidGenerator>()).Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(tenant);
        lazy.LazyGetService<ICurrentTenant>(Arg.Any<Func<IServiceProvider, object>>()).Returns(tenant);
        lazy.LazyGetRequiredService<ICurrentUser>().Returns(user);
        return lazy;
    }

    [Fact]
    public async Task Opportunity_Create_AgainstDisabledLead_Throws_PR70604()
    {
        var companyId = Guid.NewGuid();
        var leadId = Guid.NewGuid();
        var lead = new Lead(leadId, companyId, "LEAD-1", "Ali") { Disabled = true, LastName = "Hassan" };

        var leadRepo = Substitute.For<IRepository<Lead, Guid>>();
        leadRepo.FindAsync(leadId).Returns(lead);

        var lazy = BuildLazy();
        lazy.LazyGetRequiredService<IRepository<Lead, Guid>>().Returns(leadRepo);

        var service = new OpportunityAppService(
            Substitute.For<IRepository<Opportunity, Guid>>(),
            Substitute.For<IRepository<Quotation, Guid>>(),
            Substitute.For<IRepository<CompetitorDetail, Guid>>(),
            Substitute.For<IRepository<CrmNote, Guid>>())
        {
            LazyServiceProvider = lazy,
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateOpportunityDto
        {
            CompanyId = companyId,
            LeadId = leadId,
            Title = "Disabled lead deal",
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.PartyDisabled);
        ex.Data["partyType"].ShouldBe("Lead");
        ex.Data["partyName"].ShouldBe("Ali Hassan");
    }

    [Fact]
    public async Task Contract_Create_CopiesTemplateFulfilmentTermsOnlyWhenFulfilmentRequired_PR70604()
    {
        var companyId = Guid.NewGuid();
        var partyId = Guid.NewGuid();

        ContractTemplate BuildTemplate(bool requiresFulfilment)
        {
            var t = new ContractTemplate(Guid.NewGuid(), "Service Agreement") { RequiresFulfilment = requiresFulfilment };
            t.AddFulfilmentTerm(new ContractTemplateFulfilmentTerm(Guid.NewGuid(), t.Id, "Deliver report"));
            return t;
        }

        async Task<Contract> RunAsync(ContractTemplate template)
        {
            var repo = Substitute.For<IRepository<Contract, Guid>>();
            Contract? saved = null;
            repo.InsertAsync(Arg.Do<Contract>(c => saved = c)).Returns(ci => ci.Arg<Contract>());
            var templateRepo = Substitute.For<IRepository<ContractTemplate, Guid>>();
            templateRepo.GetAsync(template.Id).Returns(template);
            var numGen = Substitute.For<IDocumentNumberGenerator>();
            numGen.GenerateAsync("Contract", companyId).Returns("CON-001");

            var service = new ContractAppService(repo, templateRepo, numGen) { LazyServiceProvider = BuildLazy() };
            await service.CreateAsync(new CreateContractDto
            {
                CompanyId = companyId,
                PartyType = "Customer",
                PartyId = partyId,
                StartDate = new DateTime(2026, 12, 1),
                ContractTemplateId = template.Id,
            });
            return saved!;
        }

        (await RunAsync(BuildTemplate(requiresFulfilment: false))).FulfilmentChecklist.ShouldBeEmpty();

        var withFulfilment = await RunAsync(BuildTemplate(requiresFulfilment: true));
        withFulfilment.RequiresFulfilment.ShouldBeTrue();
        withFulfilment.FulfilmentChecklist.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Workstation_Create_DefaultsHolidayListToCompanyDefault_PR70603()
    {
        var companyId = Guid.NewGuid();
        var defaultListId = Guid.NewGuid();

        var holidayLists = new List<HolidayList>
        {
            new(Guid.NewGuid(), companyId, "Old", 2025) { IsDefault = true },
            new(defaultListId, companyId, "Current", 2026) { IsDefault = true },
            new(Guid.NewGuid(), companyId, "NotDefault", 2027) { IsDefault = false },
        };
        var hlRepo = Substitute.For<IRepository<HolidayList, Guid>>();
        hlRepo.GetQueryableAsync().Returns(holidayLists.AsQueryable());

        var wsRepo = Substitute.For<IRepository<Workstation, Guid>>();
        Workstation? saved = null;
        wsRepo.InsertAsync(Arg.Do<Workstation>(w => saved = w)).Returns(ci => ci.Arg<Workstation>());
        var activityRepo = Substitute.For<IRepository<MyERP.Core.Entities.DocumentActivityLog, Guid>>();

        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<Workstation, WorkstationDto>(Arg.Any<Workstation>()).Returns(new WorkstationDto());

        var lazy = BuildLazy();
        lazy.LazyGetService<IRepository<HolidayList, Guid>>().Returns(hlRepo);
        lazy.LazyGetRequiredService<IRepository<MyERP.Core.Entities.DocumentActivityLog, Guid>>().Returns(activityRepo);
        lazy.LazyGetService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);

        var service = new WorkstationAppService(wsRepo, Substitute.For<IRepository<WorkstationType, Guid>>())
        {
            LazyServiceProvider = lazy,
        };

        await service.CreateAsync(new CreateWorkstationDto { CompanyId = companyId, Name = "Lathe 1" });

        saved.ShouldNotBeNull();
        saved!.HolidayListId.ShouldBe(defaultListId); // latest default list for the company
    }
}
