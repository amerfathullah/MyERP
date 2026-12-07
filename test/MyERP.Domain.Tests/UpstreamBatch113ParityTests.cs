using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.CRM;
using MyERP.CRM.Entities;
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
using Volo.Abp.MultiTenancy;
using Volo.Abp.ObjectMapping;
using Volo.Abp.Users;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch113ParityTests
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

    private static void RegisterMapper<TEntity, TDto>(IAbpLazyServiceProvider lazy, TDto dto)
    {
        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<TEntity, TDto>(Arg.Any<TEntity>()).Returns(dto);
        lazy.LazyGetService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
    }

    [Fact]
    public async Task Contract_Create_AppliesTemplateOnlyWhenTermsBlank_Commit0da5e761b1()
    {
        var companyId = Guid.NewGuid();
        var partyId = Guid.NewGuid();
        var templateId = Guid.NewGuid();

        var template = new ContractTemplate(templateId, "Enterprise SLA")
        {
            ContractTerms = "Standard SLA terms",
            RequiresFulfilment = true,
        };
        template.AddFulfilmentTerm(new ContractTemplateFulfilmentTerm(Guid.NewGuid(), templateId, "Deliver onboarding kit"));

        var contractRepo = Substitute.For<IRepository<Contract, Guid>>();
        var templateRepo = Substitute.For<IRepository<ContractTemplate, Guid>>();
        templateRepo.GetAsync(templateId).Returns(template);
        var numGen = Substitute.For<IDocumentNumberGenerator>();
        numGen.GenerateAsync("Contract", companyId).Returns("CON-113-1");

        var svc = new ContractAppService(contractRepo, templateRepo, numGen)
        {
            LazyServiceProvider = BuildLazy(),
        };

        // Case 1: Terms already filled (form already applied template, user unchecked RequiresFulfilment)
        var withTerms = await svc.CreateAsync(new CreateContractDto
        {
            CompanyId = companyId,
            PartyType = "Customer",
            PartyId = partyId,
            StartDate = new DateTime(2026, 12, 1),
            EndDate = new DateTime(2027, 12, 1),
            ContractTemplateId = templateId,
            ContractTerms = "Custom edited SLA terms",
            RequiresFulfilment = false,
        });

        withTerms.ContractTerms.ShouldBe("Custom edited SLA terms");
        withTerms.RequiresFulfilment.ShouldBeFalse();
        withTerms.FulfilmentChecklist.ShouldBeEmpty();

        // Case 2: Blank terms -> template applies terms, RequiresFulfilment, and checklist
        var blankTerms = await svc.CreateAsync(new CreateContractDto
        {
            CompanyId = companyId,
            PartyType = "Customer",
            PartyId = partyId,
            StartDate = new DateTime(2026, 12, 1),
            EndDate = new DateTime(2027, 12, 1),
            ContractTemplateId = templateId,
            ContractTerms = null,
            RequiresFulfilment = false,
        });

        blankTerms.ContractTerms.ShouldBe("Standard SLA terms");
        blankTerms.RequiresFulfilment.ShouldBeTrue();
        blankTerms.FulfilmentChecklist.ShouldHaveSingleItem();
        blankTerms.FulfilmentChecklist[0].Requirement.ShouldBe("Deliver onboarding kit");
    }

    [Fact]
    public async Task Contract_Update_AppliesTemplateOnlyWhenTermsBlank_Commit0da5e761b1()
    {
        var companyId = Guid.NewGuid();
        var contractId = Guid.NewGuid();
        var templateId = Guid.NewGuid();

        var existing = new Contract(contractId, companyId, "CON-113-2", "Customer", Guid.NewGuid(), new DateTime(2026, 12, 1));
        var template = new ContractTemplate(templateId, "Support Contract")
        {
            ContractTerms = "Support SLA text",
            RequiresFulfilment = true,
        };
        template.AddFulfilmentTerm(new ContractTemplateFulfilmentTerm(Guid.NewGuid(), templateId, "Provision portal access"));

        var contractRepo = Substitute.For<IRepository<Contract, Guid>>();
        contractRepo.GetAsync(contractId).Returns(existing);
        var templateRepo = Substitute.For<IRepository<ContractTemplate, Guid>>();
        templateRepo.GetAsync(templateId).Returns(template);

        var svc = new ContractAppService(contractRepo, templateRepo, Substitute.For<IDocumentNumberGenerator>())
        {
            LazyServiceProvider = BuildLazy(),
        };

        var updated = await svc.UpdateAsync(contractId, new CreateContractDto
        {
            CompanyId = companyId,
            PartyType = "Customer",
            PartyId = existing.PartyId,
            StartDate = existing.StartDate,
            EndDate = new DateTime(2027, 12, 1),
            ContractTemplateId = templateId,
            ContractTerms = "",
            RequiresFulfilment = false,
        });

        updated.ContractTerms.ShouldBe("Support SLA text");
        updated.RequiresFulfilment.ShouldBeTrue();
        updated.FulfilmentChecklist.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Opportunity_Update_RejectsDisabledLead_PR70604()
    {
        var companyId = Guid.NewGuid();
        var leadId = Guid.NewGuid();
        var oppId = Guid.NewGuid();

        var opp = new Opportunity(oppId, companyId, "OPP-113", "Cloud Deal")
        {
            LeadId = leadId,
        };
        var disabledLead = new Lead(leadId, companyId, "LEAD-113", "Alex")
        {
            LastName = "Tan",
            Disabled = true,
        };

        var oppRepo = Substitute.For<IRepository<Opportunity, Guid>>();
        oppRepo.GetAsync(oppId, includeDetails: true).Returns(opp);
        var leadRepo = Substitute.For<IRepository<Lead, Guid>>();
        leadRepo.FindAsync(leadId).Returns(disabledLead);

        var lazy = BuildLazy();
        lazy.LazyGetRequiredService<IRepository<Lead, Guid>>().Returns(leadRepo);

        var svc = new OpportunityAppService(
            oppRepo,
            Substitute.For<IRepository<Quotation, Guid>>(),
            Substitute.For<IRepository<CompetitorDetail, Guid>>(),
            Substitute.For<IRepository<CrmNote, Guid>>())
        { LazyServiceProvider = lazy };

        var ex = await Should.ThrowAsync<BusinessException>(() => svc.UpdateAsync(oppId, new UpdateOpportunityDto
        {
            Title = "Cloud Deal Updated",
            Items = new List<CreateOpportunityItemDto>(),
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.PartyDisabled);
        ex.Data["partyType"].ShouldBe("Lead");
    }

    [Fact]
    public async Task Bom_Create_DefaultsBlankItemUomToItemStockUom_Commit10eb18da16()
    {
        var companyId = Guid.NewGuid();
        var fgId = Guid.NewGuid();
        var rmId = Guid.NewGuid();

        var fg = new Item(fgId, companyId, "FG-113", "Panel", ItemType.Goods) { Uom = "Nos", IsActive = true };
        var rm = new Item(rmId, companyId, "RM-113", "Steel Sheet", ItemType.Goods) { Uom = "Kg", IsActive = true };

        BillOfMaterials? inserted = null;
        var bomRepo = Substitute.For<IRepository<BillOfMaterials, Guid>>();
        bomRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<BillOfMaterials>().AsQueryable()));
        bomRepo.InsertAsync(Arg.Do<BillOfMaterials>(b => inserted = b), Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<BillOfMaterials>()));

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetListAsync(Arg.Any<System.Linq.Expressions.Expression<Func<Item, bool>>>())
            .Returns(new List<Item> { fg, rm });
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { fg, rm }.AsQueryable()));

        var restrictionRepo = Substitute.For<IRepository<CompanyRestrictionEntry, Guid>>();
        restrictionRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<CompanyRestrictionEntry>().AsQueryable()));
        var companyRestriction = new CompanyRestrictionValidationService(
            restrictionRepo, itemRepo,
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<Account, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>());

        var numGen = Substitute.For<IDocumentNumberGenerator>();
        numGen.GenerateAsync("BOM", companyId).Returns("BOM-113-1");

        var lazy = BuildLazy();
        RegisterMapper<BillOfMaterials, BomDto>(lazy, new BomDto());
        lazy.LazyGetRequiredService<ItemTransactionValidationService>().Returns(new ItemTransactionValidationService(itemRepo));
        lazy.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(companyRestriction);
        lazy.LazyGetService<IRepository<Item, Guid>>().Returns(itemRepo);

        var svc = new ManufacturingAppService(
            bomRepo,
            Substitute.For<IRepository<WorkOrder, Guid>>(),
            Substitute.For<IRepository<MaterialRequest, Guid>>(),
            numGen,
            null!,
            null!)
        { LazyServiceProvider = lazy };

        await svc.CreateBomAsync(new CreateBomDto
        {
            CompanyId = companyId,
            ItemId = fgId,
            Quantity = 1m,
            Items = new List<CreateBomItemDto>
            {
                new()
                {
                    ItemId = rmId,
                    ItemName = "Steel Sheet",
                    Quantity = 2.5m,
                    Rate = 12m,
                    Uom = "", // blank UOM -> must default to RM stock UOM ("Kg")
                },
            },
        });

        inserted.ShouldNotBeNull();
        var row = inserted!.Items.Single();
        row.Uom.ShouldBe("Kg");
        row.StockUom.ShouldBe("Kg");
        row.ConversionFactor.ShouldBe(1m);
    }
}
