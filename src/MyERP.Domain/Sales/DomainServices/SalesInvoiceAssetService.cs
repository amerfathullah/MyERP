using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.DomainServices;
using MyERP.Assets;
using MyERP.Assets.DomainServices;
using MyERP.Assets.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Sales.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Sales.DomainServices;

/// <summary>
/// Fixed asset rows of a Sales Invoice. Port of ERPNext
/// <c>accounts/doctype/sales_invoice/services/fixed_assets.py</c> (FixedAssetService) and of
/// <c>get_gl_entries_for_fixed_asset</c> in its <c>gl_composer.py</c>.
/// </summary>
/// <remarks>
/// ERPNext submits and posts in one step. Here the asset and its depreciation change on submit, and the
/// disposal lines are part of the invoice's own journal, written when the invoice is posted. The asset
/// values are stored on the row on submit, so both steps and any later repost use the same amounts.
/// </remarks>
public class SalesInvoiceAssetService : DomainService
{
    private readonly IRepository<Asset, Guid> _assetRepository;
    private readonly IRepository<AssetActivity, Guid> _activityRepository;
    private readonly IRepository<Item, Guid> _itemRepository;
    private readonly IRepository<Customer, Guid> _customerRepository;
    private readonly IRepository<SalesInvoice, Guid> _invoiceRepository;
    private readonly AssetLifecycleManager _lifecycleManager;
    private readonly DocumentPostingOrchestrator _postingOrchestrator;

    public SalesInvoiceAssetService(
        IRepository<Asset, Guid> assetRepository,
        IRepository<AssetActivity, Guid> activityRepository,
        IRepository<Item, Guid> itemRepository,
        IRepository<Customer, Guid> customerRepository,
        IRepository<SalesInvoice, Guid> invoiceRepository,
        AssetLifecycleManager lifecycleManager,
        DocumentPostingOrchestrator postingOrchestrator)
    {
        _assetRepository = assetRepository;
        _activityRepository = activityRepository;
        _itemRepository = itemRepository;
        _customerRepository = customerRepository;
        _invoiceRepository = invoiceRepository;
        _lifecycleManager = lifecycleManager;
        _postingOrchestrator = postingOrchestrator;
    }

    public static bool HasAssetRows(SalesInvoice invoice) => invoice.Items.Any(IsAssetRow);

    private static bool IsAssetRow(SalesInvoiceItem row) => row.IsFixedAsset && row.AssetId.HasValue;

    private static List<SalesInvoiceItem> GetAssetRows(SalesInvoice invoice) =>
        invoice.Items.Where(IsAssetRow).ToList();

    /// <summary>
    /// Checks the asset rows (<c>validate_fixed_asset</c>). Covers everything that can stop the sale or
    /// return, so call it before anything else of the submit is saved.
    /// </summary>
    public async Task ValidateForSubmitAsync(SalesInvoice invoice)
    {
        invoice.ValidateFixedAssets();
        var original = invoice.IsReturn && invoice.ReturnAgainstId.HasValue
            ? await _invoiceRepository.FindAsync(invoice.ReturnAgainstId.Value)
            : null;
        await RequireAssetOnFixedAssetItemsAsync(invoice, original);
        if (!HasAssetRows(invoice))
            return;

        var isInternalTransfer = await IsInternalTransferAsync(invoice);
        var assets = new Dictionary<Guid, Asset>();
        foreach (var row in GetAssetRows(invoice))
        {
            var rowNumber = GetRowNumber(invoice, row);
            var asset = await _assetRepository.FindAsync(row.AssetId!.Value)
                ?? throw Invalid($"Row #{rowNumber}: The selected asset does not exist.");
            assets[asset.Id] = asset;

            SalesInvoiceManager.ValidateFixedAssetSale(
                invoice.UpdateStock, invoice.IsReturn, invoice.CompanyId, row.ItemId, rowNumber, asset);

            if (invoice.IsReturn)
            {
                if (original == null)
                    throw Invalid($"Row #{rowNumber}: Return Against is required for returning asset {asset.AssetNumber}.");
                if (!GetAssetRows(original).Any(r => r.AssetId == asset.Id))
                    throw Invalid($"Row #{rowNumber}: Asset {asset.AssetNumber} was not sold in Sales Invoice {original.InvoiceNumber}.");
            }

            if (isInternalTransfer)
                continue;
            if (!invoice.IsReturn)
                AssetLifecycleManager.ValidateForDisposal(asset, invoice.IssueDate);
            else if (asset.Status != AssetStatus.Sold)
                throw Invalid($"Row #{rowNumber}: Asset {asset.AssetNumber} cannot be returned, as it is not sold.");

            var accounts = await _lifecycleManager.GetDisposalAccountsAsync(
                asset,
                needsAccumulatedDepreciation: asset.CalculateDepreciation || asset.GrossAssetValue != asset.ValueAfterDepreciation,
                needsDisposalAccount: true);
            if ((accounts.CostCenterId ?? invoice.CostCenterId) == null)
                throw Invalid($"Row #{rowNumber}: Set a cost center on asset {asset.AssetNumber} or a default cost center on the company.");
        }

        foreach (var group in GetAssetRows(invoice).GroupBy(r => r.AssetId!.Value))
        {
            var asset = assets[group.Key];
            var quantity = group.Sum(r => r.Quantity);
            if (quantity > asset.AssetQuantity)
                throw Invalid($"Sell quantity cannot exceed the asset quantity. Asset {asset.AssetName} has only {asset.AssetQuantity} item(s).");
            if (!invoice.IsReturn && (quantity <= 0 || quantity != decimal.Truncate(quantity)))
                throw Invalid($"Quantity of asset {asset.AssetName} must be a whole number greater than zero.");
        }

        // The journal is only written on posting, but depreciation is booked or reversed on submit.
        if (!isInternalTransfer)
            await _postingOrchestrator.ValidatePostingPeriodAsync(invoice.CompanyId, invoice.IssueDate, "SalesInvoice");
    }

    /// <summary>
    /// Sells the assets of the invoice, or takes them back for a return. Call after
    /// <see cref="ValidateForSubmitAsync"/> and once the totals of the invoice are final.
    /// </summary>
    public async Task ApplyOnSubmitAsync(SalesInvoice invoice)
    {
        if (!HasAssetRows(invoice) || await IsInternalTransferAsync(invoice))
            return;

        if (invoice.IsReturn)
        {
            await TakeBackAsync(invoice);
            return;
        }

        var amounts = GetBaseNetAmounts(invoice);
        foreach (var row in GetAssetRows(invoice))
        {
            var asset = await _assetRepository.GetAsync(row.AssetId!.Value);

            // The invoiced asset keeps the quantity sold; the rest moves to a new asset.
            var remainingQuantity = asset.AssetQuantity - (int)row.Quantity;
            if (remainingQuantity > 0)
                await _lifecycleManager.SplitAssetAsync(asset.Id, remainingQuantity);

            await SellAsync(asset, invoice.IssueDate, amounts[row.Id], $"Asset sold: {asset.AssetNumber}", invoice);
            StoreAssetValues(row, asset);
        }
    }

    /// <summary>
    /// Refuses to cancel a return when the asset cannot be sold again on the original sale date
    /// (<c>validate_return_cancellation</c>). Call before anything of the invoice is reversed.
    /// </summary>
    public async Task ValidateForCancelAsync(SalesInvoice invoice)
    {
        if (!invoice.IsReturn || !HasAssetRows(invoice) || await IsInternalTransferAsync(invoice))
            return;

        var saleDate = (await GetOriginalAsync(invoice)).IssueDate;
        foreach (var row in GetReturnedAssetRows(invoice))
        {
            var asset = await _assetRepository.GetAsync(row.AssetId!.Value);
            AssetLifecycleManager.ValidateAssetReturnCancellation(
                isReturn: true, isInternalTransfer: false, saleDate,
                new[] { (GetRowNumber(invoice, row), asset.AssetNumber, true, asset.GetLastBookedDepreciationDate()) });
            AssetLifecycleManager.ValidateForDisposal(asset, saleDate);
        }

        await _postingOrchestrator.ValidatePostingPeriodAsync(invoice.CompanyId, saleDate, "SalesInvoice");
    }

    /// <summary>
    /// Undoes <see cref="ApplyOnSubmitAsync"/>: cancelling a sale gives the asset back, cancelling a
    /// return sells it again on the original sale date.
    /// </summary>
    public async Task ApplyOnCancelAsync(SalesInvoice invoice)
    {
        if (!HasAssetRows(invoice) || await IsInternalTransferAsync(invoice))
            return;

        if (!invoice.IsReturn)
        {
            foreach (var assetId in GetAssetRows(invoice).Select(r => r.AssetId!.Value).Distinct())
            {
                var asset = await _assetRepository.FindAsync(assetId);
                if (asset == null || asset.Status != AssetStatus.Sold)
                    continue;

                await RestoreAsync(asset, reversalDate: null, $"Sale of asset cancelled: {asset.AssetNumber}", invoice);
            }

            return;
        }

        var original = await GetOriginalAsync(invoice);
        var amounts = GetBaseNetAmounts(original);
        foreach (var row in GetReturnedAssetRows(invoice))
        {
            var asset = await _assetRepository.GetAsync(row.AssetId!.Value);
            var soldRow = GetAssetRows(original).First(r => r.AssetId == asset.Id);
            await SellAsync(asset, original.IssueDate, amounts[soldRow.Id],
                $"Return invoice of asset cancelled: {asset.AssetNumber}", invoice);
        }
    }

    /// <summary>
    /// What the invoice journal needs to post the asset rows as disposals instead of income. Uses the
    /// values stored on submit; invoices submitted before those existed use the current asset values.
    /// </summary>
    public async Task<List<AssetDisposalGlSpec>> BuildGlSpecsAsync(SalesInvoice invoice)
    {
        var specs = new List<AssetDisposalGlSpec>();
        if (!HasAssetRows(invoice) || await IsInternalTransferAsync(invoice))
            return specs;

        var netAmounts = GetNetAmounts(invoice);
        var seen = new HashSet<Guid>();
        foreach (var row in GetAssetRows(invoice))
        {
            var asset = await _assetRepository.GetAsync(row.AssetId!.Value);
            // A return may credit one asset on several rows, but the asset comes back only once.
            var isFirst = seen.Add(asset.Id);
            var grossValue = isFirst ? row.AssetGrossValue ?? asset.GrossAssetValue : 0m;
            var bookValue = isFirst ? row.AssetValueAfterDepreciation ?? asset.ValueAfterDepreciation : 0m;
            var accounts = await _lifecycleManager.GetDisposalAccountsAsync(
                asset, needsAccumulatedDepreciation: grossValue != bookValue, needsDisposalAccount: true);

            specs.Add(new AssetDisposalGlSpec(
                row.Id, Math.Abs(netAmounts[row.Id]), grossValue, bookValue, invoice.IsReturn, asset.AssetNumber,
                accounts.FixedAssetAccountId, accounts.AccumulatedDepreciationAccountId,
                accounts.DisposalAccountId!.Value, accounts.CostCenterId ?? invoice.CostCenterId));
        }

        return specs;
    }

    private async Task TakeBackAsync(SalesInvoice invoice)
    {
        foreach (var row in GetAssetRows(invoice).DistinctBy(r => r.AssetId))
        {
            var asset = await _assetRepository.GetAsync(row.AssetId!.Value);
            // The return needs the value the asset was sold at, so read it before depreciation is reversed.
            StoreAssetValues(row, asset);
            await RestoreAsync(asset, invoice.IssueDate, $"Asset returned: {asset.AssetNumber}", invoice);
        }
    }

    private async Task SellAsync(Asset asset, DateTime saleDate, decimal amount, string subject, SalesInvoice invoice)
    {
        await _lifecycleManager.PostDepreciationOnDisposalAsync(asset, saleDate);
        asset.Sell(saleDate, amount);
        await _assetRepository.UpdateAsync(asset, autoSave: true);
        await LogAsync(asset, AssetActivityType.Sold, saleDate, subject, invoice);
    }

    /// <summary>
    /// Reverses only the pro-rata depreciation booked for the sale. Rows booked on their regular schedule
    /// date stay, per ERPNext <c>reverse_depreciation_entry_made_on_disposal</c>.
    /// </summary>
    private async Task RestoreAsync(Asset asset, DateTime? reversalDate, string subject, SalesInvoice invoice)
    {
        foreach (var entry in asset.DepreciationSchedule.Where(r => r.IsDisposalEntry && r.JournalEntryId.HasValue).ToList())
            await _postingOrchestrator.ReverseGlForJournalEntryAsync(entry.JournalEntryId!.Value, reversalDate);

        asset.RemoveDisposalDepreciation();
        asset.Unsell();
        await _assetRepository.UpdateAsync(asset, autoSave: true);
        await LogAsync(asset, AssetActivityType.Restored, reversalDate ?? invoice.IssueDate, subject, invoice);
    }

    private async Task LogAsync(Asset asset, AssetActivityType type, DateTime date, string subject, SalesInvoice invoice)
    {
        await _activityRepository.InsertAsync(new AssetActivity(
            GuidGenerator.Create(), asset.Id, type, subject, date, $"Sales Invoice {invoice.InvoiceNumber}",
            "SalesInvoice", invoice.Id.ToString(), invoice.TenantId));
    }

    /// <summary>
    /// Items of type Fixed Asset need an asset on their row; without one the sale would post as income.
    /// A return only needs it when the original row had one, so that older invoices can still be credited.
    /// </summary>
    private async Task RequireAssetOnFixedAssetItemsAsync(SalesInvoice invoice, SalesInvoice? original)
    {
        foreach (var row in invoice.Items.Where(r => r.AssetId.HasValue))
            row.IsFixedAsset = true;

        var rows = invoice.Items.Where(r => !r.AssetId.HasValue).ToList();
        if (rows.Count == 0)
            return;

        var itemIds = rows.Select(r => r.ItemId).Distinct().ToList();
        var items = (await _itemRepository.GetListAsync(i => itemIds.Contains(i.Id) && i.ItemType == ItemType.FixedAsset))
            .ToDictionary(i => i.Id);

        foreach (var row in rows)
        {
            if (!row.IsFixedAsset && !items.ContainsKey(row.ItemId))
                continue;
            if (invoice.IsReturn && original?.Items.Any(r => r.ItemId == row.ItemId && IsAssetRow(r)) != true)
                continue;

            throw Invalid($"Row #{GetRowNumber(invoice, row)}: You must select an asset for item {row.Description}.");
        }
    }

    /// <summary>
    /// Rows that brought an asset back. Returns submitted before asset values were stored never did, so
    /// there is nothing to undo for them.
    /// </summary>
    private static List<SalesInvoiceItem> GetReturnedAssetRows(SalesInvoice returnInvoice) =>
        GetAssetRows(returnInvoice).Where(r => r.AssetGrossValue.HasValue).ToList();

    private static void StoreAssetValues(SalesInvoiceItem row, Asset asset)
    {
        row.AssetGrossValue = asset.GrossAssetValue;
        row.AssetValueAfterDepreciation = asset.ValueAfterDepreciation;
    }

    /// <summary>Net amount per row after the document discount, in the currency of the invoice.</summary>
    private static Dictionary<Guid, decimal> GetNetAmounts(SalesInvoice invoice) =>
        DeferredAccountingService.GetRowNetAmounts(
            invoice.Items.Select(i => (i.Id, i.LineTotal)), invoice.NetTotal);

    private static Dictionary<Guid, decimal> GetBaseNetAmounts(SalesInvoice invoice) =>
        GetNetAmounts(invoice).ToDictionary(
            p => p.Key,
            p => Math.Round(p.Value * (invoice.ExchangeRate > 0 ? invoice.ExchangeRate : 1m), 2, MidpointRounding.AwayFromZero));

    /// <summary>
    /// A customer that stands for the invoicing company itself. ERPNext moves no asset and books no
    /// disposal for such a transfer.
    /// </summary>
    private async Task<bool> IsInternalTransferAsync(SalesInvoice invoice)
    {
        var customer = await _customerRepository.FindAsync(invoice.CustomerId);
        return customer?.RepresentsCompanyId == invoice.CompanyId;
    }

    private Task<SalesInvoice> GetOriginalAsync(SalesInvoice returnInvoice) =>
        _invoiceRepository.GetAsync(returnInvoice.ReturnAgainstId!.Value);

    private static int GetRowNumber(SalesInvoice invoice, SalesInvoiceItem row) =>
        invoice.Items.ToList().IndexOf(row) + 1;

    private static BusinessException Invalid(string detail) =>
        new BusinessException(MyERPDomainErrorCodes.ValidationFailed).WithData("detail", detail);
}
