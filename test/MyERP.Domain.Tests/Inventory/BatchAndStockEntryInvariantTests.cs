using System;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using Xunit;

namespace MyERP.Domain.Tests.Inventory;

/// <summary>
/// Unit tests for Batch and Stock Entry invariants:
/// - Batch auto-derives ManufacturingDate from reference doc PostingDate if unset (Gotcha #242)
/// - ExpiryDate is derived from ManufacturingDate + ShelfLifeInDays
/// - StockEntry has IsAdditionalTransferEntry flag for tracking excess WO material transfers (Gotcha #179)
/// </summary>
public class BatchAndStockEntryInvariantTests
{
    private readonly Guid _itemId = Guid.NewGuid();
    private readonly Guid _companyId = Guid.NewGuid();

    [Fact]
    public void Batch_DerivesManufacturingDate_FromReferenceDocPostingDate_WhenUnset()
    {
        var postingDate = new DateTime(2026, 8, 15, 0, 0, 0, DateTimeKind.Utc);
        var batch = new Batch(Guid.NewGuid(), _itemId, "BATCH-2026-001")
        {
            ShelfLifeInDays = 30
        };

        batch.DeriveManufacturingDateAndExpiry(postingDate);

        Assert.Equal(postingDate, batch.ManufacturingDate);
        Assert.Equal(postingDate.AddDays(30), batch.ExpiryDate);
    }

    [Fact]
    public void Batch_PreservesExplicitManufacturingDate_OverReferenceDocPostingDate()
    {
        var explicitMfgDate = new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc);
        var postingDate = new DateTime(2026, 8, 15, 0, 0, 0, DateTimeKind.Utc);
        var batch = new Batch(Guid.NewGuid(), _itemId, "BATCH-2026-002")
        {
            ManufacturingDate = explicitMfgDate,
            ShelfLifeInDays = 60
        };

        batch.DeriveManufacturingDateAndExpiry(postingDate);

        Assert.Equal(explicitMfgDate, batch.ManufacturingDate);
        Assert.Equal(explicitMfgDate.AddDays(60), batch.ExpiryDate);
    }

    [Fact]
    public void StockEntry_IsAdditionalTransferEntry_DefaultsFalse_AndCanBeSet()
    {
        var se = new StockEntry(Guid.NewGuid(), _companyId, StockEntryType.MaterialTransfer, DateTime.UtcNow);

        Assert.False(se.IsAdditionalTransferEntry);

        se.IsAdditionalTransferEntry = true;
        Assert.True(se.IsAdditionalTransferEntry);
    }

    [Fact]
    public void StockEntry_IsFgConversion_DefaultsFalse_AndCanBeSet()
    {
        var se = new StockEntry(Guid.NewGuid(), _companyId, StockEntryType.Repack, DateTime.UtcNow);

        Assert.False(se.IsFgConversion);

        se.IsFgConversion = true;
        Assert.True(se.IsFgConversion);
    }

    [Fact]
    public void Batch_ParentBatchId_CanBeSet()
    {
        var parentId = Guid.NewGuid();
        var child = new Batch(Guid.NewGuid(), _itemId, "BATCH-CHILD-001")
        {
            ParentBatchId = parentId
        };

        Assert.Equal(parentId, child.ParentBatchId);
    }

    [Fact]
    public void StockEntry_WeightPerPiece_DefaultsZero_CanBeSet()
    {
        var se = new StockEntry(Guid.NewGuid(), _companyId, StockEntryType.Repack, DateTime.UtcNow);

        Assert.Equal(0m, se.WeightPerPiece);

        se.WeightPerPiece = 10m;
        Assert.Equal(10m, se.WeightPerPiece);
    }

    [Fact]
    public void ValidateBatchSplit_Throws_WhenNonRepack()
    {
        var manager = new MyERP.Inventory.DomainServices.StockEntryManager(
            NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<Warehouse, Guid>>(),
            NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<Item, Guid>>(),
            new MyERP.Core.DomainServices.CompanyRestrictionValidationService(
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.Core.Entities.CompanyRestrictionEntry, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<Item, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.Sales.Entities.Customer, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.Purchasing.Entities.Supplier, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.Accounting.Entities.Account, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<Warehouse, Guid>>()));

        var se = new StockEntry(Guid.NewGuid(), _companyId, StockEntryType.MaterialTransfer, DateTime.UtcNow)
        {
            WeightPerPiece = 10m
        };

        var ex = Assert.Throws<Volo.Abp.BusinessException>(() => manager.ValidateBatchSplit(se));
        Assert.Contains("Repack", ex.Data["detail"]!.ToString());
    }

    [Fact]
    public void ValidateBatchSplit_Throws_WhenMultiRawMaterials()
    {
        var manager = new MyERP.Inventory.DomainServices.StockEntryManager(
            NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<Warehouse, Guid>>(),
            NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<Item, Guid>>(),
            new MyERP.Core.DomainServices.CompanyRestrictionValidationService(
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.Core.Entities.CompanyRestrictionEntry, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<Item, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.Sales.Entities.Customer, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.Purchasing.Entities.Supplier, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.Accounting.Entities.Account, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<Warehouse, Guid>>()));

        var se = new StockEntry(Guid.NewGuid(), _companyId, StockEntryType.Repack, DateTime.UtcNow)
        {
            WeightPerPiece = 10m
        };
        se.AddItem(Guid.NewGuid(), 10m, Guid.NewGuid(), null);
        se.AddItem(Guid.NewGuid(), 10m, Guid.NewGuid(), null); // 2 distinct RM items
        se.AddItem(Guid.NewGuid(), 20m, null, Guid.NewGuid(), isFinishedItem: true);

        var ex = Assert.Throws<Volo.Abp.BusinessException>(() => manager.ValidateBatchSplit(se));
        Assert.Contains("exactly one raw material item type", ex.Data["detail"]!.ToString());
    }

    [Fact]
    public void ValidateBatchSplit_Throws_WhenNotWholePieceCapacity()
    {
        var manager = new MyERP.Inventory.DomainServices.StockEntryManager(
            NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<Warehouse, Guid>>(),
            NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<Item, Guid>>(),
            new MyERP.Core.DomainServices.CompanyRestrictionValidationService(
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.Core.Entities.CompanyRestrictionEntry, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<Item, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.Sales.Entities.Customer, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.Purchasing.Entities.Supplier, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.Accounting.Entities.Account, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<Warehouse, Guid>>()));

        var rmId = Guid.NewGuid();
        var se = new StockEntry(Guid.NewGuid(), _companyId, StockEntryType.Repack, DateTime.UtcNow)
        {
            WeightPerPiece = 10m
        };
        se.AddItem(rmId, 25m, Guid.NewGuid(), null); // 25 is not divisible by 10
        se.AddItem(Guid.NewGuid(), 25m, null, Guid.NewGuid(), isFinishedItem: true);

        var ex = Assert.Throws<Volo.Abp.BusinessException>(() => manager.ValidateBatchSplit(se));
        Assert.Contains("must be an exact multiple", ex.Data["detail"]!.ToString());
    }

    [Fact]
    public void ValidateBatchSplit_Succeeds_WhenValid()
    {
        var manager = new MyERP.Inventory.DomainServices.StockEntryManager(
            NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<Warehouse, Guid>>(),
            NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<Item, Guid>>(),
            new MyERP.Core.DomainServices.CompanyRestrictionValidationService(
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.Core.Entities.CompanyRestrictionEntry, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<Item, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.Sales.Entities.Customer, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.Purchasing.Entities.Supplier, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.Accounting.Entities.Account, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<Warehouse, Guid>>()));

        var rmId = Guid.NewGuid();
        var se = new StockEntry(Guid.NewGuid(), _companyId, StockEntryType.Repack, DateTime.UtcNow)
        {
            WeightPerPiece = 10m
        };
        se.AddItem(rmId, 50m, Guid.NewGuid(), null);
        se.AddItem(Guid.NewGuid(), 50m, null, Guid.NewGuid(), isFinishedItem: true);

        manager.ValidateBatchSplit(se);
    }

    [Fact]
    public void CalculateMaterialCoverage_CapsToMinimumCoverageAcrossRawMaterials()
    {
        var manager = new MyERP.Inventory.DomainServices.StockEntryManager(
            NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<Warehouse, Guid>>(),
            NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<Item, Guid>>(),
            new MyERP.Core.DomainServices.CompanyRestrictionValidationService(
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.Core.Entities.CompanyRestrictionEntry, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<Item, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.Sales.Entities.Customer, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.Purchasing.Entities.Supplier, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.Accounting.Entities.Account, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<Warehouse, Guid>>()));

        var rm1 = Guid.NewGuid();
        var rm2 = Guid.NewGuid();

        var required = new System.Collections.Generic.Dictionary<Guid, decimal>
        {
            [rm1] = 10m,
            [rm2] = 20m
        };

        // Half of rm1 transferred (5/10 = 50%), full rm2 transferred (20/20 = 100%)
        // Target FG qty = 10 -> min coverage = 50% * 10 = 5
        var transferred = new System.Collections.Generic.Dictionary<Guid, decimal>
        {
            [rm1] = 5m,
            [rm2] = 20m
        };

        var coveredFgQty = manager.CalculateMaterialCoverage(10m, required, transferred);
        Assert.Equal(5m, coveredFgQty);
    }

    [Fact]
    public void CalculateIncrementalMaterialCoverage_CalculatesDeltaCoverage()
    {
        var manager = new MyERP.Inventory.DomainServices.StockEntryManager(
            NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<Warehouse, Guid>>(),
            NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<Item, Guid>>(),
            new MyERP.Core.DomainServices.CompanyRestrictionValidationService(
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.Core.Entities.CompanyRestrictionEntry, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<Item, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.Sales.Entities.Customer, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.Purchasing.Entities.Supplier, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.Accounting.Entities.Account, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<Warehouse, Guid>>()));

        var rm1 = Guid.NewGuid();
        var rm2 = Guid.NewGuid();

        var required = new System.Collections.Generic.Dictionary<Guid, decimal>
        {
            [rm1] = 10m,
            [rm2] = 20m
        };

        // First transfer: 10 of rm1, 0 of rm2 -> covered_before = 0
        var alreadyTransferred = new System.Collections.Generic.Dictionary<Guid, decimal>
        {
            [rm1] = 10m,
            [rm2] = 0m
        };

        // Second transfer: 0 of rm1, 10 of rm2 (50% of rm2)
        // total transferred = 10 rm1 (100%), 10 rm2 (50%) -> covered_after = 5
        // delta = 5 - 0 = 5
        var entryTransferred = new System.Collections.Generic.Dictionary<Guid, decimal>
        {
            [rm1] = 0m,
            [rm2] = 10m
        };

        var deltaCoverage = manager.CalculateIncrementalMaterialCoverage(10m, required, alreadyTransferred, entryTransferred);
        Assert.Equal(5m, deltaCoverage);
    }

    [Fact]
    public void ValidateManufacturedQty_ZeroQty_ThrowsValidationException()
    {
        // Per ERPNext PR #58005 (commit b6ca708d9f):
        // FgCompletedQty is mandatory (> 0) on Manufacture stock entries linked to Work Order.
        var manager = new MyERP.Inventory.DomainServices.StockEntryManager(
            NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<Warehouse, Guid>>(),
            NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<Item, Guid>>(),
            new MyERP.Core.DomainServices.CompanyRestrictionValidationService(
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.Core.Entities.CompanyRestrictionEntry, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<Item, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.Sales.Entities.Customer, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.Purchasing.Entities.Supplier, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<MyERP.Accounting.Entities.Account, Guid>>(),
                NSubstitute.Substitute.For<Volo.Abp.Domain.Repositories.IRepository<Warehouse, Guid>>()));

        var entry = new StockEntry(Guid.NewGuid(), _companyId, StockEntryType.Manufacture, DateTime.UtcNow)
        {
            WorkOrderId = Guid.NewGuid(),
            FgCompletedQty = 0m
        };

        var ex = Assert.Throws<Volo.Abp.BusinessException>(() => manager.ValidateManufacturedQty(entry));
        Assert.Equal(MyERP.MyERPDomainErrorCodes.ValidationFailed, ex.Code);
    }

    [Fact]
    public void StockEntryItem_RecalculatesBasicAmountAndAmount_WhenQtyChanges_PerPR60751()
    {
        // Per ERPNext PR #60751 / commit 44b0443ef8:
        // Editing a row's qty recalculates transfer_qty (StockQty), basic_amount, and total amount.
        var entryId = Guid.NewGuid();
        var item = new StockEntryItem(Guid.NewGuid(), entryId, _itemId, 5m, null, Guid.NewGuid(), 20m)
        {
            ConversionFactor = 1m,
            AdditionalCost = 10m
        };

        Assert.Equal(5m, item.StockQty);
        Assert.Equal(100m, item.BasicAmount);
        Assert.Equal(110m, item.Amount);

        // Update quantity and conversion factor
        item.Quantity = 8m;
        item.ConversionFactor = 2m;

        Assert.Equal(16m, item.StockQty);
        // basic_amount = transfer_qty * basic_rate: 16 * 20
        Assert.Equal(320m, item.BasicAmount);
        Assert.Equal(330m, item.Amount);

        // Null valuation rate defaults to 0
        item.ValuationRate = null;
        Assert.Equal(0m, item.BasicAmount);
        Assert.Equal(10m, item.Amount);
    }
}
