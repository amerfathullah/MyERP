using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.HumanResources;
using MyERP.HumanResources.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Projects;
using MyERP.Projects.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 186):
/// - SalarySlipAppService: reject inverted StartDate/EndDate and cross-company EmployeeId.
/// - TimesheetAppService: reject cross-company EmployeeId and detail ProjectId.
/// - ProjectAppService: reject group Cost Center.
/// - ItemVariantDetailsAppService: resolve company currency dynamically instead of hardcoded "MYR".
/// </summary>
public class UpstreamBatch186ParityTests
{
    [Fact]
    public async Task SalarySlipCreateAndUpdate_RejectsInvalidDateRangeAndForeignEmployee()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var empId = Guid.NewGuid();

        var foreignEmployee = new Employee(empId, companyB, "EMP-B", "Hafiz");
        var empRepo = Substitute.For<IRepository<Employee, Guid>>();
        empRepo.GetAsync(empId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignEmployee);

        var service = new SalarySlipAppService(Substitute.For<IRepository<SalarySlip, Guid>>(), empRepo);

        var exDate = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateSalarySlipDto
        {
            CompanyId = companyA,
            EmployeeId = empId,
            StartDate = new DateTime(2026, 6, 30),
            EndDate = new DateTime(2026, 6, 1),
            PostingDate = new DateTime(2026, 6, 30),
        }));
        exDate.Code.ShouldBe(MyERPDomainErrorCodes.InvalidDateRange);

        var exCompany = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateSalarySlipDto
        {
            CompanyId = companyA,
            EmployeeId = empId,
            StartDate = new DateTime(2026, 6, 1),
            EndDate = new DateTime(2026, 6, 30),
            PostingDate = new DateTime(2026, 6, 30),
        }));
        exCompany.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);

        var exUpdateDate = await Should.ThrowAsync<BusinessException>(() => service.UpdateAsync(Guid.NewGuid(), new CreateSalarySlipDto
        {
            CompanyId = companyA,
            EmployeeId = empId,
            StartDate = new DateTime(2026, 7, 31),
            EndDate = new DateTime(2026, 7, 1),
            PostingDate = new DateTime(2026, 7, 31),
        }));
        exUpdateDate.Code.ShouldBe(MyERPDomainErrorCodes.InvalidDateRange);
    }

    [Fact]
    public async Task TimesheetCreate_RejectsForeignEmployeeAndForeignProject()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var foreignEmpId = Guid.NewGuid();
        var localEmpId = Guid.NewGuid();
        var foreignProjectId = Guid.NewGuid();

        var foreignEmp = new Employee(foreignEmpId, companyB, "EMP-B", "Aina");
        var localEmp = new Employee(localEmpId, companyA, "EMP-A", "Bala");
        var foreignProject = new Project(foreignProjectId, companyB, "PROJ-B", "Foreign Build");

        var empRepo = Substitute.For<IRepository<Employee, Guid>>();
        empRepo.FindAsync(foreignEmpId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignEmp);
        empRepo.FindAsync(localEmpId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(localEmp);

        var projRepo = Substitute.For<IRepository<Project, Guid>>();
        projRepo.FindAsync(foreignProjectId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignProject);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<Employee, Guid>>().Returns(empRepo);
        lazy.LazyGetService<IRepository<Project, Guid>>().Returns(projRepo);

        var service = new TimesheetAppService(
            Substitute.For<IRepository<Timesheet, Guid>>(),
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>())
        {
            LazyServiceProvider = lazy,
        };

        var exEmp = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateTimesheetDto
        {
            CompanyId = companyA,
            EmployeeId = foreignEmpId,
            StartDate = new DateTime(2026, 6, 15),
            EndDate = new DateTime(2026, 6, 15),
            Details =
            [
                new CreateTimesheetDetailDto
                {
                    ActivityType = "Development",
                    FromTime = new DateTime(2026, 6, 15, 9, 0, 0),
                    ToTime = new DateTime(2026, 6, 15, 11, 0, 0),
                    Hours = 2m,
                },
            ],
        }));
        exEmp.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);

        var exProj = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateTimesheetDto
        {
            CompanyId = companyA,
            EmployeeId = localEmpId,
            StartDate = new DateTime(2026, 6, 15),
            EndDate = new DateTime(2026, 6, 15),
            Details =
            [
                new CreateTimesheetDetailDto
                {
                    ActivityType = "Development",
                    ProjectId = foreignProjectId,
                    FromTime = new DateTime(2026, 6, 15, 9, 0, 0),
                    ToTime = new DateTime(2026, 6, 15, 11, 0, 0),
                    Hours = 2m,
                },
            ],
        }));
        exProj.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task ProjectCreate_RejectsGroupCostCenter()
    {
        var companyId = Guid.NewGuid();
        var groupCcId = Guid.NewGuid();
        var groupCc = new CostCenter(groupCcId, companyId, "All Cost Centers", isGroup: true);

        var ccRepo = Substitute.For<IRepository<CostCenter, Guid>>();
        ccRepo.FindAsync(groupCcId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupCc);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<CostCenter, Guid>>().Returns(ccRepo);

        var service = new ProjectAppService(
            Substitute.For<IRepository<Project, Guid>>(),
            Substitute.For<IRepository<ProjectTask, Guid>>(),
            Substitute.For<IRepository<ProjectUser, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>())
        {
            LazyServiceProvider = lazy,
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateProjectDto
        {
            CompanyId = companyId,
            ProjectName = "ERP Rollout",
            CostCenterId = groupCcId,
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }

    [Fact]
    public async Task ItemVariantDetailsReport_UsesCompanyCurrencyInsteadOfHardcodedMyr()
    {
        var companyId = Guid.NewGuid();
        var templateId = Guid.NewGuid();
        var variantId = Guid.NewGuid();

        var company = new Company(companyId, "Singapore Branch") { CurrencyCode = "SGD" };
        var template = new Item(templateId, companyId, "SHIRT", "T-Shirt", ItemType.Goods) { IsActive = true };
        var variant = new Item(variantId, companyId, "SHIRT-L", "T-Shirt Large", ItemType.Goods)
        {
            VariantOfId = templateId,
            IsActive = true,
            StandardSellingPrice = 49m,
        };

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.FindAsync(templateId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(template);
        itemRepo.WithDetailsAsync(Arg.Any<Expression<Func<Item, object>>[]>())
            .Returns(new[] { variant }.AsQueryable());

        var attrRepo = Substitute.For<IRepository<ItemAttribute, Guid>>();
        attrRepo.GetQueryableAsync().Returns(Array.Empty<ItemAttribute>().AsQueryable());

        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(Array.Empty<Bin>().AsQueryable());

        var priceRepo = Substitute.For<IRepository<ItemPrice, Guid>>();
        priceRepo.GetQueryableAsync().Returns(Array.Empty<ItemPrice>().AsQueryable());

        var plRepo = Substitute.For<IRepository<PriceList, Guid>>();
        plRepo.GetQueryableAsync().Returns(Array.Empty<PriceList>().AsQueryable());

        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesOrder, object>>[]>())
            .Returns(Array.Empty<SalesOrder>().AsQueryable());

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<Company, Guid>>().Returns(companyRepo);

        var service = new ItemVariantDetailsAppService(
            itemRepo, attrRepo, binRepo, priceRepo, plRepo, soRepo)
        {
            LazyServiceProvider = lazy,
        };

        var report = await service.GetReportAsync(new ItemVariantDetailsFilterDto
        {
            TemplateItemId = templateId,
        });

        report.Rows.Count.ShouldBe(1);
        report.Rows[0].Currency.ShouldBe("SGD");
    }
}
