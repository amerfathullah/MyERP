using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using Microsoft.Extensions.Logging;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Inventory.BackgroundJobs;

/// <summary>
/// Background job that recalculates stock valuations from a given date for specific items/warehouses.
/// Equivalent to ERPNext's RepostItemValuation doctype which queues repost work.
/// 
/// Per ERPNext rules:
/// - Reposting must run outside configured timeslot (unless override day)
/// - Only one repost per item+warehouse runs at a time (advisory lock)
/// - Backdated entry detection triggers this job automatically
/// - GL entries are recalculated after SLE repost (via GlRepostService)
/// 
/// Per DO-NOT: Skip advisory locking during SLE repost → causes data corruption under concurrency
/// Per gotcha #403: 3-path GL dispatch — item-based reposts may create child RIV docs for chained async processing
/// </summary>
public class RepostItemValuationJob : AsyncBackgroundJob<RepostItemValuationArgs>, ITransientDependency
{
    private readonly StockValuationService _valuationService;
    private readonly BinService _binService;
    private readonly GlRepostService _glRepostService;
    private readonly IRepository<StockLedgerEntry, Guid> _sleRepository;
    private readonly IRepository<JournalEntry, Guid> _journalRepository;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<RepostItemValuationJob> _logger;

    public RepostItemValuationJob(
        StockValuationService valuationService,
        BinService binService,
        GlRepostService glRepostService,
        IRepository<StockLedgerEntry, Guid> sleRepository,
        IRepository<JournalEntry, Guid> journalRepository,
        IServiceProvider serviceProvider,
        ILogger<RepostItemValuationJob> logger)
    {
        _valuationService = valuationService;
        _binService = binService;
        _glRepostService = glRepostService;
        _sleRepository = sleRepository;
        _journalRepository = journalRepository;
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    public override async Task ExecuteAsync(RepostItemValuationArgs args)
    {
        _logger.LogInformation(
            "Repost item valuation starting: Item={ItemId}, Warehouse={WarehouseId}, FromDate={FromDate}",
            args.ItemId, args.WarehouseId, args.FromDate);

        // STALE/DUPLICATE CHECK: Per DO-NOT "Skip advisory locking during SLE repost"
        // If another repost is already InProgress for the same item+warehouse, skip this one.
        // Per ERPNext: Redis lock with 86400s TTL. We use entity status as advisory lock equivalent.
        var repostRepo = (IRepository<RepostItemValuation, Guid>)
            _serviceProvider.GetService(typeof(IRepository<RepostItemValuation, Guid>))!;

        var existingActive = (await repostRepo.GetQueryableAsync())
            .Where(r => r.CompanyId == args.CompanyId
                     && r.ItemId == args.ItemId
                     && r.WarehouseId == args.WarehouseId
                     && r.Status == RepostStatus.InProgress
                     && r.Id != args.RepostId)
            .OrderByDescending(r => r.CreationTime)
            .FirstOrDefault();

        if (existingActive != null)
        {
            // Stale detection: if it's been InProgress for > 1 day, force-fail it and proceed
            var staleCutoff = DateTime.UtcNow.AddDays(-1);
            if (existingActive.CreationTime < staleCutoff)
            {
                _logger.LogWarning(
                    "Stale repost detected (Id={StaleId}, started {Created}). Force-failing and proceeding.",
                    existingActive.Id, existingActive.CreationTime);
                existingActive.Fail("Force-failed: stale repost exceeded 1-day TTL");
                await repostRepo.UpdateAsync(existingActive);
            }
            else
            {
                _logger.LogInformation(
                    "Skipping repost — another repost (Id={ActiveId}) already InProgress for Item={ItemId}, Warehouse={WarehouseId}",
                    existingActive.Id, args.ItemId, args.WarehouseId);

                // Mark this one as skipped
                if (args.RepostId.HasValue)
                {
                    var thisRepost = await repostRepo.FindAsync(args.RepostId.Value);
                    if (thisRepost != null)
                    {
                        thisRepost.MarkSkipped($"Covered by active repost {existingActive.Id}");
                        await repostRepo.UpdateAsync(thisRepost);
                    }
                }
                return;
            }
        }

        // Update RepostItemValuation entity status if tracking ID provided
        RepostItemValuation? repostEntry = null;
        if (args.RepostId.HasValue)
        {
            repostEntry = await repostRepo.FindAsync(args.RepostId.Value);
            if (repostEntry != null)
            {
                repostEntry.StartProcessing();
                await repostRepo.UpdateAsync(repostEntry);
            }
        }

        try
        {
            if (repostEntry?.RepostOnlyAccountingLedgers == true)
            {
                // PR #59307 / commit 18093079d9: Repost only accounting ledgers (GL), leaving stock ledgers
                // and valuation rates untouched.
                if (!string.IsNullOrEmpty(repostEntry.VoucherType) && repostEntry.VoucherId.HasValue)
                {
                    await RepostSingleVoucherGlAsync(args.CompanyId, repostEntry.VoucherType, repostEntry.VoucherId.Value);
                }
                else
                {
                    await RepostAffectedGlEntriesAsync(args);
                }

                _logger.LogInformation(
                    "GL-only repost item valuation completed: VoucherType={VoucherType}, VoucherId={VoucherId}",
                    repostEntry.VoucherType, repostEntry.VoucherId);

                repostEntry.Complete(1);
                await repostRepo.UpdateAsync(repostEntry);
                return;
            }

            // Step 1: Recalculate all SLE valuations from the given date
            await _valuationService.RevaluateFromDateAsync(args.ItemId, args.WarehouseId, args.FromDate);

            // Step 2: Sync Bin to the recalculated post-repost balance.
            // Must SET the absolute balance, not apply a zero delta — the whole point of a
            // repost is that the Bin's running additive total may have drifted from the
            // authoritative SLE-derived balance (backdated entry, correction, etc).
            var balance = await _valuationService.GetCurrentBalanceAsync(args.ItemId, args.WarehouseId);
            await _binService.SetBalanceAsync(
                args.ItemId, args.WarehouseId,
                balance.Quantity, balance.Value,
                args.TenantId);

            // Step 3: Rebuild GL entries for affected stock vouchers
            // Per gotcha #122: GL repost only compares 4 fields (account, cost_center, debit, credit)
            // Per gotcha #402: MAX_WRITES multiplied by 4 during repost
            await RepostAffectedGlEntriesAsync(args);

            _logger.LogInformation(
                "Repost item valuation completed: Item={ItemId}, Warehouse={WarehouseId}, FinalQty={Qty}, FinalValue={Value}",
                args.ItemId, args.WarehouseId, balance.Quantity, balance.Value);

            // Mark repost entry as completed
            if (repostEntry != null)
            {
                repostEntry.Complete(0);
                await repostRepo.UpdateAsync(repostEntry);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            // PR #64038 / commit e91bae192d: Job's time is up; keep repost InProgress and rethrow
            // so the caller/batch loop stops immediately instead of starting the next entry.
            _logger.LogWarning(ex,
                "Repost item valuation timed out or cancelled: Item={ItemId}, Warehouse={WarehouseId}",
                args.ItemId, args.WarehouseId);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Repost item valuation failed: Item={ItemId}, Warehouse={WarehouseId}",
                args.ItemId, args.WarehouseId);

            // Mark repost entry as failed with error details
            if (repostEntry != null)
            {
                repostEntry.Fail(ex.Message);
                await repostRepo.UpdateAsync(repostEntry);
            }

            // Don't re-throw — prevents infinite retry on persistent data issues.
            // Admin can trigger manually via API after investigating the error.
        }
    }

    /// <summary>
    /// Identifies and rebuilds GL entries for all stock vouchers affected by the revaluation.
    /// Per ERPNext: finds all SLEs for this item+warehouse from the repost date,
    /// groups by voucher, and reposts each voucher's GL entries.
    /// Per gotcha #122: GL repost compares only 4 fields (account, cost_center, debit, credit).
    /// Per gotcha #403: 3-path GL dispatch based on settings+type.
    /// </summary>
    private async Task RepostAffectedGlEntriesAsync(RepostItemValuationArgs args)
    {
        // Find all active SLE entries affected by the repost (company-scoped, excluding cancelled SLEs)
        var affectedSles = await _sleRepository.GetListAsync(sle =>
            sle.CompanyId == args.CompanyId
            && sle.ItemId == args.ItemId
            && sle.WarehouseId == args.WarehouseId
            && !sle.IsCancelled
            && sle.PostingDate >= args.FromDate);

        if (!affectedSles.Any())
            return;

        // Group by voucher to find unique affected documents
        var affectedVouchers = affectedSles
            .Where(sle => !string.IsNullOrEmpty(sle.VoucherType) && sle.VoucherId.HasValue)
            .GroupBy(sle => new { sle.VoucherType, VoucherId = sle.VoucherId!.Value })
            .Select(g => new { g.Key.VoucherType, g.Key.VoucherId })
            .ToList();

        int repostedCount = 0;
        int skippedCount = 0;

        foreach (var voucher in affectedVouchers)
        {
            if (voucher.VoucherType == null || !GlRepostService.IsRepostAllowed(voucher.VoucherType))
            {
                skippedCount++;
                continue;
            }

            try
            {
                // Load the source document as IAccountableDocument and repost GL
                var document = await LoadAccountableDocumentAsync(voucher.VoucherType, voucher.VoucherId);
                if (document == null)
                {
                    skippedCount++;
                    continue;
                }

                var result = await _glRepostService.RepostForVoucherAsync(
                    args.CompanyId, voucher.VoucherType, voucher.VoucherId, document);

                if (result != null)
                {
                    repostedCount++;
                    _logger.LogDebug("GL reposted for {VoucherType}/{VoucherId}",
                        voucher.VoucherType, voucher.VoucherId);
                }
                else
                {
                    skippedCount++;
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                // PR #64038: Do not swallow job timeout or cancellation inside per-voucher loop
                throw;
            }
            catch (Exception ex)
            {
                // Per-voucher error isolation: one failure doesn't block others
                _logger.LogWarning(ex, "GL repost failed for {VoucherType}/{VoucherId}",
                    voucher.VoucherType, voucher.VoucherId);
                skippedCount++;
            }
        }

        if (repostedCount > 0 || skippedCount > 0)
        {
            _logger.LogInformation(
                "GL repost complete: {Reposted} reposted, {Skipped} skipped for Item={ItemId}, Warehouse={WarehouseId}",
                repostedCount, skippedCount, args.ItemId, args.WarehouseId);
        }
    }

    private async Task RepostSingleVoucherGlAsync(Guid companyId, string voucherType, Guid voucherId)
    {
        if (!GlRepostService.IsRepostAllowed(voucherType))
            return;

        var document = await LoadAccountableDocumentAsync(voucherType, voucherId);
        if (document == null)
            return;

        await _glRepostService.RepostForVoucherAsync(companyId, voucherType, voucherId, document);
    }

    /// <summary>
    /// Loads a stock voucher document as IAccountableDocument for GL repost.
    /// Only stock-affecting documents (SE, PR, DN) need GL repost after valuation change.
    /// SI/PI only need repost if they have UpdateStock=true.
    /// </summary>
    private async Task<IAccountableDocument?> LoadAccountableDocumentAsync(string voucherType, Guid voucherId)
    {
        switch (voucherType)
        {
            case "StockEntry":
                var seRepo = (IRepository<MyERP.Inventory.Entities.StockEntry, Guid>)
                    _serviceProvider.GetService(typeof(IRepository<MyERP.Inventory.Entities.StockEntry, Guid>))!;
                var se = await seRepo.FindAsync(voucherId);
                return se; // StockEntry implements IAccountableDocument

            case "PurchaseReceipt":
                var prRepo = (IRepository<MyERP.Purchasing.Entities.PurchaseReceipt, Guid>)
                    _serviceProvider.GetService(typeof(IRepository<MyERP.Purchasing.Entities.PurchaseReceipt, Guid>))!;
                var pr = await prRepo.FindAsync(voucherId);
                return pr; // PurchaseReceipt implements IAccountableDocument

            case "DeliveryNote":
                var dnRepo = (IRepository<MyERP.Sales.Entities.DeliveryNote, Guid>)
                    _serviceProvider.GetService(typeof(IRepository<MyERP.Sales.Entities.DeliveryNote, Guid>))!;
                var dn = await dnRepo.FindAsync(voucherId);
                return dn; // DeliveryNote implements IAccountableDocument

            case "SalesInvoice":
                var siRepo = (IRepository<MyERP.Sales.Entities.SalesInvoice, Guid>)
                    _serviceProvider.GetService(typeof(IRepository<MyERP.Sales.Entities.SalesInvoice, Guid>))!;
                var si = await siRepo.FindAsync(voucherId);
                if (si?.UpdateStock == true) return si;
                return null; // SI without UpdateStock doesn't need GL repost from stock valuation change

            case "PurchaseInvoice":
                var piRepo = (IRepository<MyERP.Purchasing.Entities.PurchaseInvoice, Guid>)
                    _serviceProvider.GetService(typeof(IRepository<MyERP.Purchasing.Entities.PurchaseInvoice, Guid>))!;
                var pi = await piRepo.FindAsync(voucherId);
                if (pi?.UpdateStock == true) return pi;
                return null; // PI without UpdateStock doesn't need GL repost from stock valuation change

            default:
                return null;
        }
    }
}

[Serializable]
public class RepostItemValuationArgs
{
    public Guid ItemId { get; set; }
    public Guid WarehouseId { get; set; }
    public DateTime FromDate { get; set; }
    public Guid CompanyId { get; set; }
    public Guid? TenantId { get; set; }

    /// <summary>
    /// Optional: tracking ID for the RepostItemValuation entity (status updates on start/complete/fail).
    /// </summary>
    public Guid? RepostId { get; set; }

    /// <summary>
    /// Optional: limit repost to specific valuation method items.
    /// When null, uses item's configured method.
    /// </summary>
    public string? Reason { get; set; }
}
