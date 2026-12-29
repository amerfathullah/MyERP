using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core.DomainServices;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Permissions;
using MyERP.Sales.Entities;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Sales;

/// <summary>
/// Point of Sale application service.
/// Creates a Sales Invoice in Posted status directly (like ERPNext POS Invoice).
/// Deducts stock from the specified warehouse.
/// </summary>
[Authorize(MyERPPermissions.SalesInvoices.Create)]
public class PosAppService : ApplicationService, IPosAppService
{
    private readonly IRepository<SalesInvoice, Guid> _invoiceRepository;
    private readonly IRepository<Item, Guid> _itemRepository;
    private readonly IDocumentNumberGenerator _numberGenerator;
    private readonly StockValuationService _stockValuationService;
    private readonly BinService _binService;

    public PosAppService(
        IRepository<SalesInvoice, Guid> invoiceRepository,
        IRepository<Item, Guid> itemRepository,
        IDocumentNumberGenerator numberGenerator,
        StockValuationService stockValuationService,
        BinService binService)
    {
        _invoiceRepository = invoiceRepository;
        _itemRepository = itemRepository;
        _numberGenerator = numberGenerator;
        _stockValuationService = stockValuationService;
        _binService = binService;
    }

    public async Task<PosInvoiceDto> CompleteSaleAsync(CreatePosInvoiceDto input)
    {
        // Per ERPNext PR #63506 / commit fa940f8e71: allow backdated POS sessions
        var postingDate = input.PostingDate ?? DateTime.UtcNow.Date;
        var postingTime = input.PostingTime ?? (input.PostingDate ?? DateTime.UtcNow);
        var invoiceDateTime = postingDate.Date.Add(postingTime.TimeOfDay);

        // Validate posting period is not frozen/closed
        var postingOrchestrator = LazyServiceProvider
            .LazyGetRequiredService<Accounting.DomainServices.DocumentPostingOrchestrator>();
        await postingOrchestrator.ValidatePostingPeriodAsync(input.CompanyId, invoiceDateTime, "POS Invoice");

        var companyRestriction = LazyServiceProvider.LazyGetRequiredService<MyERP.Core.DomainServices.CompanyRestrictionValidationService>();
        await companyRestriction.ValidateTransactionCompanyAsync(
            "POS Invoice", input.CompanyId,
            itemIds: input.Items.Select(i => i.ItemId).Distinct().ToArray(),
            customerIds: input.CustomerId.HasValue ? new[] { input.CustomerId.Value } : null);

        // Validate an active POS Opening Entry exists for this POS Profile / company
        // Per ERPNext PR #46907 / commit 3de1b22480: validate if pos is opened before pos invoice creation
        var posOpeningRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PosOpeningEntry, Guid>>();
        var openingQuery = await posOpeningRepo.GetQueryableAsync();

        PosProfile? profile = null;
        var profileRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PosProfile, Guid>>();
        var currentUserId = CurrentUser.Id;

        if (input.PosProfileId.HasValue)
        {
            var profileQuery = await profileRepo.WithDetailsAsync(x => x.Users);
            profile = await AsyncExecuter.FirstOrDefaultAsync(profileQuery.Where(x => x.Id == input.PosProfileId.Value));
            if (profile == null)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.EntityNotFound)
                    .WithData("detail", $"POS Profile {input.PosProfileId.Value} not found.");
            }
            if (profile.IsDisabled)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"POS Profile '{profile.ProfileName}' is disabled.");
            }

            // Authorize cashier: if profile has users configured, cashier must be in the list (ERPNext commit 7fc01a6ec8)
            if (currentUserId.HasValue && profile.Users.Count > 0 && !profile.Users.Any(u => u.UserId == currentUserId.Value))
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.PosProfileUserNotAuthorized)
                    .WithData("user", currentUserId.Value.ToString())
                    .WithData("posProfile", profile.ProfileName);
            }

            var openSessions = openingQuery.Where(
                e => e.CompanyId == input.CompanyId
                    && e.PosProfileId == input.PosProfileId.Value
                    && e.Status == PosOpeningStatus.Open).ToList();
            if (!openSessions.Any())
            {
                var profileName = profile.ProfileName;
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.NoPosOpeningEntry)
                    .WithData("posProfile", profileName);
            }
            if (openSessions.Count > 1)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.PosMultipleOpenSessions)
                    .WithData("posProfile", profile.ProfileName);
            }

            var openingEntry = openSessions[0];
            var openingStart = openingEntry.OpeningDate.Date.Add(openingEntry.OpeningTime.TimeOfDay);

            // Per ERPNext PR #63506 / commit fa940f8e71: allow backdated POS sessions
            if (input.PostingDate.HasValue)
            {
                if (invoiceDateTime.Date != openingEntry.OpeningDate.Date || invoiceDateTime < openingStart)
                {
                    throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.PosPostingDateTimeBeforeOpening)
                        .WithData("openingStart", openingStart.ToString("yyyy-MM-dd HH:mm:ss"));
                }

                if (invoiceDateTime.Date < DateTime.UtcNow.Date)
                {
                    // Backdated session permitted without throwing PosOutdatedOpeningSession
                }
                else if (openingEntry.OpeningDate.Date != DateTime.UtcNow.Date)
                {
                    throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.PosOutdatedOpeningSession)
                        .WithData("openingDate", openingEntry.OpeningDate.ToString("yyyy-MM-dd"))
                        .WithData("currentDate", DateTime.UtcNow.ToString("yyyy-MM-dd"));
                }
            }
            else
            {
                if (invoiceDateTime.Date != openingEntry.OpeningDate.Date || invoiceDateTime < openingStart)
                {
                    if (invoiceDateTime.Date < openingEntry.OpeningDate.Date || invoiceDateTime < openingStart)
                    {
                        throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.PosPostingDateTimeBeforeOpening)
                            .WithData("openingStart", openingStart.ToString("yyyy-MM-dd HH:mm:ss"));
                    }
                }

                if (openingEntry.OpeningDate.Date != DateTime.UtcNow.Date)
                {
                    throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.PosOutdatedOpeningSession)
                        .WithData("openingDate", openingEntry.OpeningDate.ToString("yyyy-MM-dd"))
                        .WithData("currentDate", DateTime.UtcNow.ToString("yyyy-MM-dd"));
                }
            }
        }
        else
        {
            // Auto-resolve default POS profile for current user
            // Per ERPNext PR #58591 (commit 4355f8e60e) & PR #58508 (commit 9018573179)
            if (currentUserId.HasValue)
            {
                var profilesQuery = await profileRepo.WithDetailsAsync(x => x.Users);
                var activeProfiles = await AsyncExecuter.ToListAsync(
                    profilesQuery.Where(x => x.CompanyId == input.CompanyId && !x.IsDisabled));

                profile = activeProfiles.FirstOrDefault(p => p.Users.Any(u => u.UserId == currentUserId.Value && u.IsDefault))
                    ?? activeProfiles.FirstOrDefault(p => p.Users.Any(u => u.UserId == currentUserId.Value))
                    ?? activeProfiles.FirstOrDefault(p => p.Users.Count == 0);
            }

            if (profile != null)
            {
                input.PosProfileId = profile.Id;
                var hasActiveSession = openingQuery.Any(
                    e => e.CompanyId == input.CompanyId
                        && e.PosProfileId == profile.Id
                        && e.Status == PosOpeningStatus.Open);
                if (!hasActiveSession)
                {
                    throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.NoPosOpeningEntry)
                        .WithData("posProfile", profile.ProfileName);
                }
            }
            else
            {
                var hasActiveSession = openingQuery.Any(
                    e => e.CompanyId == input.CompanyId
                        && e.Status == PosOpeningStatus.Open);
                if (!hasActiveSession)
                {
                    throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.NoPosOpeningEntry)
                        .WithData("posProfile", "Default");
                }
            }
        }

        // Walk-in sale: the profile's default customer, as ERPNext set_pos_fields does
        var customerId = input.CustomerId
            ?? profile?.DefaultCustomerId
            ?? throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.PosCustomerRequired);

        var customerRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>();
        var customer = await customerRepo.GetAsync(customerId);
        var partyValidation = LazyServiceProvider.LazyGetRequiredService<PartyValidationService>();
        await partyValidation.ValidatePartyForTransactionAsync("Customer", isDisabled: !customer.IsActive, isFrozen: customer.IsFrozen, customer.Name, input.CompanyId);
        partyValidation.ValidateCustomerNotBlocked(customer.OnHold, customer.ReleaseDate, customer.Name, invoiceDateTime);

        var tenders = await ResolveTendersAsync(input);
        var amountReceived = tenders.Sum(t => t.Amount);

        var invoiceNumber = await _numberGenerator.GenerateAsync("POS", input.CompanyId);

        var invoice = new SalesInvoice(
            GuidGenerator.Create(),
            input.CompanyId,
            customerId,
            invoiceNumber,
            invoiceDateTime,
            CurrentTenant.Id);

        // POS always deducts stock
        invoice.UpdateStock = true;
        invoice.WarehouseId = input.WarehouseId ?? profile?.WarehouseId;
        invoice.IsPos = true;
        invoice.PosProfileId = input.PosProfileId;
        if (profile?.ProjectId.HasValue == true)
        {
            invoice.ProjectId = profile.ProjectId;
        }

        // Multi-currency handling per ERPNext PR #58599 / commit f16f249a38
        var currency = !string.IsNullOrWhiteSpace(input.CurrencyCode)
            ? input.CurrencyCode
            : profile?.CurrencyCode ?? "MYR";
        invoice.CurrencyCode = currency;

        var companyRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Core.Entities.Company, Guid>>();
        var company = await companyRepo.GetAsync(input.CompanyId);
        if (invoice.CostCenterId == null && company.DefaultCostCenterId.HasValue)
        {
            invoice.CostCenterId = company.DefaultCostCenterId;
        }

        if (input.ExchangeRate.HasValue && input.ExchangeRate.Value > 0)
        {
            invoice.ExchangeRate = input.ExchangeRate.Value;
        }
        else
        {
            if (currency != company.CurrencyCode)
            {
                var exchangeService = LazyServiceProvider.LazyGetRequiredService<Accounting.DomainServices.CurrencyExchangeService>();
                invoice.ExchangeRate = await exchangeService.GetExchangeRateAsync(currency, company.CurrencyCode, invoice.IssueDate);
            }
            else
            {
                invoice.ExchangeRate = 1m;
            }
        }

        // POS invoice due date defaults to issue date (ERPNext PR #49232 / commit 77478303fe)
        invoice.DueDate ??= invoice.IssueDate;

        var discountValidator = LazyServiceProvider.LazyGetRequiredService<DomainServices.DiscountCeilingValidationService>();
        foreach (var item in input.Items)
        {
            await discountValidator.ValidateItemDiscountAsync(item.ItemId, item.DiscountPercentage);
            invoice.AddItem(item.ItemId, item.Description, item.Quantity, GetDiscountedRate(item), item.TaxAmount);
        }

        foreach (var tender in tenders)
        {
            invoice.AddPayment(tender.ModeOfPaymentId, tender.ModeName, tender.Type, tender.Amount);
        }

        // Apply optional loyalty redemption before settling counter payment
        if (input.LoyaltyPointsToRedeem < 0)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("requested", input.LoyaltyPointsToRedeem)
                .WithData("detail", "Loyalty Points to redeem must be greater than 0.");
        }

        var loyaltyService = LazyServiceProvider?.LazyGetService<DomainServices.LoyaltyPointService>();
        LoyaltyProgram? resolvedLoyaltyProgram = null;
        var wasLoyaltyAutoMatched = false;
        if (loyaltyService != null && !customer.RepresentsCompanyId.HasValue)
        {
            (resolvedLoyaltyProgram, wasLoyaltyAutoMatched) = await loyaltyService.ResolveProgramForCustomerAsync(
                customer, input.CompanyId, invoiceDateTime);
        }

        if (input.LoyaltyPointsToRedeem > 0)
        {
            if (resolvedLoyaltyProgram == null)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Customer isn't enrolled in any Loyalty Program.");
            }
            if (!resolvedLoyaltyProgram.IsEnabled)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Loyalty Program '{resolvedLoyaltyProgram.Name}' is disabled.");
            }
            if (input.CompanyId != Guid.Empty && resolvedLoyaltyProgram.CompanyId != Guid.Empty && resolvedLoyaltyProgram.CompanyId != input.CompanyId)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("programCompany", resolvedLoyaltyProgram.CompanyId)
                    .WithData("transactionCompany", input.CompanyId)
                    .WithData("detail", "The Loyalty Program isn't valid for the selected company.");
            }

            var availablePoints = await loyaltyService!.GetAvailablePointsAsync(customer.Id, resolvedLoyaltyProgram.Id, invoiceDateTime);
            if (input.LoyaltyPointsToRedeem > availablePoints)
            {
                throw new Volo.Abp.BusinessException("MyERP:03011")
                    .WithData("requested", input.LoyaltyPointsToRedeem)
                    .WithData("available", availablePoints);
            }

            if (resolvedLoyaltyProgram.Tiers.Any())
            {
                var totalSpent = await loyaltyService.GetTotalSpentAsync(customer.Id, resolvedLoyaltyProgram.Id);
                var tier = resolvedLoyaltyProgram.DetermineTier(totalSpent, 0m);
                var baseRedemption = resolvedLoyaltyProgram.CalculateRedemptionValue(input.LoyaltyPointsToRedeem, tier);
                var fx = invoice.ExchangeRate > 0m ? invoice.ExchangeRate : 1m;
                var redemptionValue = Math.Round(baseRedemption / fx, 2, MidpointRounding.AwayFromZero);

                if (redemptionValue > invoice.GrandTotal)
                {
                    throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("redemptionValue", redemptionValue)
                        .WithData("invoiceTotal", invoice.GrandTotal)
                        .WithData("detail", "You can't redeem Loyalty Points having more value than the Total Amount.");
                }

                invoice.LoyaltyPointsRedeemed = input.LoyaltyPointsToRedeem;
                invoice.LoyaltyRedemptionAmount = redemptionValue;
                invoice.LoyaltyProgramId = resolvedLoyaltyProgram.Id;
            }
        }

        // Record customer payment received at counter, net of loyalty redemption and change handed back
        var payableAfterLoyalty = Math.Max(0m, invoice.GrandTotal - invoice.LoyaltyRedemptionAmount);
        invoice.AmountPaid = Math.Min(amountReceived, payableAfterLoyalty);
        invoice.ChangeAmount = Math.Max(amountReceived - payableAfterLoyalty, 0m);
        invoice.BaseChangeAmount = Math.Round(invoice.ChangeAmount * invoice.ExchangeRate, 2);
        invoice.Submit();
        await _invoiceRepository.InsertAsync(invoice, autoSave: true);

        invoice.Post();

        // Post() only flips status — the GL/PLE entries are built here. A "POS Invoice" profile defers them:
        // the consolidated Sales Invoice posts the whole shift when it is closed (PosShiftClosingService),
        // so posting here as well would book the same revenue twice.
        if (profile == null || profile.PostsLedgerOnSale)
        {
            var glService = LazyServiceProvider!.LazyGetRequiredService<Accounting.DomainServices.GlRepostService>();
            await glService.RebuildSalesInvoiceGlAsync(invoice);
        }

        // Loyalty Points: redeem and earn on POS sale (matching ERPNext pos_invoice.py on_submit)
        if (loyaltyService != null && !customer.RepresentsCompanyId.HasValue)
        {
            if (invoice.LoyaltyPointsRedeemed > 0 && invoice.LoyaltyProgramId.HasValue)
            {
                await loyaltyService.RedeemPointsAsync(
                    invoice.LoyaltyProgramId.Value, invoice.CustomerId,
                    invoice.LoyaltyPointsRedeemed, invoice.IssueDate,
                    invoice.CompanyId,
                    invoiceType: "SalesInvoice", invoiceId: invoice.Id, tenantId: invoice.TenantId);
            }

            if (resolvedLoyaltyProgram != null)
            {
                if (wasLoyaltyAutoMatched && !customer.LoyaltyProgramId.HasValue)
                {
                    customer.LoyaltyProgramId = resolvedLoyaltyProgram.Id;
                }

                var eligibleAmount = SalesInvoiceAppService.CalculateLoyaltyEligibleBaseAmount(
                    invoice.GrandTotal, invoice.LoyaltyRedemptionAmount, invoice.ExchangeRate);
                var totalSpent = await loyaltyService.GetTotalSpentAsync(customer.Id, resolvedLoyaltyProgram.Id);
                var earnedEntry = await loyaltyService.EarnPointsAsync(
                    resolvedLoyaltyProgram.Id, customer.Id, invoice.CompanyId,
                    eligibleAmount, totalSpent, invoice.IssueDate,
                    invoiceType: "SalesInvoice", invoiceId: invoice.Id, tenantId: invoice.TenantId);

                if (earnedEntry != null)
                {
                    invoice.LoyaltyProgramId ??= resolvedLoyaltyProgram.Id;
                    invoice.LoyaltyPointsEarned = earnedEntry.Points;
                    customer.LoyaltyProgramTier = earnedEntry.TierName;
                    await customerRepo.UpdateAsync(customer, autoSave: true);
                }
                else if (wasLoyaltyAutoMatched && customer.LoyaltyProgramId == resolvedLoyaltyProgram.Id)
                {
                    await customerRepo.UpdateAsync(customer, autoSave: true);
                }
            }
        }

        await _invoiceRepository.UpdateAsync(invoice, autoSave: true);

        // Deduct stock for stock items using the resolved invoice warehouse (input override or POS profile default)
        if (invoice.WarehouseId.HasValue)
        {
            var effectiveWarehouseId = invoice.WarehouseId.Value;

            // Batch load MaintainStock flags to avoid N+1
            var posItemIds = input.Items.Select(i => i.ItemId).Distinct().ToArray();
            var itemQuery = await _itemRepository.GetQueryableAsync();
            var stockItemIds = itemQuery
                .Where(i => posItemIds.Contains(i.Id) && i.MaintainStock)
                .Select(i => i.Id)
                .ToHashSet();

            decimal totalCogsAmount = 0m;
            foreach (var item in input.Items)
            {
                if (!stockItemIds.Contains(item.ItemId)) continue;

                // Outward stock issues pass incomingRate = 0 so valuation always uses inventory cost
                // (FIFO/LIFO/Moving Average/Standard Cost), never the selling price.
                var sle = await _stockValuationService.CreateLedgerEntryAsync(
                    input.CompanyId, item.ItemId, effectiveWarehouseId,
                    invoice.IssueDate, -item.Quantity, 0m,
                    "SalesInvoice", invoice.Id, CurrentTenant.Id);

                // Use SLE valuation cost (not selling price) to update Bin.StockValue
                var stockValueDelta = sle.StockValueDifference != 0 ? sle.StockValueDifference : sle.StockValue;
                await _binService.ApplyStockMovementAsync(
                    item.ItemId, effectiveWarehouseId, -item.Quantity, stockValueDelta, CurrentTenant.Id);

                if (stockValueDelta < 0m)
                {
                    totalCogsAmount += Math.Abs(stockValueDelta);
                }
            }

            // Perpetual inventory COGS GL: DR Cost of Goods Sold / CR Stock-in-Hand when sale posts GL immediately
            if (totalCogsAmount > 0m
                && company.EnablePerpetualInventory
                && (profile == null || profile.PostsLedgerOnSale)
                && company.DefaultExpenseAccountId.HasValue
                && company.DefaultExpenseAccountId.Value != Guid.Empty)
            {
                var warehouseRepo = LazyServiceProvider?.LazyGetService<IRepository<Warehouse, Guid>>();
                var warehouse = warehouseRepo != null ? await warehouseRepo.FindAsync(effectiveWarehouseId) : null;
                var stockAccountId = warehouse?.DefaultAccountId ?? company.DefaultInventoryAccountId;
                if (stockAccountId.HasValue && stockAccountId.Value != Guid.Empty)
                {
                    var fyRepo = LazyServiceProvider?.LazyGetService<IRepository<Accounting.Entities.FiscalYear, Guid>>();
                    var jeRepo = LazyServiceProvider?.LazyGetService<IRepository<Accounting.Entities.JournalEntry, Guid>>();
                    if (fyRepo != null && jeRepo != null)
                    {
                        var postingDay = invoice.IssueDate.Date;
                        var nextDay = postingDay.AddDays(1);
                        var fiscalYear = (await fyRepo.GetQueryableAsync()).FirstOrDefault(fy =>
                            fy.CompanyId == input.CompanyId
                            && !fy.IsClosed
                            && fy.StartDate < nextDay
                            && fy.EndDate >= postingDay);
                        if (fiscalYear != null)
                        {
                            var cogsJe = new Accounting.Entities.JournalEntry(
                                GuidGenerator.Create(),
                                input.CompanyId,
                                fiscalYear.Id,
                                invoice.IssueDate,
                                CurrentTenant.Id)
                            {
                                ReferenceType = "SalesInvoice",
                                ReferenceId = invoice.Id,
                                Narration = $"POS COGS - {invoice.InvoiceNumber}",
                            };
                            cogsJe.AddLine(company.DefaultExpenseAccountId.Value, totalCogsAmount, isDebit: true,
                                costCenterId: invoice.CostCenterId,
                                description: $"Cost of Goods Sold - {invoice.InvoiceNumber}");
                            cogsJe.AddLine(stockAccountId.Value, totalCogsAmount, isDebit: false,
                                costCenterId: invoice.CostCenterId,
                                description: $"Stock issued - {invoice.InvoiceNumber}");
                            cogsJe.Validate();
                            cogsJe.Post();
                            await jeRepo.InsertAsync(cogsJe, autoSave: true);
                        }
                    }
                }
            }
        }

        return new PosInvoiceDto
        {
            Id = invoice.Id,
            InvoiceNumber = invoice.InvoiceNumber,
            IssueDate = invoice.IssueDate,
            NetTotal = invoice.NetTotal,
            TaxAmount = invoice.TaxAmount,
            GrandTotal = invoice.GrandTotal,
            AmountReceived = amountReceived,
            LoyaltyPointsRedeemed = invoice.LoyaltyPointsRedeemed,
            LoyaltyRedemptionAmount = invoice.LoyaltyRedemptionAmount,
            LoyaltyPointsEarned = invoice.LoyaltyPointsEarned,
            Change = invoice.ChangeAmount,
            BaseChange = invoice.BaseChangeAmount,
            Status = invoice.Status.ToString(),
        };
    }

    private static decimal GetDiscountedRate(PosLineItemDto item) =>
        Math.Round(item.UnitPrice * (1m - item.DiscountPercentage / 100m), 4, MidpointRounding.AwayFromZero);

    /// <summary>
    /// Matches tenders to Mode of Payment masters by name. An unknown name is kept as entered, so the sale
    /// is not lost; shift close then counts it towards the shift's first payment mode.
    /// </summary>
    private async Task<List<(Guid? ModeOfPaymentId, string ModeName, string Type, decimal Amount)>> ResolveTendersAsync(CreatePosInvoiceDto input)
    {
        var requested = input.Payments.Count > 0
            ? input.Payments.Select(p => (Name: p.ModeName.Trim(), p.Amount)).ToList()
            : [(Name: string.IsNullOrWhiteSpace(input.PaymentMethod) ? "Cash" : input.PaymentMethod.Trim(), Amount: input.AmountReceived)];

        var names = requested.Select(r => r.Name).Distinct().ToList();
        var modeRepository = LazyServiceProvider.LazyGetRequiredService<IRepository<Accounting.Entities.ModeOfPayment, Guid>>();
        var modes = (await modeRepository.GetQueryableAsync()).Where(m => names.Contains(m.Name)).ToList();

        var disabled = modes.FirstOrDefault(m => !m.IsActive);
        if (disabled != null)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Mode of Payment '{disabled.Name}' is disabled.");
        }

        return requested.Select(r =>
        {
            var mode = modes.FirstOrDefault(m => m.Name == r.Name);
            var type = mode?.Type ?? (string.Equals(r.Name, "Cash", StringComparison.OrdinalIgnoreCase) ? "Cash" : "General");
            return (mode?.Id, r.Name, type, r.Amount);
        }).ToList();
    }

    public async Task<PagedResultDto<PosItemDto>> SearchItemsAsync(PosItemSearchDto input)
    {
        var query = await _itemRepository.GetQueryableAsync();

        var hideUnavailable = input.HideUnavailableItems;
        Guid? warehouseId = input.WarehouseId;
        HashSet<Guid>? allowedItemGroupIds = null;

        if (input.PosProfileId.HasValue)
        {
            var posProfileRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PosProfile, Guid>>();
            var profileQuery = await posProfileRepo.WithDetailsAsync(x => x.ItemGroups, x => x.Users);
            var profile = await AsyncExecuter.FirstOrDefaultAsync(profileQuery.Where(x => x.Id == input.PosProfileId.Value));
            if (profile != null)
            {
                // Authorize cashier for POS profile in search (ERPNext commit 7fc01a6ec8)
                if (CurrentUser.Id.HasValue && profile.Users.Count > 0 && !profile.Users.Any(u => u.UserId == CurrentUser.Id.Value))
                {
                    throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.PosProfileUserNotAuthorized)
                        .WithData("user", CurrentUser.Id.Value.ToString())
                        .WithData("posProfile", profile.ProfileName);
                }

                hideUnavailable = hideUnavailable || profile.HideUnavailableItems;
                warehouseId ??= profile.WarehouseId;

                if (profile.ItemGroups.Any())
                {
                    allowedItemGroupIds = await GetAllDescendantAndSelfItemGroupIdsAsync(profile.ItemGroups.Select(g => g.ItemGroupId).ToList());
                }
            }
        }

        if (input.ItemGroupId.HasValue)
        {
            var selectedGroupTree = await GetAllDescendantAndSelfItemGroupIdsAsync(new[] { input.ItemGroupId.Value });
            if (allowedItemGroupIds != null)
            {
                allowedItemGroupIds.IntersectWith(selectedGroupTree);
            }
            else
            {
                allowedItemGroupIds = selectedGroupTree;
            }
        }

        if (allowedItemGroupIds != null)
        {
            query = query.Where(i => i.ItemGroupId.HasValue && allowedItemGroupIds.Contains(i.ItemGroupId.Value));
        }

        if (hideUnavailable && warehouseId.HasValue)
        {
            // Per ERPNext PR #47493 / commit 57f3489dfa:
            // Non-stock items (service/digital) are NOT hidden even when HideUnavailableItems is active.
            // Stock items must have actual_qty > 0 in the specified warehouse.
            var binRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Bin, Guid>>();
            var binQuery = await binRepo.GetQueryableAsync();
            var availableStockItemIds = binQuery
                .Where(b => b.WarehouseId == warehouseId.Value && b.ActualQty > 0)
                .Select(b => b.ItemId);

            query = query.Where(i => !i.MaintainStock || availableStockItemIds.Contains(i.Id));
        }

        if (!string.IsNullOrWhiteSpace(input.Search))
        {
            var search = input.Search;
            query = query.Where(i => i.IsActive &&
                (i.ItemName.Contains(search) ||
                 i.ItemCode.Contains(search) ||
                 (i.Barcode != null && i.Barcode.Contains(search)) ||
                 i.Barcodes.Any(b => b.Barcode.Contains(search))));
        }
        else
        {
            query = query.Where(i => i.IsActive);
        }

        var items = query.Take(input.MaxResultCount).ToList();

        // Per ERPNext PR #70639: expose IsStockItem and warehouse AvailableQty so UI displays
        // "0" for out-of-stock stock items instead of mislabeling them as "Non stock item".
        Dictionary<Guid, decimal> qtyByItemId = new();
        if (warehouseId.HasValue)
        {
            var stockItemIds = items.Where(i => i.MaintainStock).Select(i => i.Id).ToList();
            qtyByItemId = await GetWarehouseStockQtyByItemIdAsync(warehouseId.Value, stockItemIds);
        }

        return new PagedResultDto<PosItemDto>(
            items.Count,
            items.Select(i => new PosItemDto
            {
                Id = i.Id,
                ItemCode = i.ItemCode,
                ItemName = i.ItemName,
                SellingPrice = i.StandardSellingPrice ?? 0,
                Uom = i.Uom,
                Barcode = i.Barcode,
                IsStockItem = i.MaintainStock,
                AvailableQty = i.MaintainStock ? qtyByItemId.GetValueOrDefault(i.Id, 0m) : 0m,
            }).ToList());
    }

    private async Task<Dictionary<Guid, decimal>> GetWarehouseStockQtyByItemIdAsync(
        Guid warehouseId,
        IReadOnlyCollection<Guid> stockItemIds)
    {
        if (stockItemIds.Count == 0 || LazyServiceProvider == null)
            return new Dictionary<Guid, decimal>();

        var binRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Bin, Guid>>();
        if (binRepo == null)
            return new Dictionary<Guid, decimal>();

        var binQuery = await binRepo.GetQueryableAsync();
        if (binQuery == null)
            return new Dictionary<Guid, decimal>();

        return binQuery
            .Where(b => b.WarehouseId == warehouseId && stockItemIds.Contains(b.ItemId))
            .Select(b => new { b.ItemId, b.ActualQty })
            .ToList()
            .GroupBy(b => b.ItemId)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.ActualQty));
    }

    public async Task<BarcodeScanResultDto> ScanBarcodeAsync(ScanBarcodeInput input)
    {
        var query = await _itemRepository.GetQueryableAsync();
        var barcode = input.Barcode?.Trim();
        if (string.IsNullOrEmpty(barcode))
            return new BarcodeScanResultDto { Found = false };

        // Per ERPNext barcode_scanner.js: search barcode → item code → serial no
        // Also checks the multi-barcode child table (case/carton codes, alternate symbologies)
        // for items carrying more than one scannable code.
        var item = query.FirstOrDefault(i =>
            i.IsActive && (i.Barcode == barcode || i.ItemCode == barcode
                || i.Barcodes.Any(b => b.Barcode == barcode)));

        if (item == null)
            return new BarcodeScanResultDto { Found = false };

        return new BarcodeScanResultDto
        {
            Found = true,
            ItemId = item.Id,
            ItemCode = item.ItemCode,
            ItemName = item.ItemName,
            Rate = item.StandardSellingPrice ?? 0,
            Uom = item.Uom,
            Barcode = item.Barcode,
        };
    }

    [Authorize(MyERPPermissions.SalesInvoices.Default)]
    public async Task<PosReceiptEmailContentDto> GetReceiptEmailContentAsync(Guid invoiceId)
    {
        var invoice = await _invoiceRepository.GetAsync(invoiceId);
        string defaultText = $"{(invoice.IsPos ? "POS Invoice" : "Sales Invoice")}: {invoice.InvoiceNumber}";

        Core.Entities.EmailTemplate? template = null;
        if (invoice.PosProfileId.HasValue)
        {
            var profileRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PosProfile, Guid>>();
            var profile = await profileRepo.FindAsync(invoice.PosProfileId.Value);
            if (profile?.ReceiptEmailTemplateId.HasValue == true)
            {
                var templateRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.EmailTemplate, Guid>>();
                template = await templateRepo.FindAsync(profile.ReceiptEmailTemplateId.Value);
            }
        }

        string customerName = string.Empty;
        var customerRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>();
        var customer = await customerRepo.FindAsync(invoice.CustomerId);
        if (customer != null) customerName = customer.Name;

        var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["doc.name"] = invoice.InvoiceNumber,
            ["name"] = invoice.InvoiceNumber,
            ["invoice_number"] = invoice.InvoiceNumber,
            ["doc.customer"] = customerName,
            ["doc.customer_name"] = customerName,
            ["customer"] = customerName,
            ["customer_name"] = customerName,
            ["doc.grand_total"] = invoice.GrandTotal.ToString("F2"),
            ["grand_total"] = invoice.GrandTotal.ToString("F2"),
            ["doc.posting_date"] = invoice.IssueDate.ToString("yyyy-MM-dd"),
            ["posting_date"] = invoice.IssueDate.ToString("yyyy-MM-dd"),
        };

        var (subject, message) = Core.Entities.EmailTemplate.GetSubjectAndMessage(
            template,
            vars,
            defaultText,
            defaultText);

        return new PosReceiptEmailContentDto
        {
            Subject = subject,
            Message = message,
        };
    }

    /// <summary>
    /// Computes deterministic default/parent Item Group for a POS Profile using Lowest Common Ancestor (PR #59720).
    /// </summary>
    [Authorize(MyERPPermissions.SalesInvoices.Default)]
    public async Task<ParentItemGroupDto> GetParentItemGroupAsync(Guid posProfileId)
    {
        var posProfileRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PosProfile, Guid>>();
        var profileQuery = await posProfileRepo.WithDetailsAsync(x => x.ItemGroups);
        var profile = await AsyncExecuter.FirstOrDefaultAsync(profileQuery.Where(x => x.Id == posProfileId));

        var itemGroupRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.ItemGroup, Guid>>();
        var allGroups = await itemGroupRepo.GetListAsync();

        if (profile?.ItemGroups.Any() == true)
        {
            var targetIds = profile.ItemGroups.Select(g => g.ItemGroupId).Distinct().ToList();
            var lca = GetLowestCommonAncestorItemGroup(allGroups, targetIds);
            if (lca != null)
            {
                return new ParentItemGroupDto { Id = lca.Id, Name = lca.Name };
            }
        }

        var rootGroup = allGroups.FirstOrDefault(g => !g.ParentId.HasValue && g.IsGroup)
            ?? allGroups.FirstOrDefault(g => !g.ParentId.HasValue)
            ?? allGroups.FirstOrDefault();

        return rootGroup != null
            ? new ParentItemGroupDto { Id = rootGroup.Id, Name = rootGroup.Name }
            : new ParentItemGroupDto { Id = Guid.Empty, Name = "All Item Groups" };
    }

    [Authorize(MyERPPermissions.SalesInvoices.Default)]
    public async Task<List<ParentItemGroupDto>> GetItemGroupsAsync(Guid posProfileId)
    {
        var parent = await GetParentItemGroupAsync(posProfileId);
        var itemGroupRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.ItemGroup, Guid>>();
        var allGroups = await itemGroupRepo.GetListAsync();

        if (parent.Id == Guid.Empty)
        {
            return allGroups.Select(g => new ParentItemGroupDto { Id = g.Id, Name = g.Name }).ToList();
        }

        var descendants = await GetAllDescendantAndSelfItemGroupIdsAsync(new[] { parent.Id });
        return allGroups
            .Where(g => descendants.Contains(g.Id))
            .Select(g => new ParentItemGroupDto { Id = g.Id, Name = g.Name })
            .ToList();
    }

    private async Task<HashSet<Guid>> GetAllDescendantAndSelfItemGroupIdsAsync(IEnumerable<Guid> seedGroupIds)
    {
        var itemGroupRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.ItemGroup, Guid>>();
        var allGroups = await itemGroupRepo.GetListAsync();
        var childrenLookup = allGroups
            .Where(g => g.ParentId.HasValue)
            .GroupBy(g => g.ParentId!.Value)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Id).ToList());

        var result = new HashSet<Guid>(seedGroupIds);
        var queue = new Queue<Guid>(seedGroupIds);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (childrenLookup.TryGetValue(current, out var children))
            {
                foreach (var child in children)
                {
                    if (result.Add(child))
                    {
                        queue.Enqueue(child);
                    }
                }
            }
        }

        return result;
    }

    public static Inventory.Entities.ItemGroup? GetLowestCommonAncestorItemGroup(
        List<Inventory.Entities.ItemGroup> allGroups,
        List<Guid> groupIds)
    {
        if (groupIds == null || groupIds.Count == 0) return null;
        if (groupIds.Count == 1) return allGroups.FirstOrDefault(g => g.Id == groupIds[0]);

        var groupMap = allGroups.ToDictionary(g => g.Id);
        var paths = new List<List<Guid>>();

        foreach (var id in groupIds)
        {
            var path = new List<Guid>();
            var current = id;
            var visited = new HashSet<Guid>();
            while (groupMap.TryGetValue(current, out var node) && visited.Add(current))
            {
                path.Add(current);
                if (!node.ParentId.HasValue) break;
                current = node.ParentId.Value;
            }
            if (path.Count > 0)
            {
                paths.Add(path);
            }
        }

        if (paths.Count == 0) return null;

        var firstPath = paths[0];
        foreach (var ancestorId in firstPath)
        {
            if (paths.All(p => p.Contains(ancestorId)))
            {
                return groupMap.GetValueOrDefault(ancestorId);
            }
        }

        return null;
    }
}

