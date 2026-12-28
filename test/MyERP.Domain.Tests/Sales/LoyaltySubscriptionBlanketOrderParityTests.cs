using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Sales;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Entities;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP.Domain.Tests.Sales;

public class LoyaltySubscriptionBlanketOrderParityTests
{
    [Fact]
    public void Subscription_AddPlan_RejectsNonPositiveQtyAndNegativeRate()
    {
        var sub = new Subscription(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Customer", DateTime.UtcNow.Date, "Monthly");

        var qtyEx = Should.Throw<BusinessException>(() => sub.AddPlan(Guid.NewGuid(), 0m, 100m));
        qtyEx.Code.ShouldBe(MyERPDomainErrorCodes.AmountMustBePositive);

        var rateEx = Should.Throw<BusinessException>(() => sub.AddPlan(Guid.NewGuid(), 1m, -5m));
        rateEx.Code.ShouldBe(MyERPDomainErrorCodes.AmountMustBePositive);
    }

    [Fact]
    public void Subscription_Restart_ClearsPastEndDateBeforeRestartDate()
    {
        var sub = new Subscription(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Customer", new DateTime(2026, 1, 1), "Monthly")
        {
            EndDate = new DateTime(2026, 3, 31),
        };
        sub.Cancel(new DateTime(2026, 2, 15));

        sub.Restart(new DateTime(2026, 6, 1));

        sub.Status.ShouldBe(SubscriptionStatus.Active);
        sub.StartDate.ShouldBe(new DateTime(2026, 6, 1));
        sub.EndDate.ShouldBeNull();
    }

    [Fact]
    public async Task SubscriptionSettingsAppService_RejectsNegativeGracePeriod_AndSavesZero()
    {
        var existing = new List<SubscriptionSettings>();
        var repo = Substitute.For<IRepository<SubscriptionSettings, Guid>>();
        repo.GetQueryableAsync().Returns(_ => Task.FromResult(existing.AsQueryable()));
        repo.InsertAsync(Arg.Any<SubscriptionSettings>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var entity = ci.Arg<SubscriptionSettings>();
                existing.Add(entity);
                return Task.FromResult(entity);
            });

        var svc = new SubscriptionSettingsAppService(repo);

        var ex = await Should.ThrowAsync<BusinessException>(() => svc.UpdateAsync(new UpdateSubscriptionSettingsDto
        {
            GracePeriod = -3,
            CancelAfterGrace = true,
            Prorate = true,
        }));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.AmountMustBePositive);

        var saved = await svc.UpdateAsync(new UpdateSubscriptionSettingsDto
        {
            GracePeriod = 0,
            CancelAfterGrace = true,
            Prorate = false,
        });
        saved.GracePeriod.ShouldBe(0);
        saved.CancelAfterGrace.ShouldBeTrue();
        saved.Prorate.ShouldBeFalse();
    }

    [Fact]
    public async Task LoyaltyProgramAppService_EnforcesUniqueTrimmedNamePerCompany()
    {
        var companyId = Guid.NewGuid();
        var existing = new List<LoyaltyProgram>();
        var repo = Substitute.For<IRepository<LoyaltyProgram, Guid>>();
        repo.GetQueryableAsync().Returns(_ => Task.FromResult(existing.AsQueryable()));
        repo.InsertAsync(Arg.Any<LoyaltyProgram>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var entity = ci.Arg<LoyaltyProgram>();
                existing.Add(entity);
                return Task.FromResult(entity);
            });

        var entryRepo = Substitute.For<IRepository<LoyaltyPointEntry, Guid>>();
        var svc = new LoyaltyProgramAppService(repo, entryRepo, new LoyaltyPointService(repo, entryRepo));

        var created = await svc.CreateAsync(new CreateLoyaltyProgramDto
        {
            CompanyId = companyId,
            Name = "  Gold Club  ",
            ConversionFactor = 10m,
            ExpiryDurationDays = 365,
            Tiers = [new LoyaltyProgramTierDto { TierName = "Bronze", MinSpent = 0m, CollectionFactor = 1m, RedemptionFactor = 0.01m }],
        });
        created.Name.ShouldBe("Gold Club");

        var dupEx = await Should.ThrowAsync<BusinessException>(() => svc.CreateAsync(new CreateLoyaltyProgramDto
        {
            CompanyId = companyId,
            Name = "gold club",
            ConversionFactor = 10m,
            ExpiryDurationDays = 365,
            Tiers = [new LoyaltyProgramTierDto { TierName = "Bronze", MinSpent = 0m, CollectionFactor = 1m, RedemptionFactor = 0.01m }],
        }));
        dupEx.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);
    }

    [Fact]
    public async Task SubscriptionAndBlanketOrder_ThrowEntityNotFound_OnMissingId()
    {
        var subRepo = Substitute.For<IRepository<Subscription, Guid>>();
        subRepo.WithDetailsAsync().Returns(Task.FromResult(Array.Empty<Subscription>().AsQueryable()));
        var subSvc = new SubscriptionAppService(
            subRepo,
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            new SubscriptionBillingEngine(subRepo));

        await Should.ThrowAsync<EntityNotFoundException>(() => subSvc.GetAsync(Guid.NewGuid()));
        await Should.ThrowAsync<EntityNotFoundException>(() => subSvc.CancelAsync(Guid.NewGuid()));

        var boRepo = Substitute.For<IRepository<BlanketOrder, Guid>>();
        boRepo.WithDetailsAsync().Returns(Task.FromResult(Array.Empty<BlanketOrder>().AsQueryable()));
        var boSvc = new BlanketOrderAppService(boRepo);

        await Should.ThrowAsync<EntityNotFoundException>(() => boSvc.GetAsync(Guid.NewGuid()));
        await Should.ThrowAsync<EntityNotFoundException>(() => boSvc.SubmitAsync(Guid.NewGuid()));
    }
}
