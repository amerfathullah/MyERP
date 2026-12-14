using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.EInvoice.Services;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext &amp; MyInvois parity tests (Batch 204):
/// - AccountAppService enforces same-company group parent, cycle prevention, and child guard before ungrouping
/// - FinancialReportTemplateAppService.CreateAsync stamps CurrentTenant.Id and rejects blank template names
/// - EInvoiceConsolidationService.IsRealB2BTin recognizes EI00000000010 as LHDN generic B2C TIN
/// </summary>
public class UpstreamBatch204ParityTests
{
    private static IAbpLazyServiceProvider CreateBaseLazyProvider(Guid? tenantId = null)
    {
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var tenant = Substitute.For<ICurrentTenant>();
        tenant.Id.Returns(tenantId);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(tenant);
        lazy.LazyGetService<ICurrentTenant>(Arg.Any<Func<IServiceProvider, object>>()).Returns(tenant);
        return lazy;
    }

    [Fact]
    public async Task AccountAppService_EnforcesParentGroupCompanyCycleAndChildUngroupingGuards()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var rootId = Guid.NewGuid();
        var childGroupId = Guid.NewGuid();
        var leafId = Guid.NewGuid();
        var foreignGroupId = Guid.NewGuid();

        var root = new Account(rootId, companyA, "1000", "Assets", AccountType.Asset) { IsGroup = true };
        var childGroup = new Account(childGroupId, companyA, "1100", "Current Assets", AccountType.Asset) { IsGroup = true, ParentAccountId = rootId };
        var leaf = new Account(leafId, companyA, "1110", "Cash", AccountType.Asset) { IsGroup = false, ParentAccountId = childGroupId };
        var foreignGroup = new Account(foreignGroupId, companyB, "1000", "Other Assets", AccountType.Asset) { IsGroup = true };

        var all = new List<Account> { root, childGroup, leaf, foreignGroup };

        var accRepo = Substitute.For<IRepository<Account, Guid>>();
        accRepo.GetQueryableAsync().Returns(Task.FromResult(all.AsQueryable()));
        accRepo.GetAsync(rootId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(root);
        accRepo.GetAsync(childGroupId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(childGroup);
        accRepo.FindAsync(rootId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(root);
        accRepo.FindAsync(childGroupId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(childGroup);
        accRepo.FindAsync(leafId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(leaf);
        accRepo.FindAsync(foreignGroupId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignGroup);

        var service = new AccountAppService(accRepo) { LazyServiceProvider = CreateBaseLazyProvider() };

        // 1) Non-group parent rejected on CreateAsync
        var exLeafParent = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateAccountDto
        {
            CompanyId = companyA,
            AccountCode = "1111",
            AccountName = "Petty Cash",
            AccountType = AccountType.Asset,
            ParentAccountId = leafId,
        }));
        exLeafParent.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (exLeafParent.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("group account");

        // 2) Cross-company parent rejected on CreateAsync
        var exForeign = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateAccountDto
        {
            CompanyId = companyA,
            AccountCode = "1112",
            AccountName = "Petty Cash 2",
            AccountType = AccountType.Asset,
            ParentAccountId = foreignGroupId,
        }));
        exForeign.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);

        // 3) Cycle rejected on UpdateAsync (root -> childGroup -> root)
        var exCycle = await Should.ThrowAsync<BusinessException>(() => service.UpdateAsync(rootId, new CreateUpdateAccountDto
        {
            CompanyId = companyA,
            AccountCode = "1000",
            AccountName = "Assets",
            AccountType = AccountType.Asset,
            IsGroup = true,
            ParentAccountId = childGroupId,
        }));
        exCycle.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (exCycle.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Circular");

        // 4) Ungrouping a group account with children rejected on UpdateAsync
        var exUngroup = await Should.ThrowAsync<BusinessException>(() => service.UpdateAsync(childGroupId, new CreateUpdateAccountDto
        {
            CompanyId = companyA,
            AccountCode = "1100",
            AccountName = "Current Assets",
            AccountType = AccountType.Asset,
            IsGroup = false,
            ParentAccountId = rootId,
        }));
        exUngroup.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (exUngroup.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("existing child");
    }

    [Fact]
    public async Task FinancialReportTemplateAppService_CreateAsync_StampsTenantId_AndRejectsBlankName()
    {
        var tenantId = Guid.NewGuid();
        FinancialReportTemplate? inserted = null;

        var templateRepo = Substitute.For<IRepository<FinancialReportTemplate, Guid>>();
        templateRepo.InsertAsync(Arg.Any<FinancialReportTemplate>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => { inserted = ci.Arg<FinancialReportTemplate>(); return inserted; });

        var service = new FinancialReportTemplateAppService(templateRepo, null!)
        {
            LazyServiceProvider = CreateBaseLazyProvider(tenantId),
        };

        var exBlank = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateFinancialReportTemplateDto
        {
            Name = "   ",
            ReportType = FinancialReportType.ProfitAndLoss,
        }));
        exBlank.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        var dto = await service.CreateAsync(new CreateFinancialReportTemplateDto
        {
            Name = " Custom P&L ",
            ReportType = FinancialReportType.ProfitAndLoss,
        });

        dto.Name.ShouldBe("Custom P&L");
        inserted.ShouldNotBeNull();
        inserted!.TenantId.ShouldBe(tenantId);
    }

    [Fact]
    public void EInvoiceConsolidationService_IsRealB2BTin_AllowsEI00000000010AsB2C()
    {
        EInvoiceConsolidationService.IsRealB2BTin("EI00000000010").ShouldBeFalse();
        EInvoiceConsolidationService.IsRealB2BTin("ei00000000010").ShouldBeFalse();
        EInvoiceConsolidationService.IsRealB2BTin("IG9876543210").ShouldBeTrue();
    }
}
