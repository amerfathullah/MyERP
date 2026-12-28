using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Permissions;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Accounting;

[Authorize(MyERPPermissions.BankGuarantees.Default)]
public class BankGuaranteeAppService : MyERPAppService, IBankGuaranteeAppService
{
    private readonly IRepository<BankGuarantee, Guid> _repository;

    public BankGuaranteeAppService(IRepository<BankGuarantee, Guid> repository)
    {
        _repository = repository;
    }

    public async Task<BankGuaranteeDto> GetAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        return MapToDto(entity);
    }

    public async Task<PagedResultDto<BankGuaranteeDto>> GetListAsync(GetBankGuaranteeListInput input)
    {
        var query = await _repository.GetQueryableAsync();

        if (input.CompanyId.HasValue)
            query = query.Where(x => x.CompanyId == input.CompanyId.Value);

        if (input.BgType.HasValue)
            query = query.Where(x => x.BgType == input.BgType.Value);

        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<DocumentStatus>(input.Status, true, out var status))
            query = query.Where(x => x.Status == status);

        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var filter = input.Filter.Trim().ToLower();
            query = query.Where(x =>
                (x.BankGuaranteeNumber != null && x.BankGuaranteeNumber.ToLower().Contains(filter))
                || (x.NameOfBeneficiary != null && x.NameOfBeneficiary.ToLower().Contains(filter))
                || (x.CustomerName != null && x.CustomerName.ToLower().Contains(filter))
                || (x.SupplierName != null && x.SupplierName.ToLower().Contains(filter))
                || (x.Bank != null && x.Bank.ToLower().Contains(filter))
                || (x.ReferenceDocName != null && x.ReferenceDocName.ToLower().Contains(filter))
                || (x.ProjectName != null && x.ProjectName.ToLower().Contains(filter)));
        }

        if (input.FromDate.HasValue)
            query = query.Where(x => x.StartDate >= input.FromDate.Value);

        if (input.ToDate.HasValue)
            query = query.Where(x => x.StartDate <= input.ToDate.Value);

        var totalCount = await AsyncExecuter.CountAsync(query);
        var entities = await AsyncExecuter.ToListAsync(
            query.OrderByDescending(x => x.CreationTime)
                 .Skip(input.SkipCount)
                 .Take(input.MaxResultCount)
        );

        return new PagedResultDto<BankGuaranteeDto>(
            totalCount,
            entities.Select(MapToDto).ToList()
        );
    }

    [Authorize(MyERPPermissions.BankGuarantees.Create)]
    public async Task<BankGuaranteeDto> CreateAsync(CreateUpdateBankGuaranteeDto input)
    {
        var entity = new BankGuarantee(
            GuidGenerator.Create(),
            input.CompanyId,
            input.BgType,
            input.Amount,
            input.StartDate,
            input.ValidityDays,
            input.CustomerId,
            input.SupplierId,
            CurrentTenant.Id)
        {
            ReferenceDocType = string.IsNullOrWhiteSpace(input.ReferenceDocType) ? null : input.ReferenceDocType.Trim(),
            ReferenceDocId = input.ReferenceDocId,
            ReferenceDocName = input.ReferenceDocName,
            CustomerName = input.CustomerName,
            SupplierName = input.SupplierName,
            ProjectId = input.ProjectId,
            ProjectName = input.ProjectName,
            Bank = input.Bank,
            BankAccountId = input.BankAccountId,
            BankAccountNumber = input.BankAccountNumber,
            Account = input.Account,
            Iban = input.Iban,
            BranchCode = input.BranchCode,
            SwiftNumber = input.SwiftNumber,
            BankGuaranteeNumber = input.BankGuaranteeNumber,
            NameOfBeneficiary = input.NameOfBeneficiary,
            MarginMoney = input.MarginMoney,
            Charges = input.Charges,
            FixedDepositNumber = input.FixedDepositNumber,
            ClausesAndConditions = input.ClausesAndConditions
        };

        entity.ValidateAmounts();
        entity.ValidateReferenceDocType();
        await ValidateProjectCompanyAsync(entity.CompanyId, entity.ProjectId);
        await EnrichLinkedDetailsAsync(entity);

        entity.RecalculateEndDate();
        await _repository.InsertAsync(entity);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new DocumentActivityLog(
                GuidGenerator.Create(), "BankGuarantee", entity.Id,
                "Created", entity.CompanyId,
                entity.BankGuaranteeNumber ?? entity.Id.ToString()[..8], "Draft", "Draft",
                CurrentUser.Id,
                $"Bank guarantee '{entity.BankGuaranteeNumber}' created with amount {entity.Amount:C}", CurrentTenant.Id));
        }

        return MapToDto(entity);
    }

    [Authorize(MyERPPermissions.BankGuarantees.Edit)]
    public async Task<BankGuaranteeDto> UpdateAsync(Guid id, CreateUpdateBankGuaranteeDto input)
    {
        if (input.Amount <= 0)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "Amount");
        }

        var entity = await _repository.GetAsync(id);
        if (entity.Status != DocumentStatus.Draft)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Only Draft Bank Guarantees can be updated.");
        }
        entity.BgType = input.BgType;
        entity.ReferenceDocType = string.IsNullOrWhiteSpace(input.ReferenceDocType) ? null : input.ReferenceDocType.Trim();
        entity.ReferenceDocId = input.ReferenceDocId;
        entity.ReferenceDocName = input.ReferenceDocName;
        entity.CustomerId = input.CustomerId;
        entity.CustomerName = input.CustomerName;
        entity.SupplierId = input.SupplierId;
        entity.SupplierName = input.SupplierName;
        entity.ProjectId = input.ProjectId;
        entity.ProjectName = input.ProjectName;
        entity.Amount = input.Amount;
        entity.StartDate = input.StartDate;
        entity.ValidityDays = input.ValidityDays;
        entity.Bank = input.Bank;
        entity.BankAccountId = input.BankAccountId;
        entity.BankAccountNumber = input.BankAccountNumber;
        entity.Account = input.Account;
        entity.Iban = input.Iban;
        entity.BranchCode = input.BranchCode;
        entity.SwiftNumber = input.SwiftNumber;
        entity.BankGuaranteeNumber = input.BankGuaranteeNumber;
        entity.NameOfBeneficiary = input.NameOfBeneficiary;
        entity.MarginMoney = input.MarginMoney;
        entity.Charges = input.Charges;
        entity.FixedDepositNumber = input.FixedDepositNumber;
        entity.ClausesAndConditions = input.ClausesAndConditions;

        entity.RecalculateEndDate();
        entity.ValidateAmounts();
        entity.ValidateParty();
        entity.ValidateReferenceDocType();
        await ValidateProjectCompanyAsync(entity.CompanyId, entity.ProjectId);
        await EnrichLinkedDetailsAsync(entity);

        await _repository.UpdateAsync(entity);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new DocumentActivityLog(
                GuidGenerator.Create(), "BankGuarantee", entity.Id,
                "Updated", entity.CompanyId,
                entity.BankGuaranteeNumber ?? entity.Id.ToString()[..8], "Draft", "Draft",
                CurrentUser.Id,
                $"Bank guarantee '{entity.BankGuaranteeNumber}' updated", CurrentTenant.Id));
        }

        return MapToDto(entity);
    }

    [Authorize(MyERPPermissions.BankGuarantees.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        if (entity.Status != DocumentStatus.Draft)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Submitted or cancelled Bank Guarantees cannot be deleted; cancel instead.");
        }

        await _repository.DeleteAsync(entity);
    }

    [Authorize(MyERPPermissions.BankGuarantees.Submit)]
    public async Task<BankGuaranteeDto> SubmitAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        entity.Submit();
        await _repository.UpdateAsync(entity);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new DocumentActivityLog(
                GuidGenerator.Create(), "BankGuarantee", entity.Id,
                "Submitted", entity.CompanyId,
                entity.BankGuaranteeNumber ?? entity.Id.ToString()[..8], "Draft", "Submitted",
                CurrentUser.Id,
                $"Bank guarantee '{entity.BankGuaranteeNumber}' submitted", CurrentTenant.Id));
        }

        return MapToDto(entity);
    }

    [Authorize(MyERPPermissions.BankGuarantees.Cancel)]
    public async Task<BankGuaranteeDto> CancelAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        entity.Cancel();
        await _repository.UpdateAsync(entity);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new DocumentActivityLog(
                GuidGenerator.Create(), "BankGuarantee", entity.Id,
                "Cancelled", entity.CompanyId,
                entity.BankGuaranteeNumber ?? entity.Id.ToString()[..8], "Submitted", "Cancelled",
                CurrentUser.Id,
                $"Bank guarantee '{entity.BankGuaranteeNumber}' cancelled", CurrentTenant.Id));
        }

        return MapToDto(entity);
    }

    public async Task<BankGuaranteeVoucherDetailsDto> GetVoucherDetailsAsync(BankGuaranteeType bgType, Guid referenceDocId)
    {
        if (bgType == BankGuaranteeType.Receiving)
        {
            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrder, Guid>>();
            var so = await soRepo.GetAsync(referenceDocId);

            string? customerName = null;
            var customerRepo = LazyServiceProvider.LazyGetService<IRepository<Customer, Guid>>();
            if (customerRepo != null)
            {
                customerName = (await customerRepo.FindAsync(so.CustomerId))?.Name;
            }

            string? projectName = null;
            if (so.ProjectId.HasValue)
            {
                var projectRepo = LazyServiceProvider.LazyGetService<IRepository<MyERP.Projects.Entities.Project, Guid>>();
                if (projectRepo != null)
                {
                    projectName = (await projectRepo.FindAsync(so.ProjectId.Value))?.ProjectName;
                }
            }

            string? companyName = null;
            var companyRepo = LazyServiceProvider.LazyGetService<IRepository<Company, Guid>>();
            if (companyRepo != null)
            {
                companyName = (await companyRepo.FindAsync(so.CompanyId))?.Name;
            }

            return new BankGuaranteeVoucherDetailsDto
            {
                CompanyId = so.CompanyId,
                ReferenceDocType = "SalesOrder",
                ReferenceDocId = so.Id,
                ReferenceDocName = so.OrderNumber,
                Amount = so.GrandTotal,
                CustomerId = so.CustomerId,
                CustomerName = customerName,
                ProjectId = so.ProjectId,
                ProjectName = projectName,
                SuggestedBeneficiaryName = companyName,
            };
        }
        else
        {
            var poRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseOrder, Guid>>();
            var po = await poRepo.GetAsync(referenceDocId);

            string? supplierName = null;
            var supplierRepo = LazyServiceProvider.LazyGetService<IRepository<Supplier, Guid>>();
            if (supplierRepo != null)
            {
                supplierName = (await supplierRepo.FindAsync(po.SupplierId))?.Name;
            }

            return new BankGuaranteeVoucherDetailsDto
            {
                CompanyId = po.CompanyId,
                ReferenceDocType = "PurchaseOrder",
                ReferenceDocId = po.Id,
                ReferenceDocName = po.OrderNumber,
                Amount = po.GrandTotal,
                SupplierId = po.SupplierId,
                SupplierName = supplierName,
                SuggestedBeneficiaryName = supplierName,
            };
        }
    }

    private BankGuaranteeDto MapToDto(BankGuarantee entity)
    {
        return LazyServiceProvider != null
            ? ObjectMapper.Map<BankGuarantee, BankGuaranteeDto>(entity)
            : new BankGuaranteeMapper().Map(entity);
    }

    private async Task ValidateProjectCompanyAsync(Guid companyId, Guid? projectId)
    {
        if (!projectId.HasValue || projectId.Value == Guid.Empty || LazyServiceProvider == null)
            return;

        var projectRepo = LazyServiceProvider.LazyGetService<IRepository<MyERP.Projects.Entities.Project, Guid>>();
        if (projectRepo == null)
            return;

        var project = await projectRepo.FindAsync(projectId.Value)
            ?? (await projectRepo.GetQueryableAsync())?.FirstOrDefault(p => p.Id == projectId.Value);
        if (project == null)
            return;

        if (companyId != Guid.Empty && project.CompanyId != Guid.Empty && project.CompanyId != companyId)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("projectCompany", project.CompanyId)
                .WithData("bankGuaranteeCompany", companyId);
        }
    }

    private async Task EnrichLinkedDetailsAsync(BankGuarantee entity)
    {
        if (LazyServiceProvider == null)
            return;

        if (entity.CustomerId.HasValue && string.IsNullOrWhiteSpace(entity.CustomerName))
        {
            var customerRepo = LazyServiceProvider.LazyGetService<IRepository<Customer, Guid>>();
            var customer = customerRepo != null ? await customerRepo.FindAsync(entity.CustomerId.Value) : null;
            if (customer != null)
                entity.CustomerName = customer.Name;
        }

        if (entity.SupplierId.HasValue && string.IsNullOrWhiteSpace(entity.SupplierName))
        {
            var supplierRepo = LazyServiceProvider.LazyGetService<IRepository<Supplier, Guid>>();
            var supplier = supplierRepo != null ? await supplierRepo.FindAsync(entity.SupplierId.Value) : null;
            if (supplier != null)
                entity.SupplierName = supplier.Name;
        }

        if (entity.ProjectId.HasValue && string.IsNullOrWhiteSpace(entity.ProjectName))
        {
            var projectRepo = LazyServiceProvider.LazyGetService<IRepository<MyERP.Projects.Entities.Project, Guid>>();
            var project = projectRepo != null ? await projectRepo.FindAsync(entity.ProjectId.Value) : null;
            if (project != null)
                entity.ProjectName = project.ProjectName;
        }

        if (entity.ReferenceDocId.HasValue && !string.IsNullOrWhiteSpace(entity.ReferenceDocType))
        {
            if (string.Equals(entity.ReferenceDocType, "SalesOrder", StringComparison.OrdinalIgnoreCase))
            {
                var soRepo = LazyServiceProvider.LazyGetService<IRepository<SalesOrder, Guid>>();
                var so = soRepo != null ? await soRepo.FindAsync(entity.ReferenceDocId.Value) : null;
                if (so != null)
                {
                    if (entity.CompanyId != Guid.Empty && so.CompanyId != Guid.Empty && so.CompanyId != entity.CompanyId)
                        throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                            .WithData("referenceCompany", so.CompanyId)
                            .WithData("bankGuaranteeCompany", entity.CompanyId);
                    if (string.IsNullOrWhiteSpace(entity.ReferenceDocName))
                        entity.ReferenceDocName = so.OrderNumber;
                }
            }
            else if (string.Equals(entity.ReferenceDocType, "PurchaseOrder", StringComparison.OrdinalIgnoreCase))
            {
                var poRepo = LazyServiceProvider.LazyGetService<IRepository<PurchaseOrder, Guid>>();
                var po = poRepo != null ? await poRepo.FindAsync(entity.ReferenceDocId.Value) : null;
                if (po != null)
                {
                    if (entity.CompanyId != Guid.Empty && po.CompanyId != Guid.Empty && po.CompanyId != entity.CompanyId)
                        throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                            .WithData("referenceCompany", po.CompanyId)
                            .WithData("bankGuaranteeCompany", entity.CompanyId);
                    if (string.IsNullOrWhiteSpace(entity.ReferenceDocName))
                        entity.ReferenceDocName = po.OrderNumber;
                }
            }
        }

        if (entity.BankAccountId.HasValue)
        {
            var bankAccountRepo = LazyServiceProvider.LazyGetService<IRepository<BankAccount, Guid>>();
            var bankAccount = bankAccountRepo != null ? await bankAccountRepo.FindAsync(entity.BankAccountId.Value) : null;
            if (bankAccount != null)
            {
                if (bankAccount.IsCompanyAccount && entity.CompanyId != Guid.Empty && bankAccount.CompanyId != entity.CompanyId)
                    throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("bankAccountCompany", bankAccount.CompanyId)
                        .WithData("bankGuaranteeCompany", entity.CompanyId);

                if (string.IsNullOrWhiteSpace(entity.Bank)) entity.Bank = bankAccount.BankName;
                if (string.IsNullOrWhiteSpace(entity.BankAccountNumber)) entity.BankAccountNumber = bankAccount.BankAccountNo;
                if (string.IsNullOrWhiteSpace(entity.Iban)) entity.Iban = bankAccount.Iban;
                if (string.IsNullOrWhiteSpace(entity.BranchCode)) entity.BranchCode = bankAccount.BranchCode;
                if (string.IsNullOrWhiteSpace(entity.SwiftNumber)) entity.SwiftNumber = bankAccount.SwiftCode;
            }
        }
    }
}
