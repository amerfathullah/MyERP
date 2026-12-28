using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core.Entities;
using MyERP.Purchasing.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Purchasing;

public abstract class SupplierScorecardParityAppServiceTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task Scorecard_CreateUpdate_EnrichesSupplier_ReturnsPeriods_AndOnTrashClearsSupplierFlags()
    {
        var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
        var supplierRepo = GetRequiredService<IRepository<Supplier, Guid>>();
        var service = GetRequiredService<ISupplierScorecardAppService>();

        Guid companyId = Guid.Empty;
        Guid supplierId = Guid.Empty;
        Guid scorecardId = Guid.Empty;

        await WithUnitOfWorkAsync(async () =>
        {
            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Scorecard Parity Co"), autoSave: true);
            companyId = company.Id;
            var supplier = await supplierRepo.InsertAsync(new Supplier(Guid.NewGuid(), companyId, "Alpha Components Sdn Bhd"), autoSave: true);
            supplierId = supplier.Id;

            var created = await service.CreateAsync(new CreateScorecardDto
            {
                SupplierId = supplierId,
                CompanyId = companyId,
                PeriodType = ScorecardPeriodType.Monthly,
                Standings = new List<CreateStandingDto>
                {
                    new() { Name = "Poor", MinScore = 0, MaxScore = 40, PreventPos = true, PreventRfqs = true },
                    new() { Name = "Good", MinScore = 40, MaxScore = 100 },
                },
                Criteria = new List<CreateCriterionDto>
                {
                    new() { Name = "Delivery", Weight = 100, MaxScore = 100 },
                },
            });
            scorecardId = created.Id;

            created.SupplierName.ShouldBe("Alpha Components Sdn Bhd");
            created.CurrentStanding.ShouldBe("Good");
            created.Score.ShouldBe(100m);

            // Duplicate scorecard for same supplier blocked
            var dupEx = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateScorecardDto
            {
                SupplierId = supplierId,
                CompanyId = companyId,
                Standings = new List<CreateStandingDto> { new() { Name = "All", MinScore = 0, MaxScore = 100 } },
                Criteria = new List<CreateCriterionDto> { new() { Name = "Delivery", Weight = 100, MaxScore = 100 } },
            }));
            dupEx.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);
        });

        await WithUnitOfWorkAsync(async () =>
        {
            // Out-of-range period score rejected
            var rangeEx = await Should.ThrowAsync<BusinessException>(() => service.SubmitPeriodAsync(scorecardId, new CreateScorecardPeriodDto
            {
                StartDate = new DateTime(2026, 1, 1),
                EndDate = new DateTime(2026, 1, 31),
                Score = 150m,
            }));
            rangeEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

            await service.SubmitPeriodAsync(scorecardId, new CreateScorecardPeriodDto
            {
                StartDate = new DateTime(2026, 1, 1),
                EndDate = new DateTime(2026, 1, 31),
                Score = 75m,
            });
            await service.SubmitPeriodAsync(scorecardId, new CreateScorecardPeriodDto
            {
                StartDate = new DateTime(2026, 2, 1),
                EndDate = new DateTime(2026, 2, 28),
                Score = 25m,
            });

            var periods = await service.GetPeriodsAsync(scorecardId);
            periods.Count.ShouldBe(2);
            periods[0].TotalScore.ShouldBe(25m);
            periods[1].TotalScore.ShouldBe(75m);

            // Update replaces criteria & standings and keeps enforcement flags synced
            var updated = await service.UpdateAsync(scorecardId, new CreateScorecardDto
            {
                SupplierId = supplierId,
                CompanyId = companyId,
                PeriodType = ScorecardPeriodType.Weekly,
                Standings = new List<CreateStandingDto>
                {
                    new() { Name = "Critical", MinScore = 0, MaxScore = 30, PreventPos = true, PreventRfqs = true },
                    new() { Name = "Standard", MinScore = 30, MaxScore = 100 },
                },
                Criteria = new List<CreateCriterionDto>
                {
                    new() { Name = "Delivery", Weight = 60, MaxScore = 100 },
                    new() { Name = "Quality", Weight = 40, MaxScore = 100 },
                },
            });
            updated.PeriodType.ShouldBe("Weekly");
            updated.CurrentStanding.ShouldBe("Critical");
            updated.Criteria.Count.ShouldBe(2);

            var blockedSupplier = await supplierRepo.GetAsync(supplierId);
            blockedSupplier.PreventPurchaseOrders.ShouldBeTrue();
            blockedSupplier.PreventRfqs.ShouldBeTrue();

            // ERPNext on_trash(): deleting scorecard resets Supplier enforcement flags
            await service.DeleteAsync(scorecardId);
            var clearedSupplier = await supplierRepo.GetAsync(supplierId);
            clearedSupplier.PreventPurchaseOrders.ShouldBeFalse();
            clearedSupplier.PreventRfqs.ShouldBeFalse();
        });
    }

    [Fact]
    public async Task ScorecardVariableAppService_EnforcesUniqueLabelAndParamName_AndValidIdentifier()
    {
        var service = GetRequiredService<ISupplierScorecardVariableAppService>();

        await WithUnitOfWorkAsync(async () =>
        {
            var created = await service.CreateAsync(new CreateUpdateSupplierScorecardVariableDto
            {
                VariableLabel = "On Time Delivery Rate",
                ParamName = "on_time_delivery_rate",
                Path = "get_on_time_shipments",
                IsCustom = true,
            });
            created.ParamName.ShouldBe("on_time_delivery_rate");

            var dupParamEx = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateSupplierScorecardVariableDto
            {
                VariableLabel = "Different Label",
                ParamName = "ON_TIME_DELIVERY_RATE",
                Path = "get_on_time_shipments",
            }));
            dupParamEx.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);

            var dupLabelEx = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateSupplierScorecardVariableDto
            {
                VariableLabel = "on time delivery rate",
                ParamName = "another_param",
                Path = "get_on_time_shipments",
            }));
            dupLabelEx.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);

            var badIdEx = await Should.ThrowAsync<BusinessException>(() => service.UpdateAsync(created.Id, new CreateUpdateSupplierScorecardVariableDto
            {
                VariableLabel = "On Time Delivery Rate",
                ParamName = "99_invalid",
                Path = "get_on_time_shipments",
            }));
            badIdEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        });
    }
}
