using System;
using System.Threading.Tasks;
using MyERP.CRM;
using MyERP.CRM.Entities;
using MyERP.Core.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Sales;

/// <summary>
/// Real integration coverage for DocumentConversionAppService.ConvertOpportunityToQuotationAsync,
/// replacing OpportunityConversionAndIssueSlaTests' reflection-existence check and
/// Assert.True(true) placeholder. Found while auditing the Angular side for proxy methods with no
/// UI caller: convertOpportunityToQuotation was the only one of 7 methods in
/// document-conversion.service.ts never called from any component — the Opportunity detail page
/// had no "Convert to Quotation" action at all, unlike every other document conversion in this
/// module. Added the button; this test covers the backend it now actually reaches.
/// </summary>
public abstract class OpportunityToQuotationConversionTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task ConvertOpportunityToQuotationAsync_CopiesItemsAndMarksOpportunityConverted()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepository = GetRequiredService<IRepository<Company, Guid>>();
            var customerRepository = GetRequiredService<IRepository<Customer, Guid>>();
            var opportunityRepository = GetRequiredService<IRepository<Opportunity, Guid>>();
            var seriesRepository = GetRequiredService<IRepository<DocumentSeries, Guid>>();
            var conversionAppService = GetRequiredService<IDocumentConversionAppService>();

            var company = await companyRepository.InsertAsync(new Company(Guid.NewGuid(), "Opp Conversion Test Co"), autoSave: true);
            await seriesRepository.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "Quotation Series", "Quotation", "QTN-"), autoSave: true);
            var customer = await customerRepository.InsertAsync(
                new Customer(Guid.NewGuid(), company.Id, "Test Customer"), autoSave: true);

            var opportunity = new Opportunity(Guid.NewGuid(), company.Id, "OPP-CONV-1", "Widget Deal")
            {
                CustomerId = customer.Id,
            };
            opportunity.Items.Add(new OpportunityItem(Guid.NewGuid(), opportunity.Id, "Widget", 5m, 100m));
            await opportunityRepository.InsertAsync(opportunity, autoSave: true);

            var quotation = await conversionAppService.ConvertOpportunityToQuotationAsync(opportunity.Id);

            quotation.Id.ShouldNotBe(Guid.Empty);
            quotation.Items.Count.ShouldBe(1);
            quotation.Items[0].Quantity.ShouldBe(5m);
            quotation.Items[0].UnitPrice.ShouldBe(100m);

            var reloadedOpp = await opportunityRepository.GetAsync(opportunity.Id);
            reloadedOpp.Status.ShouldBe(OpportunityStatus.Quotation);
        });
    }

    [Fact]
    public async Task ConvertOpportunityToQuotationAsync_AlreadyConverted_Throws()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepository = GetRequiredService<IRepository<Company, Guid>>();
            var customerRepository = GetRequiredService<IRepository<Customer, Guid>>();
            var opportunityRepository = GetRequiredService<IRepository<Opportunity, Guid>>();
            var seriesRepository = GetRequiredService<IRepository<DocumentSeries, Guid>>();
            var conversionAppService = GetRequiredService<IDocumentConversionAppService>();

            var company = await companyRepository.InsertAsync(new Company(Guid.NewGuid(), "Opp Conversion Test Co 2"), autoSave: true);
            await seriesRepository.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "Quotation Series 2", "Quotation", "QTN2-"), autoSave: true);
            var customer = await customerRepository.InsertAsync(
                new Customer(Guid.NewGuid(), company.Id, "Test Customer 2"), autoSave: true);

            var opportunity = new Opportunity(Guid.NewGuid(), company.Id, "OPP-CONV-2", "Gadget Deal")
            {
                CustomerId = customer.Id,
            };
            await opportunityRepository.InsertAsync(opportunity, autoSave: true);

            await conversionAppService.ConvertOpportunityToQuotationAsync(opportunity.Id);

            // Opportunity is now Status=Quotation, not Open/Replied — a second conversion attempt
            // must be rejected.
            await Should.ThrowAsync<BusinessException>(
                () => conversionAppService.ConvertOpportunityToQuotationAsync(opportunity.Id));
        });
    }

    [Fact]
    public async Task ConvertOpportunityToQuotationAsync_LeadOriginatedWithoutCustomer_AutoCreatesCustomerAndAllowsRevisedQuotationAfterRejection()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepository = GetRequiredService<IRepository<Company, Guid>>();
            var leadRepository = GetRequiredService<IRepository<Lead, Guid>>();
            var opportunityRepository = GetRequiredService<IRepository<Opportunity, Guid>>();
            var quotationRepository = GetRequiredService<IRepository<Quotation, Guid>>();
            var seriesRepository = GetRequiredService<IRepository<DocumentSeries, Guid>>();
            var conversionAppService = GetRequiredService<IDocumentConversionAppService>();

            var company = await companyRepository.InsertAsync(new Company(Guid.NewGuid(), "Lead Funnel Co"), autoSave: true);
            await seriesRepository.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "QTN Lead Series", "Quotation", "QTNL-"), autoSave: true);

            var lead = await leadRepository.InsertAsync(new Lead(Guid.NewGuid(), company.Id, "LEAD-FUN-1", "Aisha")
            {
                CompanyName = "Aisha Tech Sdn Bhd",
                Email = "aisha@tech.my",
            }, autoSave: true);

            var opp = new Opportunity(Guid.NewGuid(), company.Id, "OPP-LEAD-1", "ERP Rollout")
            {
                LeadId = lead.Id,
                CustomerId = null,
            };
            opp.Items.Add(new OpportunityItem(Guid.NewGuid(), opp.Id, "ERP License", 2m, 5000m));
            await opportunityRepository.InsertAsync(opp, autoSave: true);

            // First conversion auto-creates Customer from Lead and succeeds
            var q1 = await conversionAppService.ConvertOpportunityToQuotationAsync(opp.Id);
            q1.CustomerId.ShouldNotBe(Guid.Empty);
            q1.OpportunityId.ShouldBe(opp.Id);

            // Mark first quotation Lost (Rejected) -> revised quotation from Opportunity (Status=Quotation) succeeds
            var q1Entity = await quotationRepository.GetAsync(q1.Id, includeDetails: true);
            q1Entity.Submit();
            q1Entity.MarkLost("Revised scope");
            await quotationRepository.UpdateAsync(q1Entity, autoSave: true);

            var q2 = await conversionAppService.ConvertOpportunityToQuotationAsync(opp.Id);
            q2.Id.ShouldNotBe(q1.Id);
            q2.CustomerId.ShouldBe(q1.CustomerId);
        });
    }

    /// <summary>
    /// Separate gap from the one above: QuotationAppService.CreateAsync — the direct/manual path
    /// used when a user creates a Quotation from the standard form and links an Opportunity via
    /// its own OpportunityId field, rather than the dedicated "Convert to Quotation" button — never
    /// called Opportunity.MarkQuotation() at all, so the opportunity's stage silently stayed Open
    /// even after a quotation existed against it. Fixed alongside this test.
    /// </summary>
    [Fact]
    public async Task CreateAsync_WithOpportunityId_MarksOpportunityQuotation()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepository = GetRequiredService<IRepository<Company, Guid>>();
            var customerRepository = GetRequiredService<IRepository<Customer, Guid>>();
            var opportunityRepository = GetRequiredService<IRepository<Opportunity, Guid>>();
            var seriesRepository = GetRequiredService<IRepository<DocumentSeries, Guid>>();
            var quotationAppService = GetRequiredService<IQuotationAppService>();

            var company = await companyRepository.InsertAsync(new Company(Guid.NewGuid(), "Direct Quotation Test Co"), autoSave: true);
            await seriesRepository.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "Quotation Series 3", "Quotation", "QTN3-"), autoSave: true);
            var customer = await customerRepository.InsertAsync(
                new Customer(Guid.NewGuid(), company.Id, "Test Customer 3"), autoSave: true);

            var opportunity = new Opportunity(Guid.NewGuid(), company.Id, "OPP-DIRECT-1", "Direct Deal")
            {
                CustomerId = customer.Id,
            };
            await opportunityRepository.InsertAsync(opportunity, autoSave: true);

            await quotationAppService.CreateAsync(new CreateQuotationDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                IssueDate = DateTime.Today,
                OpportunityId = opportunity.Id,
                Items = { new CreateQuotationItemDto { ItemId = Guid.NewGuid(), Description = "Widget", Quantity = 1m, UnitPrice = 50m } },
            });

            var reloadedOpp = await opportunityRepository.GetAsync(opportunity.Id);
            reloadedOpp.Status.ShouldBe(OpportunityStatus.Quotation);
        });
    }

    /// <summary>
    /// A second quotation against an opportunity that's already past Open/Replied must not blow up
    /// creation just because the courtesy status sync can't apply — MarkQuotation() would throw,
    /// but CreateAsync only calls it when the guard allows.
    /// </summary>
    [Fact]
    public async Task CreateAsync_WithOpportunityId_AlreadyPastQuotationStage_DoesNotThrow()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepository = GetRequiredService<IRepository<Company, Guid>>();
            var customerRepository = GetRequiredService<IRepository<Customer, Guid>>();
            var opportunityRepository = GetRequiredService<IRepository<Opportunity, Guid>>();
            var seriesRepository = GetRequiredService<IRepository<DocumentSeries, Guid>>();
            var quotationAppService = GetRequiredService<IQuotationAppService>();

            var company = await companyRepository.InsertAsync(new Company(Guid.NewGuid(), "Direct Quotation Test Co 2"), autoSave: true);
            await seriesRepository.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "Quotation Series 4", "Quotation", "QTN4-"), autoSave: true);
            var customer = await customerRepository.InsertAsync(
                new Customer(Guid.NewGuid(), company.Id, "Test Customer 4"), autoSave: true);

            var opportunity = new Opportunity(Guid.NewGuid(), company.Id, "OPP-DIRECT-2", "Direct Deal 2")
            {
                CustomerId = customer.Id,
            };
            opportunity.MarkQuotation();
            await opportunityRepository.InsertAsync(opportunity, autoSave: true);

            var quotation = await quotationAppService.CreateAsync(new CreateQuotationDto
            {
                CompanyId = company.Id,
                CustomerId = customer.Id,
                IssueDate = DateTime.Today,
                OpportunityId = opportunity.Id,
                Items = { new CreateQuotationItemDto { ItemId = Guid.NewGuid(), Description = "Widget", Quantity = 1m, UnitPrice = 50m } },
            });

            quotation.Id.ShouldNotBe(Guid.Empty);
            (await opportunityRepository.GetAsync(opportunity.Id)).Status.ShouldBe(OpportunityStatus.Quotation);
        });
    }

    [Fact]
    public async Task ConvertOpportunityToQuotationAsync_OpportunityWithDisabledLead_ThrowsLeadIsDisabled()
    {
        // Per ERPNext PR #60227 / commit 2e7807e09c: refuse conversion when linked lead is disabled
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepository = GetRequiredService<IRepository<Company, Guid>>();
            var customerRepository = GetRequiredService<IRepository<Customer, Guid>>();
            var leadRepository = GetRequiredService<IRepository<Lead, Guid>>();
            var opportunityRepository = GetRequiredService<IRepository<Opportunity, Guid>>();
            var seriesRepository = GetRequiredService<IRepository<DocumentSeries, Guid>>();
            var conversionAppService = GetRequiredService<IDocumentConversionAppService>();

            var company = await companyRepository.InsertAsync(new Company(Guid.NewGuid(), "Opp Conv Disabled Lead Co"), autoSave: true);
            await seriesRepository.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "Quotation Series 5", "Quotation", "QTN5-"), autoSave: true);
            var customer = await customerRepository.InsertAsync(
                new Customer(Guid.NewGuid(), company.Id, "Test Customer 5"), autoSave: true);

            var lead = new Lead(Guid.NewGuid(), company.Id, "LEAD-DIS-CONV-1", "Disabled Lead")
            {
                Disabled = true,
            };
            await leadRepository.InsertAsync(lead, autoSave: true);

            var opportunity = new Opportunity(Guid.NewGuid(), company.Id, "OPP-DIS-CONV-1", "Disabled Deal")
            {
                CustomerId = customer.Id,
                LeadId = lead.Id,
            };
            await opportunityRepository.InsertAsync(opportunity, autoSave: true);

            var ex = await Should.ThrowAsync<BusinessException>(
                () => conversionAppService.ConvertOpportunityToQuotationAsync(opportunity.Id));
            ex.Code.ShouldBe(MyERPDomainErrorCodes.LeadIsDisabled);
        });
    }
}
