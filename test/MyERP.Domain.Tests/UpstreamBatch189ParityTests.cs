using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Assets;
using MyERP.Assets.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Dtos;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Projects.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Authorization;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Volo.Abp.Users;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 189):
/// - Reject group Cost Centers in SalesOrderAppService and PurchaseOrderAppService
/// - Reject group Expense Accounts in PurchaseOrderAppService
/// - Reject group/foreign Accounts, Cost Centers, and cross-company Projects in PosProfileAppService
/// - Reject cross-company Projects in PaymentEntryAppService, BankGuaranteeAppService,
///   AssetRepairAppService, and ShippingRuleAppService
/// </summary>
public class UpstreamBatch189ParityTests
{
    private static ItemTransactionValidationService CreateEmptyItemValidation()
    {
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Array.Empty<Item>().AsQueryable());
        itemRepo.GetListAsync(
                Arg.Any<Expression<Func<Item, bool>>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(new List<Item>());
        return new ItemTransactionValidationService(itemRepo);
    }

    private static CompanyRestrictionValidationService CreateEmptyCompanyRestriction()
    {
        var restrictionRepo = Substitute.For<IRepository<CompanyRestrictionEntry, Guid>>();
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        var customerRepo = Substitute.For<IRepository<Customer, Guid>>();
        var supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        var warehouseRepo = Substitute.For<IRepository<Warehouse, Guid>>();

        restrictionRepo.GetQueryableAsync().Returns(Array.Empty<CompanyRestrictionEntry>().AsQueryable());
        itemRepo.GetQueryableAsync().Returns(Array.Empty<Item>().AsQueryable());
        customerRepo.GetQueryableAsync().Returns(Array.Empty<Customer>().AsQueryable());
        supplierRepo.GetQueryableAsync().Returns(Array.Empty<Supplier>().AsQueryable());
        accountRepo.GetQueryableAsync().Returns(Array.Empty<Account>().AsQueryable());
        warehouseRepo.GetQueryableAsync().Returns(Array.Empty<Warehouse>().AsQueryable());

        return new CompanyRestrictionValidationService(
            restrictionRepo, itemRepo, customerRepo, supplierRepo, accountRepo, warehouseRepo);
    }

    private static IAbpLazyServiceProvider CreateBaseLazyProvider()
    {
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var tenant = Substitute.For<ICurrentTenant>();
        var currentUser = Substitute.For<ICurrentUser>();
        var auth = Substitute.For<IAbpAuthorizationService>();
        auth.CurrentPrincipal.Returns(new ClaimsPrincipal());
        auth.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(AuthorizationResult.Success());
        auth.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<IEnumerable<IAuthorizationRequirement>>())
            .Returns(AuthorizationResult.Success());

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(tenant);
        lazy.LazyGetService<ICurrentTenant>(Arg.Any<Func<IServiceProvider, object>>()).Returns(tenant);
        lazy.LazyGetRequiredService<ICurrentUser>().Returns(currentUser);
        lazy.LazyGetService<ICurrentUser>(Arg.Any<Func<IServiceProvider, object>>()).Returns(currentUser);
        lazy.LazyGetRequiredService<IAuthorizationService>().Returns(auth);
        lazy.LazyGetService<IAuthorizationService>(Arg.Any<Func<IServiceProvider, object>>()).Returns(auth);
        lazy.LazyGetRequiredService<IAbpAuthorizationService>().Returns(auth);
        lazy.LazyGetService<IAbpAuthorizationService>(Arg.Any<Func<IServiceProvider, object>>()).Returns(auth);
        return lazy;
    }

    [Fact]
    public async Task SalesOrderCreate_RejectsGroupCostCenter()
    {
        var companyId = Guid.NewGuid();
        var groupCcId = Guid.NewGuid();
        var groupCc = new CostCenter(groupCcId, companyId, "All Cost Centers", isGroup: true);

        var ccRepo = Substitute.For<IRepository<CostCenter, Guid>>();
        ccRepo.FindAsync(groupCcId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupCc);

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetRequiredService<IRepository<CostCenter, Guid>>().Returns(ccRepo);

        var service = new SalesOrderAppService(
            Substitute.For<IRepository<SalesOrder, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            null!,
            null!,
            null!,
            CreateEmptyItemValidation(),
            null!)
        {
            LazyServiceProvider = lazy,
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateSalesOrderDto
        {
            CompanyId = companyId,
            CustomerId = Guid.NewGuid(),
            OrderDate = new DateTime(2026, 6, 1),
            CostCenterId = groupCcId,
            Items = [new CreateSalesOrderItemDto { ItemId = Guid.NewGuid(), Description = "Item", Quantity = 1m, UnitPrice = 100m }],
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("cannot be a group");
    }

    [Fact]
    public async Task PurchaseOrderCreate_RejectsGroupCostCenterAndGroupExpenseAccount()
    {
        var companyId = Guid.NewGuid();
        var groupCcId = Guid.NewGuid();
        var groupAccId = Guid.NewGuid();
        var groupCc = new CostCenter(groupCcId, companyId, "All CC", isGroup: true);
        var groupAcc = new Account(groupAccId, companyId, "5000", "Expenses Group", AccountType.Expense) { IsGroup = true };

        var ccRepo = Substitute.For<IRepository<CostCenter, Guid>>();
        ccRepo.FindAsync(groupCcId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupCc);

        var accRepo = Substitute.For<IRepository<Account, Guid>>();
        accRepo.GetListAsync(
                Arg.Any<Expression<Func<Account, bool>>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(new List<Account> { groupAcc });

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetRequiredService<IRepository<CostCenter, Guid>>().Returns(ccRepo);
        lazy.LazyGetRequiredService<IRepository<Account, Guid>>().Returns(accRepo);

        var service = new PurchaseOrderAppService(
            Substitute.For<IRepository<PurchaseOrder, Guid>>(),
            Substitute.For<IRepository<MaterialRequest, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            Substitute.For<IRepository<DocumentActivityLog, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            null!,
            null!,
            null!,
            new TransactionValidationService(null!, null!),
            CreateEmptyItemValidation(),
            null!,
            null!,
            null!,
            null!)
        {
            LazyServiceProvider = lazy,
        };

        var exCc = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreatePurchaseOrderDto
        {
            CompanyId = companyId,
            SupplierId = Guid.NewGuid(),
            OrderDate = new DateTime(2026, 6, 1),
            CostCenterId = groupCcId,
            Items = [new CreatePurchaseOrderItemDto { ItemId = Guid.NewGuid(), Description = "Steel", Quantity = 1m, UnitPrice = 100m }],
        }));
        exCc.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (exCc.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("cannot be a group");

        var exAcc = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreatePurchaseOrderDto
        {
            CompanyId = companyId,
            SupplierId = Guid.NewGuid(),
            OrderDate = new DateTime(2026, 6, 1),
            Items = [new CreatePurchaseOrderItemDto { ItemId = Guid.NewGuid(), Description = "Steel", Quantity = 1m, UnitPrice = 100m, ExpenseAccountId = groupAccId }],
        }));
        exAcc.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);
    }

    [Fact]
    public async Task PaymentEntryCreate_RejectsCrossCompanyProject()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var leafFromId = Guid.NewGuid();
        var leafToId = Guid.NewGuid();
        var foreignProjId = Guid.NewGuid();

        var leafFrom = new Account(leafFromId, companyA, "1200", "Debtors", AccountType.Asset);
        var leafTo = new Account(leafToId, companyA, "1100", "Cash", AccountType.Asset);
        var foreignProj = new Project(foreignProjId, companyB, "PROJ-B", "Company B Project");

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.FindAsync(leafFromId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(leafFrom);
        accountRepo.FindAsync(leafToId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(leafTo);

        var projRepo = Substitute.For<IRepository<Project, Guid>>();
        projRepo.FindAsync(foreignProjId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignProj);

        var numGen = Substitute.For<IDocumentNumberGenerator>();
        numGen.GenerateAsync("PaymentEntry", companyA).Returns("PE-2026-0001");

        var companyRestriction = CreateEmptyCompanyRestriction();
        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(companyRestriction);
        lazy.LazyGetRequiredService<IRepository<Account, Guid>>().Returns(accountRepo);
        lazy.LazyGetService<IRepository<Project, Guid>>().Returns(projRepo);

        var service = new PaymentEntryAppService(
            Substitute.For<IRepository<PaymentEntry, Guid>>(),
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<PaymentScheduleEntry, Guid>>(),
            Substitute.For<IRepository<PaymentLedgerEntry, Guid>>(),
            numGen,
            null!,
            Substitute.For<IRepository<DocumentActivityLog, Guid>>())
        {
            LazyServiceProvider = lazy,
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreatePaymentEntryDto
        {
            CompanyId = companyA,
            PaymentType = PaymentType.Receive,
            PostingDate = new DateTime(2026, 6, 15),
            PaidAmount = 100m,
            PaidFromAccountId = leafFromId,
            PaidToAccountId = leafToId,
            ProjectId = foreignProjId,
        }));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task BankGuaranteeCreate_RejectsCrossCompanyProject()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var foreignProjId = Guid.NewGuid();
        var foreignProj = new Project(foreignProjId, companyB, "PROJ-B", "Company B Project");

        var projRepo = Substitute.For<IRepository<Project, Guid>>();
        projRepo.FindAsync(foreignProjId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignProj);

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetService<IRepository<Project, Guid>>().Returns(projRepo);

        var service = new BankGuaranteeAppService(Substitute.For<IRepository<BankGuarantee, Guid>>())
        {
            LazyServiceProvider = lazy,
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateBankGuaranteeDto
        {
            CompanyId = companyA,
            BgType = BankGuaranteeType.Providing,
            Amount = 5000m,
            StartDate = new DateTime(2026, 6, 1),
            ValidityDays = 90,
            SupplierId = Guid.NewGuid(),
            ProjectId = foreignProjId,
        }));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task AssetRepairCreate_RejectsCrossCompanyProject()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var foreignProjId = Guid.NewGuid();

        var asset = new Asset(assetId, companyA, "AS-189", "Forklift", new DateTime(2026, 1, 1), 30000m)
        {
            CalculateDepreciation = false,
        };
        asset.Submit();

        var foreignProj = new Project(foreignProjId, companyB, "PROJ-B", "Company B Project");

        var assetRepo = Substitute.For<IRepository<Asset, Guid>>();
        assetRepo.GetAsync(assetId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(asset);

        var projRepo = Substitute.For<IRepository<Project, Guid>>();
        projRepo.FindAsync(foreignProjId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignProj);

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetService<IRepository<Project, Guid>>().Returns(projRepo);

        var service = new AssetRepairAppService(
            Substitute.For<IRepository<AssetRepair, Guid>>(),
            assetRepo,
            Substitute.For<IRepository<AssetActivity, Guid>>(),
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            new AssetRepairMapper(),
            null!)
        {
            LazyServiceProvider = lazy,
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateAssetRepairDto
        {
            CompanyId = companyA,
            AssetId = assetId,
            FailureDate = new DateTime(2026, 6, 1),
            RepairCost = 200m,
            ProjectId = foreignProjId,
        }));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task ShippingRuleCreate_RejectsCrossCompanyProject()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var foreignProjId = Guid.NewGuid();
        var foreignProj = new Project(foreignProjId, companyB, "PROJ-B", "Company B Project");

        var projRepo = Substitute.For<IRepository<Project, Guid>>();
        projRepo.FindAsync(foreignProjId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignProj);

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetService<IRepository<Project, Guid>>().Returns(projRepo);

        var service = new ShippingRuleAppService(Substitute.For<IRepository<ShippingRule, Guid>>())
        {
            LazyServiceProvider = lazy,
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateShippingRuleDto
        {
            CompanyId = companyA,
            Label = "Standard Freight",
            RuleType = ShippingRuleType.Selling,
            CalculationMode = ShippingCalculationMode.Fixed,
            FixedAmount = 20m,
            ProjectId = foreignProjId,
        }));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task PosProfileCreate_RejectsGroupAccountGroupCostCenterAndForeignProject()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var whId = Guid.NewGuid();
        var groupAccId = Guid.NewGuid();
        var groupCcId = Guid.NewGuid();
        var foreignProjId = Guid.NewGuid();

        var leafWh = new Warehouse(whId, companyA, "POS Store");
        var groupAcc = new Account(groupAccId, companyA, "5000", "Write Off Group", AccountType.Expense) { IsGroup = true };
        var groupCc = new CostCenter(groupCcId, companyA, "All CC", isGroup: true);
        var foreignProj = new Project(foreignProjId, companyB, "PROJ-B", "Company B Project");

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.FindAsync(whId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(leafWh);

        var accRepo = Substitute.For<IRepository<Account, Guid>>();
        accRepo.FindAsync(groupAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupAcc);

        var ccRepo = Substitute.For<IRepository<CostCenter, Guid>>();
        ccRepo.FindAsync(groupCcId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupCc);

        var projRepo = Substitute.For<IRepository<Project, Guid>>();
        projRepo.FindAsync(foreignProjId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignProj);

        var companyRestriction = CreateEmptyCompanyRestriction();
        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(companyRestriction);
        lazy.LazyGetService<IRepository<Warehouse, Guid>>().Returns(whRepo);
        lazy.LazyGetService<IRepository<Account, Guid>>().Returns(accRepo);
        lazy.LazyGetService<IRepository<CostCenter, Guid>>().Returns(ccRepo);
        lazy.LazyGetService<IRepository<Project, Guid>>().Returns(projRepo);

        var service = new PosProfileAppService(Substitute.For<IRepository<PosProfile, Guid>>())
        {
            LazyServiceProvider = lazy,
        };

        var exAcc = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdatePosProfileDto
        {
            CompanyId = companyA,
            ProfileName = "Retail Counter 1",
            WarehouseId = whId,
            WriteOffAccountId = groupAccId,
        }));
        exAcc.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);

        var exCc = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdatePosProfileDto
        {
            CompanyId = companyA,
            ProfileName = "Retail Counter 1",
            WarehouseId = whId,
            WriteOffCostCenterId = groupCcId,
        }));
        exCc.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (exCc.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("cannot be a group");

        var exProj = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdatePosProfileDto
        {
            CompanyId = companyA,
            ProfileName = "Retail Counter 1",
            WarehouseId = whId,
            ProjectId = foreignProjId,
        }));
        exProj.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }
}
