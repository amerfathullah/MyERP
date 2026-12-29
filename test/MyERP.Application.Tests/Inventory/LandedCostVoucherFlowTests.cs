using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Assets;
using MyERP.Assets.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Dtos;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Inventory;

/// <summary>
/// End-to-end integration tests for Landed Cost Voucher:
/// real SLE valuation adjustment (FIFO &amp; Moving Average + downstream issue rate),
/// manual distribution persistence, Stock charge account guard, SubcontractingReceipt support,
/// fixed-asset validation + draft amount update/cancel reset (ERPNext #71733 / commit 46aa39853d),
/// and cancel period-freeze guard + posting-date reversal JE.
/// </summary>
public abstract class LandedCostVoucherFlowTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    private ILandedCostVoucherAppService LcvService => GetRequiredService<ILandedCostVoucherAppService>();
    private StockValuationService ValuationService => GetRequiredService<StockValuationService>();
    private BinService BinService => GetRequiredService<BinService>();
    private IRepository<Company, Guid> CompanyRepo => GetRequiredService<IRepository<Company, Guid>>();
    private IRepository<FiscalYear, Guid> FiscalYearRepo => GetRequiredService<IRepository<FiscalYear, Guid>>();
    private IRepository<DocumentSeries, Guid> SeriesRepo => GetRequiredService<IRepository<DocumentSeries, Guid>>();
    private IRepository<Account, Guid> AccountRepo => GetRequiredService<IRepository<Account, Guid>>();
    private IRepository<Warehouse, Guid> WarehouseRepo => GetRequiredService<IRepository<Warehouse, Guid>>();
    private IRepository<Item, Guid> ItemRepo => GetRequiredService<IRepository<Item, Guid>>();
    private IRepository<Supplier, Guid> SupplierRepo => GetRequiredService<IRepository<Supplier, Guid>>();
    private IRepository<PurchaseReceipt, Guid> PrRepo => GetRequiredService<IRepository<PurchaseReceipt, Guid>>();
    private IRepository<PurchaseReceiptItem, Guid> PrItemRepo => GetRequiredService<IRepository<PurchaseReceiptItem, Guid>>();
    private IRepository<SubcontractingReceipt, Guid> ScrRepo => GetRequiredService<IRepository<SubcontractingReceipt, Guid>>();
    private IRepository<StockLedgerEntry, Guid> SleRepo => GetRequiredService<IRepository<StockLedgerEntry, Guid>>();
    private IRepository<Bin, Guid> BinRepo => GetRequiredService<IRepository<Bin, Guid>>();
    private IRepository<JournalEntry, Guid> JeRepo => GetRequiredService<IRepository<JournalEntry, Guid>>();
    private IRepository<Asset, Guid> AssetRepo => GetRequiredService<IRepository<Asset, Guid>>();
    private IRepository<AssetCategory, Guid> AssetCategoryRepo => GetRequiredService<IRepository<AssetCategory, Guid>>();

    private sealed record Fixture(
        Company Company,
        FiscalYear FiscalYear,
        Warehouse Warehouse,
        Account StockAccount,
        Account FreightExpenseAccount,
        Account FixedAssetAccount,
        Supplier Supplier,
        AssetCategory AssetCategory);

    private async Task<Fixture> ProvisionAsync(string tag)
    {
        var companyId = Guid.NewGuid();
        var stockAcct = await AccountRepo.InsertAsync(
            new Account(Guid.NewGuid(), companyId, $"1410-{tag}", $"Stock In Hand {tag}", AccountType.Asset)
            {
                AccountSubType = AccountSubType.Stock,
                Currency = "MYR",
            }, autoSave: true);

        var freightAcct = await AccountRepo.InsertAsync(
            new Account(Guid.NewGuid(), companyId, $"5210-{tag}", $"Freight Charge {tag}", AccountType.Expense)
            {
                AccountSubType = AccountSubType.OperatingExpense,
                Currency = "MYR",
            }, autoSave: true);

        var faAcct = await AccountRepo.InsertAsync(
            new Account(Guid.NewGuid(), companyId, $"1610-{tag}", $"Machinery {tag}", AccountType.Asset)
            {
                AccountSubType = AccountSubType.FixedAsset,
                Currency = "MYR",
            }, autoSave: true);

        var company = await CompanyRepo.InsertAsync(new Company(companyId, $"LCV Flow Co {tag}")
        {
            ShortName = tag,
            CurrencyCode = "MYR",
            DefaultInventoryAccountId = stockAcct.Id,
            EnablePerpetualInventory = true,
        }, autoSave: true);

        var fy = await FiscalYearRepo.InsertAsync(new FiscalYear(
            Guid.NewGuid(), companyId, $"FY2026-{tag}",
            new DateTime(2026, 1, 1), new DateTime(2026, 12, 31)), autoSave: true);

        await SeriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), companyId, $"LCV-{tag}", "LCV", $"LCV-{tag}-"), autoSave: true);
        await SeriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), companyId, $"JE-{tag}", "JE", $"JE-{tag}-"), autoSave: true);

        var wh = await WarehouseRepo.InsertAsync(new Warehouse(Guid.NewGuid(), companyId, $"Main WH {tag}")
        {
            DefaultAccountId = stockAcct.Id,
        }, autoSave: true);

        var supplier = await SupplierRepo.InsertAsync(new Supplier(Guid.NewGuid(), companyId, $"Vendor {tag}"), autoSave: true);

        var cat = new AssetCategory(Guid.NewGuid(), $"Machinery Cat {tag}") { AssetAccountId = faAcct.Id };
        cat.AddAccount(Guid.NewGuid(), companyId, faAcct.Id);
        await AssetCategoryRepo.InsertAsync(cat, autoSave: true);

        return new Fixture(company, fy, wh, stockAcct, freightAcct, faAcct, supplier, cat);
    }

    [Fact]
    public async Task SubmitAndCancel_ManualDistribution_AdjustsSleValuation_MatchesBin_AndReversesOnPostingDate()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var f = await ProvisionAsync("LCV1");
            var receiptDate = new DateTime(2026, 5, 10);
            var lcvDate = new DateTime(2026, 5, 12);
            var issueDate = new DateTime(2026, 5, 15);

            var fifoItem = await ItemRepo.InsertAsync(
                new Item(Guid.NewGuid(), f.Company.Id, "ITEM-FIFO-1", "FIFO Widget", ItemType.Goods)
                {
                    ValuationMethod = ValuationMethod.FIFO,
                }, autoSave: true);

            var avgItem = await ItemRepo.InsertAsync(
                new Item(Guid.NewGuid(), f.Company.Id, "ITEM-AVG-1", "MA Widget", ItemType.Goods)
                {
                    ValuationMethod = ValuationMethod.WeightedAverage,
                }, autoSave: true);

            var pr = new PurchaseReceipt(Guid.NewGuid(), f.Company.Id, f.Supplier.Id, f.Warehouse.Id, "PR-LCV-001", receiptDate);
            pr.AddItem(fifoItem.Id, "FIFO Widget", 10m, 100m, 0m);
            pr.AddItem(avgItem.Id, "MA Widget", 5m, 200m, 0m);
            pr.Submit();
            await PrRepo.InsertAsync(pr, autoSave: true);

            // Seed receipt SLEs and Bins (10 @ 100 = 1000, 5 @ 200 = 1000)
            await ValuationService.CreateLedgerEntryAsync(f.Company.Id, fifoItem.Id, f.Warehouse.Id, receiptDate, 10m, 100m, "PurchaseReceipt", pr.Id);
            await BinService.ApplyStockMovementAsync(fifoItem.Id, f.Warehouse.Id, 10m, 1000m);
            await ValuationService.CreateLedgerEntryAsync(f.Company.Id, avgItem.Id, f.Warehouse.Id, receiptDate, 5m, 200m, "PurchaseReceipt", pr.Id);
            await BinService.ApplyStockMovementAsync(avgItem.Id, f.Warehouse.Id, 5m, 1000m);

            // Create Manual LCV: allocate 200 to FIFO item and 100 to MA item (total = 300)
            var created = await LcvService.CreateAsync(new CreateLandedCostVoucherDto
            {
                CompanyId = f.Company.Id,
                PostingDate = lcvDate,
                DistributionMethod = LandedCostDistributionMethod.Manual,
                Items =
                [
                    new CreateLandedCostItemDto
                    {
                        ReceiptId = pr.Id, ReceiptType = "PurchaseReceipt", ItemId = fifoItem.Id,
                        Quantity = 10m, Amount = 1000m, ApplicableCharges = 200m,
                    },
                    new CreateLandedCostItemDto
                    {
                        ReceiptId = pr.Id, ReceiptType = "PurchaseReceipt", ItemId = avgItem.Id,
                        Quantity = 5m, Amount = 1000m, ApplicableCharges = 100m,
                    },
                ],
                Charges =
                [
                    new CreateLandedCostChargeDto
                    {
                        Description = "Ocean Freight",
                        ExpenseAccountId = f.FreightExpenseAccount.Id,
                        Amount = 300m,
                    },
                ],
            });

            created.TotalDistributedAmount.ShouldBe(300m);

            var submitted = await LcvService.SubmitAsync(created.Id);
            submitted.Status.ShouldBe(DocumentStatus.Submitted);

            // Verify FIFO SLE updated: 10 units @ 120 = 1200 (matches Bin!)
            var fifoSles = (await SleRepo.GetQueryableAsync())
                .Where(e => e.ItemId == fifoItem.Id && e.WarehouseId == f.Warehouse.Id)
                .OrderBy(e => e.PostingDateTime).ThenBy(e => e.CreationTime)
                .ToList();
            var fifoLcvSle = fifoSles.Last();
            fifoLcvSle.ViaLandedCostVoucher.ShouldBeTrue();
            fifoLcvSle.BalanceQuantity.ShouldBe(10m);
            fifoLcvSle.BalanceValue.ShouldBe(1200m);
            fifoLcvSle.ValuationRate.ShouldBe(120m);
            // The receipt's own entry carries the charge: 10 @ 120.
            fifoLcvSle.StockValueDifference.ShouldBe(1200m);

            var fifoBin = (await BinRepo.GetQueryableAsync()).Single(b => b.ItemId == fifoItem.Id && b.WarehouseId == f.Warehouse.Id);
            fifoBin.StockValue.ShouldBe(1200m);

            // Verify Moving Average SLE updated: 5 units @ 220 = 1100 (matches Bin!)
            var avgLcvSle = (await SleRepo.GetQueryableAsync())
                .Where(e => e.ItemId == avgItem.Id && e.WarehouseId == f.Warehouse.Id)
                .OrderBy(e => e.PostingDateTime).ThenBy(e => e.CreationTime)
                .Last();
            avgLcvSle.BalanceQuantity.ShouldBe(5m);
            avgLcvSle.BalanceValue.ShouldBe(1100m);
            avgLcvSle.ValuationRate.ShouldBe(220m);
            avgLcvSle.StockValueDifference.ShouldBe(1100m);

            // Downstream stock issue on FIFO item picks up the RM 120 landed-cost rate
            var issueSle = await ValuationService.CreateLedgerEntryAsync(
                f.Company.Id, fifoItem.Id, f.Warehouse.Id, issueDate, -4m, 0m, "DeliveryNote", Guid.NewGuid());
            issueSle.ValuationRate.ShouldBe(120m);
            issueSle.BalanceQuantity.ShouldBe(6m);
            issueSle.BalanceValue.ShouldBe(720m);

            // Cancel LCV -> reversal JE uses lcvDate (not UtcNow), and MA item returns to 1000
            var cancelled = await LcvService.CancelAsync(created.Id);
            cancelled.Status.ShouldBe(DocumentStatus.Cancelled);

            var reversalJe = (await JeRepo.GetQueryableAsync())
                .Single(j => j.ReferenceType == "LandedCostVoucher" && j.ReferenceId == created.Id && j.ReversalOfId != null);
            reversalJe.PostingDate.Date.ShouldBe(lcvDate.Date);
            reversalJe.TotalDebit.ShouldBe(300m);
            reversalJe.TotalCredit.ShouldBe(300m);

            var avgAfterCancel = (await SleRepo.GetQueryableAsync())
                .Where(e => e.ItemId == avgItem.Id && e.WarehouseId == f.Warehouse.Id)
                .OrderBy(e => e.PostingDateTime).ThenBy(e => e.CreationTime)
                .Last();
            avgAfterCancel.BalanceValue.ShouldBe(1000m);
            avgAfterCancel.ValuationRate.ShouldBe(200m);

            var prItemsAfterCancel = (await PrItemRepo.GetQueryableAsync()).Where(i => i.PurchaseReceiptId == pr.Id).ToList();
            prItemsAfterCancel.ShouldAllBe(i => i.LandedCostVoucherAmount == 0m);
        });
    }

    [Fact]
    public async Task FixedAsset_ValidatesAssetQtyAndStatus_UpdatesDraftAmountOnSubmit_AndResetsOnCancel()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var f = await ProvisionAsync("LCVFA");
            var date = new DateTime(2026, 6, 10);

            var assetItem = await ItemRepo.InsertAsync(
                new Item(Guid.NewGuid(), f.Company.Id, "FA-LATHE-1", "CNC Lathe", ItemType.FixedAsset), autoSave: true);

            var pr = new PurchaseReceipt(Guid.NewGuid(), f.Company.Id, f.Supplier.Id, f.Warehouse.Id, "PR-FA-001", date);
            pr.AddItem(assetItem.Id, "CNC Lathe", 2m, 1000m, 0m);
            pr.Submit();
            await PrRepo.InsertAsync(pr, autoSave: true);

            var prItem = pr.Items.Single();

            var lcv = await LcvService.CreateAsync(new CreateLandedCostVoucherDto
            {
                CompanyId = f.Company.Id,
                PostingDate = date,
                DistributionMethod = LandedCostDistributionMethod.BasedOnAmount,
                Items =
                [
                    new CreateLandedCostItemDto
                    {
                        ReceiptId = pr.Id, ReceiptType = "PurchaseReceipt", ItemId = assetItem.Id,
                        Quantity = 2m, Amount = 2000m,
                    },
                ],
                Charges =
                [
                    new CreateLandedCostChargeDto
                    {
                        Description = "Installation & Freight",
                        ExpenseAccountId = f.FreightExpenseAccount.Id,
                        Amount = 400m,
                    },
                ],
            });

            // 1. No assets linked yet -> must throw
            await Should.ThrowAsync<BusinessException>(() => LcvService.SubmitAsync(lcv.Id));

            // 2. Link a Draft asset with qty = 2, purchaseAmount = 2000
            var draftAsset = new Asset(Guid.NewGuid(), f.Company.Id, "AST-LCV-001", "CNC Lathe #1", date, 2000m)
            {
                ItemId = assetItem.Id,
                AssetCategoryId = f.AssetCategory.Id,
                AssetQuantity = 2,
                PurchaseReceiptId = pr.Id,
                PurchaseReceiptItemId = prItem.Id,
            };
            await AssetRepo.InsertAsync(draftAsset, autoSave: true);

            // Submit LCV -> Draft asset updated to 2400, NO stock SLE created, balanced FA GL posted
            await LcvService.SubmitAsync(lcv.Id);

            var updatedAsset = await AssetRepo.GetAsync(draftAsset.Id);
            updatedAsset.PurchaseAmount.ShouldBe(2400m);
            updatedAsset.ValueAfterDepreciation.ShouldBe(2400m);

            var assetSles = (await SleRepo.GetQueryableAsync()).Where(e => e.ItemId == assetItem.Id).ToList();
            assetSles.ShouldBeEmpty();

            var lcvJe = (await JeRepo.GetQueryableAsync())
                .Single(j => j.ReferenceType == "LandedCostVoucher" && j.ReferenceId == lcv.Id && j.ReversalOfId == null);
            lcvJe.Lines.Single(l => l.IsDebit).AccountId.ShouldBe(f.FixedAssetAccount.Id);
            lcvJe.Lines.Single(l => l.IsDebit).Amount.ShouldBe(400m);

            // Cancel LCV -> Draft asset reset back to 2000 (ERPNext #71733 / commit 46aa39853d)
            await LcvService.CancelAsync(lcv.Id);

            var resetAsset = await AssetRepo.GetAsync(draftAsset.Id);
            resetAsset.PurchaseAmount.ShouldBe(2000m);
            resetAsset.ValueAfterDepreciation.ShouldBe(2000m);

            // 3. Submit the asset, then try submitting a new LCV against it -> must throw
            resetAsset.Submit();
            await AssetRepo.UpdateAsync(resetAsset, autoSave: true);

            var lcv2 = await LcvService.CreateAsync(new CreateLandedCostVoucherDto
            {
                CompanyId = f.Company.Id,
                PostingDate = date,
                Items =
                [
                    new CreateLandedCostItemDto
                    {
                        ReceiptId = pr.Id, ReceiptType = "PurchaseReceipt", ItemId = assetItem.Id,
                        Quantity = 2m, Amount = 2000m,
                    },
                ],
                Charges =
                [
                    new CreateLandedCostChargeDto
                    {
                        Description = "Extra Duty",
                        ExpenseAccountId = f.FreightExpenseAccount.Id,
                        Amount = 100m,
                    },
                ],
            });

            await Should.ThrowAsync<BusinessException>(() => LcvService.SubmitAsync(lcv2.Id));
        });
    }

    [Fact]
    public async Task RejectsStockChargeAccount_SupportsSubcontractingReceiptFgOnly_AndGuardsFrozenCancel()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var f = await ProvisionAsync("LCVSCR");
            var date = new DateTime(2026, 7, 5);

            var fgItem = await ItemRepo.InsertAsync(
                new Item(Guid.NewGuid(), f.Company.Id, "FG-SUB-1", "Finished Assembly", ItemType.Goods)
                {
                    ValuationMethod = ValuationMethod.WeightedAverage,
                }, autoSave: true);

            var scrapItem = await ItemRepo.InsertAsync(
                new Item(Guid.NewGuid(), f.Company.Id, "SCRAP-SUB-1", "Metal Scrap", ItemType.Goods)
                {
                    ValuationMethod = ValuationMethod.WeightedAverage,
                }, autoSave: true);

            var scr = new SubcontractingReceipt(Guid.NewGuid(), f.Company.Id, "SCR-LCV-001", date, f.Supplier.Id, Guid.NewGuid())
            {
                WarehouseId = f.Warehouse.Id,
            };
            scr.AddItem(new SubcontractingReceiptItem(Guid.NewGuid(), scr.Id, fgItem.Id, "Finished Assembly", 10m, 50m)
            {
                WarehouseId = f.Warehouse.Id,
            });
            scr.AddItem(new SubcontractingReceiptItem(Guid.NewGuid(), scr.Id, scrapItem.Id, "Metal Scrap", 2m, 5m)
            {
                WarehouseId = f.Warehouse.Id,
                SecondaryItemType = "Scrap",
                ValuationType = SecondaryItemValuationType.ValuationRate,
            });
            scr.Submit();
            await ScrRepo.InsertAsync(scr, autoSave: true);

            await ValuationService.CreateLedgerEntryAsync(f.Company.Id, fgItem.Id, f.Warehouse.Id, date, 10m, 50m, "SubcontractingReceipt", scr.Id);
            await BinService.ApplyStockMovementAsync(fgItem.Id, f.Warehouse.Id, 10m, 500m);

            // Eligible receipts includes SCR; GetReceiptItems returns FG row ONLY (excludes secondary scrap row)
            var eligibleScr = await LcvService.GetEligibleReceiptsAsync(new GetEligibleLandedCostReceiptsInput
            {
                CompanyId = f.Company.Id,
                ReceiptType = "SubcontractingReceipt",
            });
            eligibleScr.ShouldContain(r => r.Id == scr.Id);

            var scrItems = await LcvService.GetReceiptItemsAsync(new GetLandedCostReceiptItemsInput
            {
                CompanyId = f.Company.Id,
                ReceiptType = "SubcontractingReceipt",
                ReceiptIds = [scr.Id],
            });
            scrItems.Count.ShouldBe(1);
            scrItems[0].ItemId.ShouldBe(fgItem.Id);

            // Stock account as charge expense must be rejected (ERPNext landed_cost_voucher.py:242)
            await Should.ThrowAsync<BusinessException>(() => LcvService.CreateAsync(new CreateLandedCostVoucherDto
            {
                CompanyId = f.Company.Id,
                PostingDate = date,
                Items =
                [
                    new CreateLandedCostItemDto
                    {
                        ReceiptId = scr.Id, ReceiptType = "SubcontractingReceipt", ItemId = fgItem.Id,
                        Quantity = 10m, Amount = 500m,
                    },
                ],
                Charges =
                [
                    new CreateLandedCostChargeDto
                    {
                        Description = "Bad Stock Account Charge",
                        ExpenseAccountId = f.StockAccount.Id,
                        Amount = 100m,
                    },
                ],
            }));

            // Valid SCR LCV submits and updates SLE valuation from 50 -> 60
            var lcv = await LcvService.CreateAsync(new CreateLandedCostVoucherDto
            {
                CompanyId = f.Company.Id,
                PostingDate = date,
                Items =
                [
                    new CreateLandedCostItemDto
                    {
                        ReceiptId = scr.Id, ReceiptType = "SubcontractingReceipt", ItemId = fgItem.Id,
                        Quantity = 10m, Amount = 500m,
                    },
                ],
                Charges =
                [
                    new CreateLandedCostChargeDto
                    {
                        Description = "Subcontractor Freight",
                        ExpenseAccountId = f.FreightExpenseAccount.Id,
                        Amount = 100m,
                    },
                ],
            });
            await LcvService.SubmitAsync(lcv.Id);

            var fgSle = (await SleRepo.GetQueryableAsync())
                .Where(e => e.ItemId == fgItem.Id && e.WarehouseId == f.Warehouse.Id)
                .OrderBy(e => e.PostingDateTime).ThenBy(e => e.CreationTime)
                .Last();
            fgSle.BalanceValue.ShouldBe(600m);
            fgSle.ValuationRate.ShouldBe(60m);

            // Close accounting period covering LCV date -> Cancel must be rejected
            var periodRepo = GetRequiredService<IRepository<AccountingPeriod, Guid>>();
            var closedPeriod = new AccountingPeriod(
                Guid.NewGuid(), f.Company.Id, "Jul 2026", new DateTime(2026, 7, 1), new DateTime(2026, 7, 31));
            closedPeriod.Close();
            await periodRepo.InsertAsync(closedPeriod, autoSave: true);

            var cancelEx = await Should.ThrowAsync<BusinessException>(() => LcvService.CancelAsync(lcv.Id));
            cancelEx.Code.ShouldBe(MyERPDomainErrorCodes.AccountingPeriodClosed);
        });
    }
}
