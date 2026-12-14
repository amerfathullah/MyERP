using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.EInvoice;
using MyERP.EInvoice.Entities;
using MyERP.EInvoice.Services;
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
using Volo.Abp.Settings;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext &amp; MyInvois parity tests (Batch 200):
/// - LhdnApiClient validates missing/blank access_token, extracts rejectedDocuments error.details[], and parses statusReason on document status
/// - EInvoiceAppService.SubmitConsolidatedAsync blocks return/credit note and debit note invoices
/// - CostCenterAppService.GetListAsync counts only active cost centers; CreateAsync/UpdateAsync enforce same-company group parent, cycle prevention, and child guard when ungrouping
/// </summary>
public class UpstreamBatch200ParityTests
{
    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        private readonly string _body;
        public StubHttpHandler(HttpStatusCode status, string body) { _status = status; _body = body; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(_status)
            {
                Content = new StringContent(_body, Encoding.UTF8, "application/json"),
            });
    }

    private static LhdnApiClient CreateLhdnClient(HttpStatusCode status, string body)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient("LhdnApi").Returns(new HttpClient(new StubHttpHandler(status, body)));
        return new LhdnApiClient(factory, Substitute.For<ILogger<LhdnApiClient>>());
    }

    private static IAbpLazyServiceProvider CreateBaseLazyProvider()
    {
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var tenant = Substitute.For<ICurrentTenant>();
        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<CostCenter, CostCenterDto>(Arg.Any<CostCenter>())
            .Returns(ci => new CostCenterDto { Id = ci.Arg<CostCenter>().Id, Name = ci.Arg<CostCenter>().Name });

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(tenant);
        lazy.LazyGetService<ICurrentTenant>(Arg.Any<Func<IServiceProvider, object>>()).Returns(tenant);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);
        return lazy;
    }

    [Fact]
    public async Task LhdnApiClient_ValidatesMissingToken_ExtractsNestedRejectionDetails_AndParsesStatusReason()
    {
        // 1) Missing/blank access_token throws InvalidOperationException cleanly instead of KeyNotFoundException
        var badTokenClient = CreateLhdnClient(HttpStatusCode.OK, """{"token_type":"Bearer"}""");
        await Should.ThrowAsync<InvalidOperationException>(
            () => badTokenClient.GetAccessTokenAsync("cid", "csec", LhdnEnvironment.Sandbox));

        // 2) HTTP 202 rejectedDocuments with nested details[] includes rule failure messages
        var rejectedClient = CreateLhdnClient(HttpStatusCode.Accepted, """
            {
              "submissionUid": "SUB-200",
              "acceptedDocuments": [],
              "rejectedDocuments": [{
                "invoiceCodeNumber": "INV-200",
                "error": {
                  "code": "BadStructure",
                  "message": "Validation failed",
                  "details": [
                    { "code": "CF321", "message": "Buyer TIN is invalid" },
                    { "code": "CF405", "message": "Classification code missing" }
                  ]
                }
              }]
            }
            """);
        var subRes = await rejectedClient.SubmitDocumentAsync("tok", "<Invoice/>", LhdnEnvironment.Sandbox);
        subRes.IsSuccess.ShouldBeFalse();
        (subRes.ErrorMessage ?? string.Empty).ShouldContain("Validation failed");
        (subRes.ErrorMessage ?? string.Empty).ShouldContain("Buyer TIN is invalid");
        (subRes.ErrorMessage ?? string.Empty).ShouldContain("Classification code missing");

        // 3) GetDocumentStatusAsync populates ErrorMessage from statusReason
        var invalidStatusClient = CreateLhdnClient(HttpStatusCode.OK, """
            {
              "documentSummary": [{
                "uuid": "DOC-200",
                "status": "Invalid",
                "statusReason": "Duplicate invoice number"
              }]
            }
            """);
        var statusRes = await invalidStatusClient.GetDocumentStatusAsync("tok", "SUB-200", LhdnEnvironment.Sandbox);
        statusRes.IsSuccess.ShouldBeTrue();
        statusRes.Status.ShouldBe("Invalid");
        statusRes.ErrorMessage.ShouldBe("Duplicate invoice number");
    }

    [Fact]
    public async Task EInvoiceAppService_SubmitConsolidatedAsync_RejectsReturnAndDebitNotes()
    {
        var companyId = Guid.NewGuid();
        var returnId = Guid.NewGuid();
        var debitId = Guid.NewGuid();

        var company = new Company(companyId, "Acme Sdn Bhd")
        {
            EnableLhdnInvoice = true,
            TaxId = "C1234567890",
            MsicCode = "62010",
            RegistrationNumber = "202001001234",
        };
        var returnInv = new SalesInvoice(returnId, companyId, Guid.NewGuid(), "CN-001", new DateTime(2026, 6, 15))
        {
            IsReturn = true,
        };
        var debitInv = new SalesInvoice(debitId, companyId, Guid.NewGuid(), "DN-001", new DateTime(2026, 6, 15))
        {
            IsDebitNote = true,
        };

        var compRepo = Substitute.For<IRepository<Company, Guid>>();
        compRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetAsync(returnId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(returnInv);
        siRepo.GetAsync(debitId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(debitInv);

        var service = new EInvoiceAppService(
            null!, null!, null!, null!, null!, null!,
            Substitute.For<IRepository<EInvoiceSubmission, Guid>>(),
            Substitute.For<IRepository<EInvoiceConsolidation, Guid>>(),
            Substitute.For<IRepository<LhdnSuccessLog, Guid>>(),
            siRepo,
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            compRepo,
            Substitute.For<ISettingProvider>())
        {
            LazyServiceProvider = CreateBaseLazyProvider(),
        };

        var exRet = await Should.ThrowAsync<BusinessException>(() => service.SubmitConsolidatedAsync(new SubmitEInvoiceDto
        {
            CompanyId = companyId,
            SourceDocumentType = "SalesInvoice",
            SourceDocumentId = returnId,
        }));
        exRet.Code.ShouldBe(MyERPDomainErrorCodes.EInvoiceValidationFailed);

        var exDebit = await Should.ThrowAsync<BusinessException>(() => service.SubmitConsolidatedAsync(new SubmitEInvoiceDto
        {
            CompanyId = companyId,
            SourceDocumentType = "SalesInvoice",
            SourceDocumentId = debitId,
        }));
        exDebit.Code.ShouldBe(MyERPDomainErrorCodes.EInvoiceValidationFailed);
    }

    [Fact]
    public async Task CostCenterAppService_EnforcesActiveCount_GroupParent_CompanyMatch_Cycles_AndChildGuard()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var rootId = Guid.NewGuid();
        var childGroupId = Guid.NewGuid();
        var leafId = Guid.NewGuid();
        var foreignGroupId = Guid.NewGuid();
        var inactiveId = Guid.NewGuid();

        var root = new CostCenter(rootId, companyA, "Main - AC", isGroup: true);
        var childGroup = new CostCenter(childGroupId, companyA, "Ops - AC", isGroup: true, parentId: rootId);
        var leaf = new CostCenter(leafId, companyA, "Sales - AC", isGroup: false, parentId: childGroupId);
        var foreignGroup = new CostCenter(foreignGroupId, companyB, "Other - OT", isGroup: true);
        var inactive = new CostCenter(inactiveId, companyA, "Archived - AC", isGroup: false) { IsActive = false };

        var all = new List<CostCenter> { root, childGroup, leaf, foreignGroup, inactive };

        var ccRepo = Substitute.For<IRepository<CostCenter, Guid>>();
        ccRepo.GetQueryableAsync().Returns(Task.FromResult(all.AsQueryable()));
        ccRepo.GetAsync(rootId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(root);
        ccRepo.GetAsync(childGroupId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(childGroup);
        ccRepo.FindAsync(rootId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(root);
        ccRepo.FindAsync(childGroupId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(childGroup);
        ccRepo.FindAsync(leafId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(leaf);
        ccRepo.FindAsync(foreignGroupId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignGroup);

        var compRepo = Substitute.For<IRepository<Company, Guid>>();
        compRepo.FindAsync(companyA, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new Company(companyA, "Acme") { ShortName = "AC" });

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetRequiredService<IRepository<Company, Guid>>().Returns(compRepo);

        var service = new CostCenterAppService(ccRepo) { LazyServiceProvider = lazy };

        // 1) GetListAsync TotalCount excludes inactive cost centers
        var list = await service.GetListAsync(new GetCostCenterListDto { CompanyId = companyA, SkipCount = 0, MaxResultCount = 20 });
        list.TotalCount.ShouldBe(3);
        list.Items.Count.ShouldBe(3);

        // 2) CreateAsync rejects non-group parent and cross-company parent
        var exLeafParent = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateCostCenterDto
        {
            CompanyId = companyA,
            Name = "Sub",
            ParentId = leafId,
        }));
        exLeafParent.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        var exForeignParent = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateCostCenterDto
        {
            CompanyId = companyA,
            Name = "Sub",
            ParentId = foreignGroupId,
        }));
        exForeignParent.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);

        // 3) UpdateAsync rejects circular parent (root -> childGroup -> root)
        var exCycle = await Should.ThrowAsync<BusinessException>(() => service.UpdateAsync(rootId, new CreateCostCenterDto
        {
            CompanyId = companyA,
            Name = "Main - AC",
            IsGroup = true,
            ParentId = childGroupId,
        }));
        exCycle.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (exCycle.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Circular");

        // 4) UpdateAsync rejects converting a group with children to ledger (IsGroup = false)
        var exUngroup = await Should.ThrowAsync<BusinessException>(() => service.UpdateAsync(childGroupId, new CreateCostCenterDto
        {
            CompanyId = companyA,
            Name = "Ops - AC",
            IsGroup = false,
            ParentId = rootId,
        }));
        exUngroup.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (exUngroup.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("existing child");
    }
}
