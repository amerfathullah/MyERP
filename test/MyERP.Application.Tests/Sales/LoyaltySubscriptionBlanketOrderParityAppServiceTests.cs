using System;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Entities;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Sales;

public abstract class LoyaltySubscriptionBlanketOrderParityAppServiceTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task Subscription_RejectsCrossCompanyParty_AndThrowsEntityNotFoundForMissingId()
    {
        Guid companyAId = default;
        Guid foreignCustomerId = default;
        Guid itemAId = default;

        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var custRepo = GetRequiredService<IRepository<Customer, Guid>>();
            var itemRepo = GetRequiredService<IRepository<Item, Guid>>();

            var compA = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Sub Parity Co A"), autoSave: true);
            var compB = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Sub Parity Co B"), autoSave: true);
            var custB = await custRepo.InsertAsync(new Customer(Guid.NewGuid(), compB.Id, "Foreign Customer"), autoSave: true);
            var itemA = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), compA.Id, "SUB-SVC-1", "SaaS Plan", ItemType.Service), autoSave: true);

            companyAId = compA.Id;
            foreignCustomerId = custB.Id;
            itemAId = itemA.Id;
        });

        var subSvc = GetRequiredService<ISubscriptionAppService>();
        var boSvc = GetRequiredService<IBlanketOrderAppService>();

        var exCompany = await Should.ThrowAsync<BusinessException>(() => subSvc.CreateAsync(new CreateSubscriptionDto
        {
            CompanyId = companyAId,
            PartyId = foreignCustomerId,
            PartyType = "Customer",
            StartDate = new DateTime(2026, 10, 1),
            BillingInterval = "Monthly",
            Plans = [new CreateSubscriptionPlanDto { ItemId = itemAId, Qty = 1m, Rate = 99m }],
        }));
        exCompany.Code.ShouldBe(MyERPDomainErrorCodes.CompanyRestrictionBlocked);

        await Should.ThrowAsync<EntityNotFoundException>(() => subSvc.GetAsync(Guid.NewGuid()));
        await Should.ThrowAsync<EntityNotFoundException>(() => boSvc.GetAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task LoyaltyProgramAndSubscriptionSettings_EnforceParityRules_WithEfCore()
    {
        Guid companyId = default;
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Loyalty Parity Co"), autoSave: true);
            companyId = company.Id;
        });

        var lpSvc = GetRequiredService<ILoyaltyProgramAppService>();
        var settingsSvc = GetRequiredService<ISubscriptionSettingsAppService>();

        await lpSvc.CreateAsync(new CreateLoyaltyProgramDto
        {
            CompanyId = companyId,
            Name = "VIP Rewards",
            ConversionFactor = 10m,
            ExpiryDurationDays = 365,
            Tiers = [new LoyaltyProgramTierDto { TierName = "Silver", MinSpent = 0m, CollectionFactor = 1m, RedemptionFactor = 0.05m }],
        });

        var dupEx = await Should.ThrowAsync<BusinessException>(() => lpSvc.CreateAsync(new CreateLoyaltyProgramDto
        {
            CompanyId = companyId,
            Name = "vip rewards",
            ConversionFactor = 10m,
            ExpiryDurationDays = 365,
            Tiers = [new LoyaltyProgramTierDto { TierName = "Silver", MinSpent = 0m, CollectionFactor = 1m, RedemptionFactor = 0.05m }],
        }));
        dupEx.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);

        var negGraceEx = await Should.ThrowAsync<BusinessException>(() => settingsSvc.UpdateAsync(new UpdateSubscriptionSettingsDto
        {
            GracePeriod = -1,
            CancelAfterGrace = false,
            Prorate = true,
        }));
        negGraceEx.Code.ShouldBe(MyERPDomainErrorCodes.AmountMustBePositive);
    }
}
