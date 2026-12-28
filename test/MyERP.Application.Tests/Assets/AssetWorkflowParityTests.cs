using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Assets.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.HumanResources.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Shared;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Assets;

/// <summary>
/// End-to-end Assets workflow parity tests covering:
/// - AssetCapitalization Submit & Cancel on EF Core (without ignored StockItems Include crash),
///   consumed asset with AdditionalCost > 0, historical PostingDate stock reversal, and closed period check.
/// - AssetMovement purpose-specific mandatory target location / custodian guards and non-wiping location updates.
/// - AssetValueAdjustment mandatory DifferenceAccountId, purchase/depreciation date bounds, and AssetName population.
/// </summary>
public abstract class AssetWorkflowParityTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task AssetCapitalization_SubmitAndCancel_WithStockAndAdditionalCostConsumedAsset_SucceedsAndReversesOnPostingDate()
    {
        var companyRepository = GetRequiredService<IRepository<Company, Guid>>();
        var itemRepository = GetRequiredService<IRepository<Item, Guid>>();
        var warehouseRepository = GetRequiredService<IRepository<Warehouse, Guid>>();
        var accountRepository = GetRequiredService<IRepository<Account, Guid>>();
        var categoryRepository = GetRequiredService<IRepository<AssetCategory, Guid>>();
        var assetRepository = GetRequiredService<IRepository<Asset, Guid>>();
        var fiscalYearRepository = GetRequiredService<IRepository<FiscalYear, Guid>>();
        var seriesRepository = GetRequiredService<IRepository<DocumentSeries, Guid>>();
        var sleRepository = GetRequiredService<IRepository<StockLedgerEntry, Guid>>();
        var journalAppService = GetRequiredService<IJournalEntryAppService>();
        var capAppService = GetRequiredService<IAssetCapitalizationAppService>();

        var company = await companyRepository.InsertAsync(new Company(Guid.NewGuid(), "AssetCap Cancel Co"), autoSave: true);
        await fiscalYearRepository.InsertAsync(
            new FiscalYear(Guid.NewGuid(), company.Id, "FY-ACCAP", new DateTime(2025, 1, 1), new DateTime(2027, 12, 31)),
            autoSave: true);
        await seriesRepository.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "JE Cap", "JE", "JECAP-"), autoSave: true);

        var item = await itemRepository.InsertAsync(
            new Item(Guid.NewGuid(), company.Id, "ITM-CAP-1", "Steel Plate", ItemType.Goods), autoSave: true);
        var warehouse = await warehouseRepository.InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, "Cap Store"), autoSave: true);
        var stockAccount = await accountRepository.InsertAsync(
            new Account(Guid.NewGuid(), company.Id, "14CAP", "Cap Stock", AccountType.Asset), autoSave: true);
        warehouse.DefaultAccountId = stockAccount.Id;
        await warehouseRepository.UpdateAsync(warehouse, autoSave: true);

        var fixedAssetAccount = await accountRepository.InsertAsync(
            new Account(Guid.NewGuid(), company.Id, "15CAP", "Cap Fixed Asset", AccountType.Asset), autoSave: true);
        var accumDeprAccount = await accountRepository.InsertAsync(
            new Account(Guid.NewGuid(), company.Id, "16CAP", "Cap Accum Depr", AccountType.Asset), autoSave: true);

        var category = new AssetCategory(Guid.NewGuid(), "Cap Category");
        category.AddAccount(Guid.NewGuid(), company.Id, fixedAssetAccount.Id, accumulatedDepreciationAccountId: accumDeprAccount.Id);
        await categoryRepository.InsertAsync(category, autoSave: true);

        var postingDate = new DateTime(2026, 3, 10);
        await sleRepository.InsertAsync(new StockLedgerEntry(
            Guid.NewGuid(), company.Id, item.Id, warehouse.Id,
            new DateTime(2026, 3, 1), quantityChange: 10m, valuationRate: 25m,
            balanceQuantity: 10m, balanceValue: 250m)
        {
            StockQueue = "[[10,25]]",
        }, autoSave: true);

        var targetAsset = await assetRepository.InsertAsync(
            new Asset(Guid.NewGuid(), company.Id, "AST-CAP-T1", "Composite Press", new DateTime(2026, 3, 1), 0m)
            {
                AssetCategoryId = category.Id,
            }, autoSave: true);

        // Consumed asset has AdditionalCost > 0: PurchaseAmount 1000 + AdditionalCost 200 = Gross 1200;
        // ValueAfterDepreciation = 1100 => Accumulated Depreciation = 100 (positive, not negative!).
        var consumedAsset = new Asset(Guid.NewGuid(), company.Id, "AST-CAP-C1", "Sub-Motor", new DateTime(2026, 1, 1), 1000m)
        {
            AssetCategoryId = category.Id,
            AdditionalCost = 200m,
            ValueAfterDepreciation = 1100m,
        };
        consumedAsset.Submit();
        await assetRepository.InsertAsync(consumedAsset, autoSave: true);

        var created = await capAppService.CreateAsync(new CreateUpdateAssetCapitalizationDto
        {
            CompanyId = company.Id,
            PostingDate = postingDate,
            TargetAssetId = targetAsset.Id,
            StockItems =
            {
                new CreateUpdateAssetCapitalizationStockItemDto
                {
                    ItemId = item.Id, ItemName = item.ItemName, Qty = 2m, Rate = 25m, WarehouseId = warehouse.Id,
                },
            },
            ConsumedAssets =
            {
                new CreateUpdateAssetCapitalizationAssetItemDto
                {
                    AssetId = consumedAsset.Id, AssetName = consumedAsset.AssetName, CurrentValue = 1100m,
                },
            },
        });
        created.TargetAssetName.ShouldBe("Composite Press");

        var submitted = await capAppService.SubmitAsync(created.Id);
        submitted.Status.ShouldBe(AssetCapitalizationStatus.Submitted);
        submitted.TotalCapitalizedAmount.ShouldBe(1150m); // 2*25 stock + 1100 consumed asset

        var journals = await journalAppService.GetListAsync(new CompanyFilteredPagedRequestDto { CompanyId = company.Id, MaxResultCount = 50 });
        var capJe = journals.Items.Single(j => j.ReferenceType == "AssetCapitalization" && j.ReferenceId == created.Id);
        capJe.TotalDebit.ShouldBe(1250m);  // 1150 target + 100 accum depr
        capJe.TotalCredit.ShouldBe(1250m); // 50 stock + 1200 consumed gross cost
        capJe.Lines.ShouldContain(l => l.AccountId == fixedAssetAccount.Id && !l.IsDebit && l.Amount == 1200m);
        capJe.Lines.ShouldContain(l => l.AccountId == accumDeprAccount.Id && l.IsDebit && l.Amount == 100m);

        // Cancel must succeed on EF Core (no InvalidOperationException from ignored StockItems include)
        var cancelled = await capAppService.CancelAsync(created.Id);
        cancelled.Status.ShouldBe(AssetCapitalizationStatus.Cancelled);

        // Stock restored at cap.PostingDate (not UtcNow), bringing qty back to 10
        var sles = (await sleRepository.GetListAsync(s => s.ItemId == item.Id && s.WarehouseId == warehouse.Id))
            .OrderBy(s => s.CreationTime)
            .ToList();
        sles.Count.ShouldBe(3);
        sles[^1].PostingDate.Date.ShouldBe(postingDate.Date);
        sles[^1].QuantityChange.ShouldBe(2m);
        sles[^1].BalanceQuantity.ShouldBe(10m);

        // Target asset book value reverted to 0 and consumed asset restored (ValueAfterDepreciation 1100 < TotalAssetCost 1200 => PartiallyDepreciated)
        var reloadedTarget = await assetRepository.GetAsync(targetAsset.Id);
        reloadedTarget.ValueAfterDepreciation.ShouldBe(0m);
        var reloadedConsumed = await assetRepository.GetAsync(consumedAsset.Id);
        reloadedConsumed.Status.ShouldBe(AssetStatus.PartiallyDepreciated);
    }

    [Fact]
    public async Task AssetCapitalization_SubmitInClosedAccountingPeriod_Throws()
    {
        var companyRepository = GetRequiredService<IRepository<Company, Guid>>();
        var assetRepository = GetRequiredService<IRepository<Asset, Guid>>();
        var periodRepository = GetRequiredService<IRepository<AccountingPeriod, Guid>>();
        var capAppService = GetRequiredService<IAssetCapitalizationAppService>();

        var company = await companyRepository.InsertAsync(new Company(Guid.NewGuid(), "AssetCap Period Co"), autoSave: true);
        var targetAsset = await assetRepository.InsertAsync(
            new Asset(Guid.NewGuid(), company.Id, "AST-CAP-PER", "Period Asset", new DateTime(2026, 2, 1), 0m), autoSave: true);

        var closedPeriod = new AccountingPeriod(
            Guid.NewGuid(), company.Id, "Feb 2026", new DateTime(2026, 2, 1), new DateTime(2026, 2, 28));
        closedPeriod.Close();
        await periodRepository.InsertAsync(closedPeriod, autoSave: true);

        var created = await capAppService.CreateAsync(new CreateUpdateAssetCapitalizationDto
        {
            CompanyId = company.Id,
            PostingDate = new DateTime(2026, 2, 15),
            TargetAssetId = targetAsset.Id,
            ServiceItems =
            {
                new CreateUpdateAssetCapitalizationServiceItemDto
                {
                    ItemId = Guid.NewGuid(), ItemName = "Assembly", Amount = 100m,
                },
            },
        });

        await Should.ThrowAsync<BusinessException>(() => capAppService.SubmitAsync(created.Id));
    }

    [Fact]
    public async Task AssetMovement_Submit_EnforcesRequiredTargetFieldsPerPurpose_AndReceiptReturnsFromCustodian()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepository = GetRequiredService<IRepository<Company, Guid>>();
            var assetRepository = GetRequiredService<IRepository<Asset, Guid>>();
            var locationRepository = GetRequiredService<IRepository<Location, Guid>>();
            var employeeRepository = GetRequiredService<IRepository<Employee, Guid>>();
            var movementAppService = GetRequiredService<IAssetMovementAppService>();

            var company = await companyRepository.InsertAsync(new Company(Guid.NewGuid(), "AssetMove Purpose Co"), autoSave: true);
            var loc1 = await locationRepository.InsertAsync(new Location(Guid.NewGuid(), "Main Store"), autoSave: true);
            var loc2 = await locationRepository.InsertAsync(new Location(Guid.NewGuid(), "Branch Store"), autoSave: true);
            var emp = await employeeRepository.InsertAsync(new Employee(Guid.NewGuid(), company.Id, "EMP-MV-1", "Hana"), autoSave: true);

            var asset = new Asset(Guid.NewGuid(), company.Id, "AST-MV-P1", "Laptop Pro", new DateTime(2026, 1, 1), 4000m);
            asset.Submit();
            asset.LocationId = loc1.Id;
            asset.Location = loc1.LocationName;
            asset.CustodianEmployeeId = emp.Id;
            await assetRepository.InsertAsync(asset, autoSave: true);

            // Transfer without TargetLocation -> rejected (must NOT wipe Location to null)
            var badTransfer = await movementAppService.CreateAsync(new CreateUpdateAssetMovementDto
            {
                CompanyId = company.Id,
                Purpose = AssetMovementPurpose.Transfer,
                AssetId = asset.Id,
                SourceLocationId = loc1.Id,
            });
            var exTransfer = await Should.ThrowAsync<BusinessException>(() => movementAppService.SubmitAsync(badTransfer.Id));
            exTransfer.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
            (exTransfer.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Target Location is required");

            // Issue without ToEmployeeId -> rejected
            var badIssue = await movementAppService.CreateAsync(new CreateUpdateAssetMovementDto
            {
                CompanyId = company.Id,
                Purpose = AssetMovementPurpose.Issue,
                AssetId = asset.Id,
            });
            var exIssue = await Should.ThrowAsync<BusinessException>(() => movementAppService.SubmitAsync(badIssue.Id));
            exIssue.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
            (exIssue.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Employee is required");

            // Receipt without TargetLocation -> rejected
            var badReceipt = await movementAppService.CreateAsync(new CreateUpdateAssetMovementDto
            {
                CompanyId = company.Id,
                Purpose = AssetMovementPurpose.Receipt,
                AssetId = asset.Id,
            });
            await Should.ThrowAsync<BusinessException>(() => movementAppService.SubmitAsync(badReceipt.Id));

            // Valid Receipt with TargetLocation and no ToEmployeeId -> updates location & clears custodian (returned to store)
            var validReceipt = await movementAppService.CreateAsync(new CreateUpdateAssetMovementDto
            {
                CompanyId = company.Id,
                Purpose = AssetMovementPurpose.Receipt,
                AssetId = asset.Id,
                TargetLocationId = loc2.Id,
            });
            await movementAppService.SubmitAsync(validReceipt.Id);

            var reloaded = await assetRepository.GetAsync(asset.Id);
            reloaded.LocationId.ShouldBe(loc2.Id);
            reloaded.CustodianEmployeeId.ShouldBeNull();
        });
    }

    [Fact]
    public async Task AssetValueAdjustment_RejectsMissingDifferenceAccountAndInvalidDates_AndPopulatesAssetName()
    {
        var companyRepository = GetRequiredService<IRepository<Company, Guid>>();
        var accountRepository = GetRequiredService<IRepository<Account, Guid>>();
        var assetRepository = GetRequiredService<IRepository<Asset, Guid>>();
        var adjustmentAppService = GetRequiredService<IAssetValueAdjustmentAppService>();

        var company = await companyRepository.InsertAsync(new Company(Guid.NewGuid(), "AVA Guard Co"), autoSave: true);
        var diffAccount = await accountRepository.InsertAsync(
            new Account(Guid.NewGuid(), company.Id, "3201AVA", "Revaluation Reserve", AccountType.Equity), autoSave: true);

        var asset = new Asset(Guid.NewGuid(), company.Id, "AST-AVA-G1", "Laser Cutter", new DateTime(2026, 2, 1), 10000m)
        {
            CalculateDepreciation = true,
            UsefulLifeMonths = 12,
            FrequencyMonths = 1,
            AvailableForUseDate = new DateTime(2026, 2, 1),
        };
        asset.Submit();
        var bookedEntry = new DepreciationScheduleEntry(Guid.NewGuid(), asset.Id, new DateTime(2026, 3, 31), 500m, 500m)
        {
            IsBooked = true,
            JournalEntryId = Guid.NewGuid(),
        };
        asset.DepreciationSchedule.Add(bookedEntry);
        await assetRepository.InsertAsync(asset, autoSave: true);

        // 1. Missing DifferenceAccountId (Guid.Empty) -> rejected
        var missingAccEx = await Should.ThrowAsync<BusinessException>(() => adjustmentAppService.CreateAsync(new CreateUpdateAssetValueAdjustmentDto
        {
            CompanyId = company.Id,
            AssetId = asset.Id,
            Date = new DateTime(2026, 4, 15),
            CurrentAssetValue = 9500m,
            NewAssetValue = 8500m,
            DifferenceAccountId = Guid.Empty,
        }));
        missingAccEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (missingAccEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Difference Account is required");

        // 2. Date before Asset PurchaseDate -> rejected
        var beforePurchaseEx = await Should.ThrowAsync<BusinessException>(() => adjustmentAppService.CreateAsync(new CreateUpdateAssetValueAdjustmentDto
        {
            CompanyId = company.Id,
            AssetId = asset.Id,
            Date = new DateTime(2026, 1, 15),
            CurrentAssetValue = 9500m,
            NewAssetValue = 8500m,
            DifferenceAccountId = diffAccount.Id,
        }));
        beforePurchaseEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (beforePurchaseEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("purchase date");

        // 3. Date before last booked depreciation date -> rejected
        var beforeDeprEx = await Should.ThrowAsync<BusinessException>(() => adjustmentAppService.CreateAsync(new CreateUpdateAssetValueAdjustmentDto
        {
            CompanyId = company.Id,
            AssetId = asset.Id,
            Date = new DateTime(2026, 3, 15),
            CurrentAssetValue = 9500m,
            NewAssetValue = 8500m,
            DifferenceAccountId = diffAccount.Id,
        }));
        beforeDeprEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (beforeDeprEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("last depreciation entry");

        // 4. Valid adjustment populates AssetName in Create, Get, and GetList
        var created = await adjustmentAppService.CreateAsync(new CreateUpdateAssetValueAdjustmentDto
        {
            CompanyId = company.Id,
            AssetId = asset.Id,
            Date = new DateTime(2026, 4, 15),
            CurrentAssetValue = 9500m,
            NewAssetValue = 8500m,
            DifferenceAccountId = diffAccount.Id,
        });
        created.AssetName.ShouldBe("Laser Cutter");

        var fetched = await adjustmentAppService.GetAsync(created.Id);
        fetched.AssetName.ShouldBe("Laser Cutter");

        var list = await adjustmentAppService.GetListAsync(new PagedAndSortedResultRequestDto { MaxResultCount = 50 });
        list.Items.Single(x => x.Id == created.Id).AssetName.ShouldBe("Laser Cutter");
    }
}
