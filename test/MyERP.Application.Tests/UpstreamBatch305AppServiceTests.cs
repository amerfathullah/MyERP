using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

public class UpstreamBatch305AppServiceTests
{
    #region PR #65445 — Leave unconsolidated POS Invoice & Pick List bundles out of Serial & Batch Summary by default

    [Fact]
    public async Task SerialAndBatchSummaryAppService_ExcludesReservingBundlesByDefaultAndIncludesWhenExplicitlyFiltered()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var whId = Guid.NewGuid();
        var dnId = Guid.NewGuid();
        var posId = Guid.NewGuid();
        var pickListId = Guid.NewGuid();

        var dnBundle = new SerialAndBatchBundle(Guid.NewGuid(), companyId, itemId, whId, BundleTransactionType.Outward, "DeliveryNote", dnId, new DateTime(2026, 12, 10));
        dnBundle.AddEntry(new SerialAndBatchEntry(Guid.NewGuid(), dnBundle.Id, -1m, 100m, serialNo: "SN-DN-1"));

        var posBundle = new SerialAndBatchBundle(Guid.NewGuid(), companyId, itemId, whId, BundleTransactionType.Outward, "PosInvoice", posId, new DateTime(2026, 12, 11));
        posBundle.AddEntry(new SerialAndBatchEntry(Guid.NewGuid(), posBundle.Id, -1m, 100m, serialNo: "SN-POS-1"));

        var pickBundle = new SerialAndBatchBundle(Guid.NewGuid(), companyId, itemId, whId, BundleTransactionType.Outward, "PickList", pickListId, new DateTime(2026, 12, 12));
        pickBundle.AddEntry(new SerialAndBatchEntry(Guid.NewGuid(), pickBundle.Id, -1m, 100m, serialNo: "SN-PL-1"));

        var bundles = new List<SerialAndBatchBundle> { dnBundle, posBundle, pickBundle };

        var bundleRepo = Substitute.For<IRepository<SerialAndBatchBundle, Guid>>();
        bundleRepo.WithDetailsAsync(Arg.Any<Expression<Func<SerialAndBatchBundle, object>>[]>())
            .Returns(_ => Task.FromResult(bundles.AsQueryable()));

        var item = new Item(itemId, companyId, "ITEM-SN", "Serialized Widget", ItemType.Goods) { Uom = "Nos" };
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetListAsync(Arg.Any<Expression<Func<Item, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Item> { item }));

        var wh = new Warehouse(whId, companyId, "Main WH");
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetListAsync(Arg.Any<Expression<Func<Warehouse, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Warehouse> { wh }));

        var batchRepo = Substitute.For<IRepository<Batch, Guid>>();
        var seRepo = Substitute.For<IRepository<StockEntry, Guid>>();
        var prRepo = Substitute.For<IRepository<PurchaseReceipt, Guid>>();
        var dnRepo = Substitute.For<IRepository<DeliveryNote, Guid>>();
        dnRepo.GetListAsync(Arg.Any<Expression<Func<DeliveryNote, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<DeliveryNote>()));
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        var srRepo = Substitute.For<IRepository<StockReconciliation, Guid>>();

        var service = new SerialAndBatchSummaryAppService(
            bundleRepo, itemRepo, whRepo, batchRepo, seRepo, prRepo, dnRepo, siRepo, piRepo, srRepo);

        // Default (no VoucherType filter): excludes PosInvoice and PickList reserving bundles
        var defaultReport = await service.GetReportAsync(new SerialAndBatchSummaryFilterDto
        {
            CompanyId = companyId,
        });
        defaultReport.Rows.Count.ShouldBe(1);
        defaultReport.Rows[0].VoucherType.ShouldBe("DeliveryNote");
        defaultReport.Rows[0].SerialNo.ShouldBe("SN-DN-1");

        // Explicit VoucherType = "PosInvoice": shows the POS Invoice reserving bundle
        var posReport = await service.GetReportAsync(new SerialAndBatchSummaryFilterDto
        {
            CompanyId = companyId,
            VoucherType = "PosInvoice",
        });
        posReport.Rows.Count.ShouldBe(1);
        posReport.Rows[0].VoucherType.ShouldBe("PosInvoice");
        posReport.Rows[0].SerialNo.ShouldBe("SN-POS-1");
    }

    #endregion
}
