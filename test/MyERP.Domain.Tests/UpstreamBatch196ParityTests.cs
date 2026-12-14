using System;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.EInvoice;
using MyERP.EInvoice.Entities;
using MyERP.EInvoice.Services;
using MyERP.Projects;
using MyERP.Projects.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext &amp; MyInvois parity tests (Batch 196):
/// - EInvoiceAppService.SearchTaxpayerAsync persists TIN to both Customer+SalesInvoice and Supplier+PurchaseInvoice when both IDs are passed
/// - EInvoiceAppService.GetConsolidationCandidatesAsync rejects non-positive MaxAmount
/// - ProjectAppService.UpdateAsync rejects group Cost Centers
/// - DocumentEmailAppService.SendStatementEmailAsync rejects inverted date ranges and cross-company customers
/// </summary>
public class UpstreamBatch196ParityTests
{
    private static IAbpLazyServiceProvider CreateBaseLazyProvider()
    {
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var tenant = Substitute.For<ICurrentTenant>();

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(tenant);
        lazy.LazyGetService<ICurrentTenant>(Arg.Any<Func<IServiceProvider, object>>()).Returns(tenant);
        return lazy;
    }

    [Fact]
    public async Task EInvoiceAppService_SearchTaxpayer_PersistsToBothPartyAndInvoice_WhenBothIdsProvided()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var siId = Guid.NewGuid();
        var piId = Guid.NewGuid();

        var customer = new Customer(customerId, companyId, "Acme Sdn Bhd") { IdType = "BRN", IdValue = "202001001234" };
        var supplier = new Supplier(supplierId, companyId, "Vendor Sdn Bhd") { IdType = "BRN", IdValue = "201901009999" };
        var si = new SalesInvoice(siId, companyId, customerId, "SINV-001", new DateTime(2026, 6, 15));
        var pi = new PurchaseInvoice(piId, companyId, supplierId, "PINV-001", new DateTime(2026, 6, 15));

        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.FindAsync(customerId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(customer);
        var suppRepo = Substitute.For<IRepository<Supplier, Guid>>();
        suppRepo.FindAsync(supplierId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(supplier);
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.FindAsync(siId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(si);
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.FindAsync(piId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(pi);

        var apiClient = Substitute.For<ILhdnApiClient>();
        apiClient.SearchTaxpayerAsync("tok", "BRN", "202001001234", LhdnEnvironment.Sandbox, "Acme Sdn Bhd")
            .Returns(new LhdnTaxpayerSearchResponse { IsFound = true, Tin = "C1111111110", TaxpayerName = "Acme Sdn Bhd" });
        apiClient.SearchTaxpayerAsync("tok", "BRN", "201901009999", LhdnEnvironment.Sandbox, "Vendor Sdn Bhd")
            .Returns(new LhdnTaxpayerSearchResponse { IsFound = true, Tin = "C2222222220", TaxpayerName = "Vendor Sdn Bhd" });

        var settings = Substitute.For<ISettingProvider>();
        settings.GetOrNullAsync("EInvoice.Environment").Returns("Sandbox");
        settings.GetOrNullAsync("EInvoice.AccessToken").Returns("tok");
        var taxpayerSvc = new TaxpayerValidationService(apiClient, settings);

        var service = new EInvoiceAppService(
            null!, null!, null!, null!, null!,
            taxpayerSvc,
            Substitute.For<IRepository<EInvoiceSubmission, Guid>>(),
            Substitute.For<IRepository<EInvoiceConsolidation, Guid>>(),
            Substitute.For<IRepository<LhdnSuccessLog, Guid>>(),
            siRepo,
            piRepo,
            custRepo,
            suppRepo,
            Substitute.For<IRepository<Company, Guid>>(),
            settings)
        {
            LazyServiceProvider = CreateBaseLazyProvider(),
        };

        var salesRes = await service.SearchTaxpayerAsync(new SearchTaxpayerDto
        {
            CustomerId = customerId,
            SalesInvoiceId = siId,
        });
        salesRes.IsSuccess.ShouldBeTrue();
        customer.Tin.ShouldBe("C1111111110");
        si.BuyerTin.ShouldBe("C1111111110");
        await custRepo.Received(1).UpdateAsync(customer, Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await siRepo.Received(1).UpdateAsync(si, Arg.Any<bool>(), Arg.Any<CancellationToken>());

        var purchaseRes = await service.SearchTaxpayerAsync(new SearchTaxpayerDto
        {
            SupplierId = supplierId,
            PurchaseInvoiceId = piId,
        });
        purchaseRes.IsSuccess.ShouldBeTrue();
        supplier.Tin.ShouldBe("C2222222220");
        pi.SupplierTin.ShouldBe("C2222222220");
        await suppRepo.Received(1).UpdateAsync(supplier, Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await piRepo.Received(1).UpdateAsync(pi, Arg.Any<bool>(), Arg.Any<CancellationToken>());

        // Non-positive MaxAmount rejected in GetConsolidationCandidatesAsync
        var exMax = await Should.ThrowAsync<BusinessException>(() => service.GetConsolidationCandidatesAsync(
            new GetConsolidationCandidatesInputDto { MaxAmount = 0m }));
        exMax.Code.ShouldBe(MyERPDomainErrorCodes.AmountMustBePositive);
    }

    [Fact]
    public async Task ProjectAppService_UpdateAsync_RejectsGroupCostCenter()
    {
        var companyId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var groupCcId = Guid.NewGuid();

        var project = new Project(projectId, companyId, "PROJ-001", "ERP Migration");
        var projRepo = Substitute.For<IRepository<Project, Guid>>();
        projRepo.GetAsync(projectId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(project);
        var ccRepo = Substitute.For<IRepository<CostCenter, Guid>>();
        ccRepo.FindAsync(groupCcId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new CostCenter(groupCcId, companyId, "All Cost Centers", isGroup: true));

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetRequiredService<IRepository<CostCenter, Guid>>().Returns(ccRepo);

        var service = new ProjectAppService(
            projRepo,
            Substitute.For<IRepository<ProjectTask, Guid>>(),
            Substitute.For<IRepository<ProjectUser, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>())
        {
            LazyServiceProvider = lazy,
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.UpdateAsync(projectId, new UpdateProjectDto
        {
            ProjectName = "ERP Migration",
            CostCenterId = groupCcId,
        }));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("group cost center");
    }

    [Fact]
    public async Task DocumentEmailAppService_SendStatementEmail_RejectsInvertedDateAndForeignCustomer()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var foreignCustId = Guid.NewGuid();

        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetAsync(foreignCustId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new Customer(foreignCustId, companyB, "Foreign Customer"));

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetRequiredService<IRepository<Customer, Guid>>().Returns(custRepo);

        var service = new DocumentEmailAppService(null!, null!, null!, null!, null!, custRepo, null!)
        {
            LazyServiceProvider = lazy,
        };

        var exDate = await Should.ThrowAsync<BusinessException>(() => service.SendStatementEmailAsync(
            new SendStatementEmailDto
            {
                CompanyId = companyA,
                CustomerId = foreignCustId,
                FromDate = new DateTime(2026, 7, 20),
                ToDate = new DateTime(2026, 7, 1),
            }));
        exDate.Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        var exComp = await Should.ThrowAsync<BusinessException>(() => service.SendStatementEmailAsync(
            new SendStatementEmailDto
            {
                CompanyId = companyA,
                CustomerId = foreignCustId,
                FromDate = new DateTime(2026, 7, 1),
                ToDate = new DateTime(2026, 7, 20),
            }));
        exComp.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }
}
