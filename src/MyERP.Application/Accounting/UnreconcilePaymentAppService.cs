using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Accounting.Entities;
using MyERP.Permissions;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Accounting;

/// <summary>
/// Unlinks a Payment Entry or Journal Entry from the invoices/orders it settled, by delinking
/// the Payment Ledger Entry rows created for it. Since Outstanding = SUM(PLE where !Delinked),
/// setting Delinked=true is sufficient to restore the target document's outstanding balance —
/// no separate cache recompute is needed (see PaymentLedgerEntry doc comment).
/// </summary>
[Authorize(MyERPPermissions.UnreconcilePayments.Default)]
public class UnreconcilePaymentAppService : ApplicationService, IUnreconcilePaymentAppService
{
    private readonly IRepository<UnreconcilePayment, Guid> _repository;
    private readonly IRepository<PaymentLedgerEntry, Guid> _pleRepository;
    private readonly DomainServices.DocumentPostingOrchestrator _postingOrchestrator;

    public UnreconcilePaymentAppService(
        IRepository<UnreconcilePayment, Guid> repository,
        IRepository<PaymentLedgerEntry, Guid> pleRepository,
        DomainServices.DocumentPostingOrchestrator postingOrchestrator)
    {
        _repository = repository;
        _pleRepository = pleRepository;
        _postingOrchestrator = postingOrchestrator;
    }

    private Guid CreateGuid() => LazyServiceProvider != null ? GuidGenerator.Create() : Guid.NewGuid();

    private async Task ValidateUnreconcilePostingPeriodsAsync(Guid companyId, System.Collections.Generic.IEnumerable<DateTime> postingDates)
    {
        if (_postingOrchestrator is null) return;
        foreach (var date in postingDates.Select(d => d.Date).Distinct())
        {
            await _postingOrchestrator.ValidatePostingPeriodAsync(companyId, date, "UnreconcilePayment");
        }
    }

    public async Task<UnreconcilePaymentDto> GetAsync(Guid id)
    {
        var entity = (await _repository.WithDetailsAsync()).First(u => u.Id == id);
        return MapToDto(entity);
    }

    public async Task<PagedResultDto<UnreconcilePaymentDto>> GetListAsync(GetUnreconcilePaymentListDto input)
    {
        var query = (await _repository.WithDetailsAsync()).AsQueryable();
        if (input.CompanyId.HasValue)
            query = query.Where(u => u.CompanyId == input.CompanyId.Value);

        var totalCount = query.Count();
        var items = query.OrderByDescending(u => u.CreationTime)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();

        return new PagedResultDto<UnreconcilePaymentDto>(totalCount, items.Select(MapToDto).ToList());
    }

    [Authorize(MyERPPermissions.UnreconcilePayments.Create)]
    public async Task<UnreconcilePaymentDto> CreateAsync(CreateUnreconcilePaymentDto input)
    {
        // Authorize write permission on the underlying target voucher (ERPNext PR #59358)
        var voucherPermission = input.VoucherType switch
        {
            UnreconcileVoucherType.PaymentEntry => MyERPPermissions.PaymentEntries.Edit,
            UnreconcileVoucherType.JournalEntry => MyERPPermissions.JournalEntries.Post,
            _ => throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
        };
        await CheckPolicyAsync(voucherPermission);

        var voucherTypeName = input.VoucherType.ToString(); // "PaymentEntry" or "JournalEntry"

        var pleQuery = await _pleRepository.GetQueryableAsync();
        var linkedEntries = pleQuery
            .Where(p => p.CompanyId == input.CompanyId && p.VoucherType == voucherTypeName
                && p.VoucherId == input.VoucherId
                && p.AgainstVoucherId != p.VoucherId
                && !p.Delinked && !p.IsReversal)
            .ToList();

        if (linkedEntries.Count == 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);
        }

        var entity = new UnreconcilePayment(GuidGenerator.Create(), input.CompanyId, input.VoucherType, input.VoucherId, CurrentTenant.Id);

        foreach (var ple in linkedEntries)
        {
            entity.AddAllocation(ple.Id, ple.AgainstVoucherType, ple.AgainstVoucherId, ple.AmountInAccountCurrency);
        }

        await _repository.InsertAsync(entity);

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "UnreconcilePayment", entity.Id,
            "Created", entity.CompanyId,
            entity.VoucherType.ToString(), "Draft", "Draft",
            CurrentUser.Id,
            $"Unreconcile payment created for {entity.VoucherType} with {entity.Allocations.Count} allocations", CurrentTenant.Id));

        return MapToDto(entity);
    }

    [Authorize(MyERPPermissions.UnreconcilePayments.Submit)]
    public async Task<UnreconcilePaymentDto> SubmitAsync(Guid id)
    {
        var entity = (await _repository.WithDetailsAsync()).First(u => u.Id == id);
        var voucherTypeName = entity.VoucherType.ToString();

        // ERPNext PR #69546: validate every allocation against live ledger entries before mutating state
        var resolvedPles = new System.Collections.Generic.Dictionary<Guid, PaymentLedgerEntry>();
        foreach (var allocation in entity.Allocations)
        {
            var ple = await _pleRepository.GetAsync(allocation.PaymentLedgerEntryId);
            if (ple.CompanyId != entity.CompanyId
                || !string.Equals(ple.VoucherType, voucherTypeName, StringComparison.OrdinalIgnoreCase)
                || ple.VoucherId != entity.VoucherId
                || ple.AgainstVoucherId == ple.VoucherId
                || ple.Delinked)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Allocation {allocation.AgainstVoucherType} {allocation.AgainstVoucherId} is not actively allocated against {voucherTypeName} {entity.VoucherId}.");
            }
            resolvedPles[allocation.PaymentLedgerEntryId] = ple;
        }

        await ValidateUnreconcilePostingPeriodsAsync(entity.CompanyId, resolvedPles.Values.Select(p => p.PostingDate));

        entity.Submit();

        var peRepo = entity.VoucherType == UnreconcileVoucherType.PaymentEntry
            ? LazyServiceProvider?.LazyGetService<IRepository<PaymentEntry, Guid>>()
            : null;
        PaymentEntry? paymentEntry = null;
        if (peRepo != null)
        {
            var peDetails = await peRepo.WithDetailsAsync(p => p.References);
            paymentEntry = peDetails?.FirstOrDefault(p => p.Id == entity.VoucherId)
                ?? await peRepo.FindAsync(entity.VoucherId);
        }

        var soRepo = LazyServiceProvider?.LazyGetService<IRepository<Sales.Entities.SalesOrder, Guid>>();
        var poRepo = LazyServiceProvider?.LazyGetService<IRepository<Purchasing.Entities.PurchaseOrder, Guid>>();
        var siRepo = LazyServiceProvider?.LazyGetService<IRepository<Sales.Entities.SalesInvoice, Guid>>();
        var piRepo = LazyServiceProvider?.LazyGetService<IRepository<Purchasing.Entities.PurchaseInvoice, Guid>>();
        var scheduleRepo = LazyServiceProvider?.LazyGetService<IRepository<PaymentScheduleEntry, Guid>>();

        foreach (var allocation in entity.Allocations)
        {
            var ple = resolvedPles[allocation.PaymentLedgerEntryId];
            ple.Delinked = true;
            await _pleRepository.UpdateAsync(ple);
            allocation.Unlinked = true;

            // Restore self-referencing unallocated PLE so party balance stays invariant
            // and the unlinked voucher is available for re-reconciliation.
            if (!ple.IsReversal && Math.Abs(ple.AmountInAccountCurrency) > 0.005m)
            {
                var restoredSelfPle = new PaymentLedgerEntry(
                    CreateGuid(),
                    ple.CompanyId,
                    ple.PostingDate,
                    ple.AccountId,
                    ple.PartyType,
                    ple.PartyId,
                    ple.VoucherType,
                    ple.VoucherId,
                    ple.VoucherType,
                    ple.VoucherId,
                    ple.Amount,
                    ple.AmountInAccountCurrency,
                    ple.AccountCurrency,
                    ple.TenantId)
                {
                    CostCenterId = ple.CostCenterId,
                };
                await _pleRepository.InsertAsync(restoredSelfPle);
            }

            if (allocation.AgainstVoucherId != Guid.Empty)
            {
                var absAlloc = Math.Abs(allocation.Amount);
                var absBase = Math.Abs(ple.Amount);

                if (string.Equals(allocation.AgainstVoucherType, "SalesOrder", StringComparison.OrdinalIgnoreCase) && soRepo != null)
                {
                    var so = await soRepo.FindAsync(allocation.AgainstVoucherId);
                    if (so != null)
                    {
                        so.AdvancePaid = Math.Max(0, so.AdvancePaid - absAlloc);
                        await soRepo.UpdateAsync(so);
                    }
                }
                else if (string.Equals(allocation.AgainstVoucherType, "PurchaseOrder", StringComparison.OrdinalIgnoreCase) && poRepo != null)
                {
                    var po = await poRepo.FindAsync(allocation.AgainstVoucherId);
                    if (po != null)
                    {
                        po.AdvancePaid = Math.Max(0, po.AdvancePaid - absAlloc);
                        await poRepo.UpdateAsync(po);
                    }
                }
                else if (string.Equals(allocation.AgainstVoucherType, "SalesInvoice", StringComparison.OrdinalIgnoreCase) && siRepo != null)
                {
                    var si = await siRepo.FindAsync(allocation.AgainstVoucherId);
                    if (si != null)
                    {
                        var invoiceAmount = ConvertAmountToInvoiceCurrency(absAlloc, absBase, ple.AccountCurrency, si.CurrencyCode, si.ExchangeRate);
                        si.AmountPaid = Math.Max(0m, si.AmountPaid - invoiceAmount);
                        await siRepo.UpdateAsync(si);
                        await ReversePaymentScheduleAllocationAsync(scheduleRepo, "SalesInvoice", si.Id, invoiceAmount);
                    }
                }
                else if (string.Equals(allocation.AgainstVoucherType, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase) && piRepo != null)
                {
                    var pi = await piRepo.FindAsync(allocation.AgainstVoucherId);
                    if (pi != null)
                    {
                        var invoiceAmount = ConvertAmountToInvoiceCurrency(absAlloc, absBase, ple.AccountCurrency, pi.CurrencyCode, pi.ExchangeRate);
                        pi.AmountPaid = Math.Max(0m, pi.AmountPaid - invoiceAmount);
                        await piRepo.UpdateAsync(pi);
                        await ReversePaymentScheduleAllocationAsync(scheduleRepo, "PurchaseInvoice", pi.Id, invoiceAmount);
                    }
                }

                if (paymentEntry != null && !string.IsNullOrWhiteSpace(allocation.AgainstVoucherType))
                {
                    DomainServices.PaymentReconciliationEngine.RestoreAdvanceAllocationOnInvoiceUnlink(
                        paymentEntry, allocation.AgainstVoucherType, allocation.AgainstVoucherId);
                    if (string.Equals(paymentEntry.AgainstInvoiceType, allocation.AgainstVoucherType, StringComparison.OrdinalIgnoreCase)
                        && paymentEntry.AgainstInvoiceId == allocation.AgainstVoucherId)
                    {
                        paymentEntry.AgainstInvoiceId = null;
                        paymentEntry.AgainstInvoiceType = null;
                    }
                }
            }
        }

        if (paymentEntry != null && peRepo != null)
        {
            await peRepo.UpdateAsync(paymentEntry);
        }

        // Cancel any exchange gain/loss JE(s) posted for this voucher during the reconciliation(s)
        // being undone — including linked return vouchers (ERPNext PR #62251 / commit ef89cb497d).
        // Reverses only the FX JE(s), never the voucher's own main GL (which is untouched —
        // unreconcile undoes an allocation, not the payment itself).
        await _postingOrchestrator.ReverseExchangeGainLossJournalEntriesAsync(voucherTypeName, entity.VoucherId);

        foreach (var allocation in entity.Allocations)
        {
            if (allocation.AgainstVoucherId != Guid.Empty && !string.IsNullOrWhiteSpace(allocation.AgainstVoucherType))
            {
                await _postingOrchestrator.ReverseExchangeGainLossJournalEntriesAsync(allocation.AgainstVoucherType, allocation.AgainstVoucherId);
            }
        }

        await _repository.UpdateAsync(entity);

        var activityLogRepo = LazyServiceProvider?.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                CreateGuid(), "UnreconcilePayment", entity.Id,
                "Submitted", entity.CompanyId,
                entity.VoucherType.ToString(), "Draft", "Submitted",
                CurrentUser.Id,
                $"Unreconcile payment submitted for {entity.VoucherType}", CurrentTenant.Id));
        }

        return MapToDto(entity);
    }

    [Authorize(MyERPPermissions.UnreconcilePayments.Cancel)]
    public async Task<UnreconcilePaymentDto> CancelAsync(Guid id)
    {
        var entity = (await _repository.WithDetailsAsync()).First(u => u.Id == id);
        var pleDates = new System.Collections.Generic.List<DateTime>();
        foreach (var allocation in entity.Allocations)
        {
            var pleForGuard = await _pleRepository.FindAsync(allocation.PaymentLedgerEntryId);
            if (pleForGuard != null)
            {
                pleDates.Add(pleForGuard.PostingDate);
            }
        }
        await ValidateUnreconcilePostingPeriodsAsync(entity.CompanyId, pleDates);
        entity.Cancel();

        var soRepo = LazyServiceProvider?.LazyGetService<IRepository<Sales.Entities.SalesOrder, Guid>>();
        var poRepo = LazyServiceProvider?.LazyGetService<IRepository<Purchasing.Entities.PurchaseOrder, Guid>>();
        var siRepo = LazyServiceProvider?.LazyGetService<IRepository<Sales.Entities.SalesInvoice, Guid>>();
        var piRepo = LazyServiceProvider?.LazyGetService<IRepository<Purchasing.Entities.PurchaseInvoice, Guid>>();
        var scheduleRepo = LazyServiceProvider?.LazyGetService<IRepository<PaymentScheduleEntry, Guid>>();

        foreach (var allocation in entity.Allocations)
        {
            var ple = await _pleRepository.GetAsync(allocation.PaymentLedgerEntryId);
            if (!ple.Delinked)
            {
                allocation.Unlinked = false;
                continue;
            }
            ple.Delinked = false;
            await _pleRepository.UpdateAsync(ple);
            allocation.Unlinked = false;

            // Delink the matching restored self-PLE created during SubmitAsync (if still active)
            var pleQuery = await _pleRepository.GetQueryableAsync();
            var restoredSelfPle = pleQuery?
                .Where(p => p.VoucherType == ple.VoucherType
                    && p.VoucherId == ple.VoucherId
                    && p.AgainstVoucherType == ple.VoucherType
                    && p.AgainstVoucherId == ple.VoucherId
                    && p.AccountId == ple.AccountId
                    && p.AmountInAccountCurrency == ple.AmountInAccountCurrency
                    && !p.Delinked && !p.IsReversal)
                .OrderByDescending(p => p.CreationTime)
                .FirstOrDefault();
            if (restoredSelfPle != null)
            {
                restoredSelfPle.Delinked = true;
                await _pleRepository.UpdateAsync(restoredSelfPle);
            }

            // Restore Advance Paid / Invoice AmountPaid when unreconcile is cancelled
            if (allocation.AgainstVoucherId != Guid.Empty)
            {
                var absAlloc = Math.Abs(allocation.Amount);
                var absBase = Math.Abs(ple.Amount);

                if (string.Equals(allocation.AgainstVoucherType, "SalesOrder", StringComparison.OrdinalIgnoreCase) && soRepo != null)
                {
                    var so = await soRepo.FindAsync(allocation.AgainstVoucherId);
                    if (so != null)
                    {
                        so.AdvancePaid += absAlloc;
                        await soRepo.UpdateAsync(so);
                    }
                }
                else if (string.Equals(allocation.AgainstVoucherType, "PurchaseOrder", StringComparison.OrdinalIgnoreCase) && poRepo != null)
                {
                    var po = await poRepo.FindAsync(allocation.AgainstVoucherId);
                    if (po != null)
                    {
                        po.AdvancePaid += absAlloc;
                        await poRepo.UpdateAsync(po);
                    }
                }
                else if (string.Equals(allocation.AgainstVoucherType, "SalesInvoice", StringComparison.OrdinalIgnoreCase) && siRepo != null)
                {
                    var si = await siRepo.FindAsync(allocation.AgainstVoucherId);
                    if (si != null)
                    {
                        var invoiceAmount = ConvertAmountToInvoiceCurrency(absAlloc, absBase, ple.AccountCurrency, si.CurrencyCode, si.ExchangeRate);
                        si.AmountPaid += invoiceAmount;
                        await siRepo.UpdateAsync(si);
                        await AllocatePaymentScheduleAsync(scheduleRepo, "SalesInvoice", si.Id, invoiceAmount);
                    }
                }
                else if (string.Equals(allocation.AgainstVoucherType, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase) && piRepo != null)
                {
                    var pi = await piRepo.FindAsync(allocation.AgainstVoucherId);
                    if (pi != null)
                    {
                        var invoiceAmount = ConvertAmountToInvoiceCurrency(absAlloc, absBase, ple.AccountCurrency, pi.CurrencyCode, pi.ExchangeRate);
                        pi.AmountPaid += invoiceAmount;
                        await piRepo.UpdateAsync(pi);
                        await AllocatePaymentScheduleAsync(scheduleRepo, "PurchaseInvoice", pi.Id, invoiceAmount);
                    }
                }
            }
        }

        await _repository.UpdateAsync(entity);

        var activityLogRepo = LazyServiceProvider?.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                CreateGuid(), "UnreconcilePayment", entity.Id,
                "Cancelled", entity.CompanyId,
                entity.VoucherType.ToString(), "Submitted", "Cancelled",
                CurrentUser.Id,
                $"Unreconcile payment cancelled for {entity.VoucherType}", CurrentTenant.Id));
        }

        return MapToDto(entity);
    }

    private static decimal ConvertAmountToInvoiceCurrency(
        decimal amountInAccountCurrency,
        decimal baseAmount,
        string? pleAccountCurrency,
        string? invoiceCurrency,
        decimal invoiceExchangeRate)
    {
        if (!string.IsNullOrWhiteSpace(pleAccountCurrency)
            && !string.IsNullOrWhiteSpace(invoiceCurrency)
            && !string.Equals(pleAccountCurrency, invoiceCurrency, StringComparison.OrdinalIgnoreCase)
            && invoiceExchangeRate > 0m)
        {
            return Math.Round(baseAmount / invoiceExchangeRate, 2, MidpointRounding.AwayFromZero);
        }

        return amountInAccountCurrency;
    }

    private static async Task ReversePaymentScheduleAllocationAsync(
        IRepository<PaymentScheduleEntry, Guid>? scheduleRepo,
        string invoiceType,
        Guid invoiceId,
        decimal amount)
    {
        if (scheduleRepo == null || amount <= 0m) return;

        var scheduleQuery = await scheduleRepo.GetQueryableAsync();
        if (scheduleQuery == null) return;

        var entries = scheduleQuery
            .Where(s => s.ParentType == invoiceType && s.ParentId == invoiceId)
            .OrderByDescending(s => s.DueDate)
            .ToList();

        var remaining = amount;
        foreach (var entry in entries)
        {
            if (remaining <= 0m) break;
            var reversible = Math.Min(remaining, entry.PaidAmount);
            if (reversible <= 0m) continue;
            entry.PaidAmount -= reversible;
            remaining -= reversible;
            await scheduleRepo.UpdateAsync(entry);
        }
    }

    private static async Task AllocatePaymentScheduleAsync(
        IRepository<PaymentScheduleEntry, Guid>? scheduleRepo,
        string invoiceType,
        Guid invoiceId,
        decimal amount)
    {
        if (scheduleRepo == null || amount <= 0m) return;

        var scheduleQuery = await scheduleRepo.GetQueryableAsync();
        if (scheduleQuery == null) return;

        var entries = scheduleQuery
            .Where(s => s.ParentType == invoiceType && s.ParentId == invoiceId)
            .OrderBy(s => s.DueDate)
            .ToList();

        var remaining = amount;
        foreach (var entry in entries)
        {
            if (remaining <= 0m) break;
            var unpaid = Math.Max(0m, entry.PaymentAmount - entry.PaidAmount);
            var allocatable = Math.Min(remaining, unpaid);
            if (allocatable <= 0m) continue;
            entry.PaidAmount += allocatable;
            remaining -= allocatable;
            await scheduleRepo.UpdateAsync(entry);
        }
    }

    private static UnreconcilePaymentDto MapToDto(UnreconcilePayment entity) => new()
    {
        Id = entity.Id,
        CompanyId = entity.CompanyId,
        VoucherType = entity.VoucherType,
        VoucherId = entity.VoucherId,
        Status = (int)entity.Status,
        CreationTime = entity.CreationTime,
        LastModificationTime = entity.LastModificationTime,
        Allocations = entity.Allocations.Select(a => new UnreconcilePaymentAllocationDto
        {
            Id = a.Id,
            PaymentLedgerEntryId = a.PaymentLedgerEntryId,
            AgainstVoucherType = a.AgainstVoucherType,
            AgainstVoucherId = a.AgainstVoucherId,
            Amount = a.Amount,
            Unlinked = a.Unlinked,
        }).ToList(),
    };
}
