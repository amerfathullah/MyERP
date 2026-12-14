using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Permissions;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Authorization;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 173):
/// - PR #63602: FinancialReportTemplateAppService.ExecuteAsync rejects FromDate > ToDate.
/// - PR #67287: FinancialReportTemplateAppService.ExecuteAsync validates all Custom API rows against the allowlist before executing any row.
/// - PR #69090: InvoiceDiscountingAppService.GetEligibleInvoicesAsync and CreateAsync require SalesInvoices.Default read permission.
/// </summary>
public class UpstreamBatch173ParityTests
{
    [Fact]
    public async Task FinancialReportTemplateExecute_RejectsFromDateAfterToDate_PR63602()
    {
        var service = new FinancialReportTemplateAppService(
            Substitute.For<IRepository<FinancialReportTemplate, Guid>>(),
            null!);

        var ex = await Should.ThrowAsync<BusinessException>(() => service.ExecuteAsync(new ExecuteReportDto
        {
            TemplateId = Guid.NewGuid(),
            CompanyId = Guid.NewGuid(),
            FromDate = new DateTime(2026, 12, 31),
            ToDate = new DateTime(2026, 1, 1),
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);
    }

    [Fact]
    public async Task FinancialReportTemplateExecute_BlocksUnregisteredCustomApiBeforeExecution_PR67287()
    {
        var templateId = Guid.NewGuid();
        var template = new FinancialReportTemplate(templateId, "Custom P&L", FinancialReportType.ProfitAndLoss);
        template.AddRow("Total Revenue", FinancialReportDataSource.AccountData, 10, referenceCode: "REV");
        template.AddRow("Arbitrary Script", FinancialReportDataSource.CustomApi, 20, customApiPath: "MyERP.Admin.DropAll");

        var repo = Substitute.For<IRepository<FinancialReportTemplate, Guid>>();
        repo.GetAsync(templateId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(template);

        // Passing null! for _formulaEngine proves validation fires BEFORE any engine execution occurs
        var service = new FinancialReportTemplateAppService(repo, null!);

        var ex = await Should.ThrowAsync<BusinessException>(() => service.ExecuteAsync(new ExecuteReportDto
        {
            TemplateId = templateId,
            CompanyId = Guid.NewGuid(),
            FromDate = new DateTime(2026, 1, 1),
            ToDate = new DateTime(2026, 12, 31),
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["methodPath"]?.ToString() ?? string.Empty).ShouldBe("MyERP.Admin.DropAll");
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("not registered");
    }

    [Fact]
    public async Task InvoiceDiscounting_RequiresSalesInvoiceReadPermission_PR69090()
    {
        var abpAuth = Substitute.For<IAbpAuthorizationService>();
        abpAuth.CurrentPrincipal.Returns(new ClaimsPrincipal(new ClaimsIdentity()));
        abpAuth.AuthorizeAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<object?>(),
                MyERPPermissions.SalesInvoices.Default)
            .Returns(AuthorizationResult.Failed());

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IAuthorizationService>().Returns(abpAuth);

        var service = new InvoiceDiscountingAppService(
            new InvoiceDiscountingService(),
            Substitute.For<IRepository<InvoiceDiscounting, Guid>>(),
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>(),
            null!)
        {
            LazyServiceProvider = lazy,
        };

        var eligibleEx = await Should.ThrowAsync<BusinessException>(
            () => service.GetEligibleInvoicesAsync(Guid.NewGuid()));
        eligibleEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (eligibleEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Sales Invoice");

        var createEx = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateInvoiceDiscountingDto
        {
            CompanyId = Guid.NewGuid(),
            PostingDate = new DateTime(2026, 6, 1),
            Invoices = new List<CreateInvoiceDiscountingInvoiceDto>(),
        }));
        createEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (createEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Sales Invoice");
    }
}
