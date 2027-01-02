using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core.Entities;
using MyERP.EInvoice.Entities;
using MyERP.EInvoice.Services;
using MyERP.Permissions;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.SettingManagement;
using Volo.Abp.Settings;

using MyERP;

namespace MyERP.EInvoice;

[Authorize(MyERPPermissions.EInvoice.Default)]
public class EInvoiceAppService : ApplicationService, IEInvoiceAppService
{
    private readonly EInvoiceService _eInvoiceService;
    private readonly InvoiceDocumentBuilder _documentBuilder;
    private readonly InvoiceDocumentSigner _documentSigner;
    private readonly EInvoiceValidationService _validationService;
    private readonly EInvoiceConsolidationService _consolidationService;
    private readonly IRepository<EInvoiceSubmission, Guid> _submissionRepository;
    private readonly IRepository<EInvoiceConsolidation, Guid> _consolidationRepository;
    private readonly IRepository<LhdnSuccessLog, Guid> _successLogRepository;
    private readonly IRepository<SalesInvoice, Guid> _salesInvoiceRepository;
    private readonly IRepository<PurchaseInvoice, Guid> _purchaseInvoiceRepository;
    private readonly IRepository<Customer, Guid> _customerRepository;
    private readonly IRepository<Supplier, Guid> _supplierRepository;
    private readonly IRepository<Company, Guid> _companyRepository;
    private readonly IRepository<Inventory.Entities.Item, Guid>? _itemRepository;
    private readonly TaxpayerValidationService _taxpayerValidationService;
    private readonly ISettingProvider _settingProvider;

    public EInvoiceAppService(
        EInvoiceService eInvoiceService,
        InvoiceDocumentBuilder documentBuilder,
        InvoiceDocumentSigner documentSigner,
        EInvoiceValidationService validationService,
        EInvoiceConsolidationService consolidationService,
        TaxpayerValidationService taxpayerValidationService,
        IRepository<EInvoiceSubmission, Guid> submissionRepository,
        IRepository<EInvoiceConsolidation, Guid> consolidationRepository,
        IRepository<LhdnSuccessLog, Guid> successLogRepository,
        IRepository<SalesInvoice, Guid> salesInvoiceRepository,
        IRepository<PurchaseInvoice, Guid> purchaseInvoiceRepository,
        IRepository<Customer, Guid> customerRepository,
        IRepository<Supplier, Guid> supplierRepository,
        IRepository<Company, Guid> companyRepository,
        ISettingProvider settingProvider,
        IRepository<Inventory.Entities.Item, Guid>? itemRepository = null)
    {
        _eInvoiceService = eInvoiceService;
        _documentBuilder = documentBuilder;
        _documentSigner = documentSigner;
        _validationService = validationService;
        _consolidationService = consolidationService;
        _taxpayerValidationService = taxpayerValidationService;
        _submissionRepository = submissionRepository;
        _consolidationRepository = consolidationRepository;
        _successLogRepository = successLogRepository;
        _salesInvoiceRepository = salesInvoiceRepository;
        _purchaseInvoiceRepository = purchaseInvoiceRepository;
        _customerRepository = customerRepository;
        _supplierRepository = supplierRepository;
        _companyRepository = companyRepository;
        _settingProvider = settingProvider;
        _itemRepository = itemRepository;
    }

    [Authorize(MyERPPermissions.EInvoice.Submit)]
    public async Task<EInvoiceSubmissionDto> SubmitAsync(SubmitEInvoiceDto input)
    {
        var company = await _companyRepository.GetAsync(input.CompanyId);
        if (!EInvoiceValidationService.ShouldProceedWithLhdnSubmission(
            company.EnableLhdnInvoice,
            submitToLhdnChecked: true,
            isExplicitManualSubmission: input.IsExplicitManualSubmission))
        {
            // Per MyInvois commit d9adf36: Gracefully bypass LHDN submission if disabled in automatic hooks.
            return new EInvoiceSubmissionDto { Status = "NotSubmitted" };
        }

        // Step 1: Pre-submission validation
        if (input.SourceDocumentType == "SalesInvoice")
        {
            var invoice = await _salesInvoiceRepository.GetAsync(input.SourceDocumentId, includeDetails: true);
            if (input.CompanyId != Guid.Empty && invoice.CompanyId != Guid.Empty && invoice.CompanyId != input.CompanyId)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("invoiceCompany", invoice.CompanyId)
                    .WithData("requestedCompany", input.CompanyId);
            }
            if (!EInvoiceValidationService.ShouldProceedWithLhdnSubmission(
                company.EnableLhdnInvoice,
                invoice.IsSubmitToLhdn,
                isExplicitManualSubmission: input.IsExplicitManualSubmission))
            {
                // Per MyInvois commit d9adf36: Skip submission if IsSubmitToLhdn is unchecked in automatic hooks.
                return new EInvoiceSubmissionDto { Status = "NotSubmitted" };
            }
            // The consolidated document has its own buyer block, period and classification code.
            if (invoice.IsEInvoiceOnly && invoice.IsConsolidated)
                return await SubmitConsolidatedAsync(input);

            await _validationService.EnsureValidForSubmissionAsync(invoice, input.CompanyId);
        }
        else if (input.SourceDocumentType == "PurchaseInvoice")
        {
            var invoice = await _purchaseInvoiceRepository.GetAsync(input.SourceDocumentId, includeDetails: true);
            if (input.CompanyId != Guid.Empty && invoice.CompanyId != Guid.Empty && invoice.CompanyId != input.CompanyId)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("invoiceCompany", invoice.CompanyId)
                    .WithData("requestedCompany", input.CompanyId);
            }
            if (!EInvoiceValidationService.ShouldProceedWithLhdnSubmission(
                company.EnableLhdnInvoice,
                invoice.IsSubmitToLhdn,
                isExplicitManualSubmission: input.IsExplicitManualSubmission))
            {
                // Per MyInvois commit d9adf36: Skip submission if IsSubmitToLhdn is unchecked in automatic hooks.
                return new EInvoiceSubmissionDto { Status = "NotSubmitted" };
            }
            await _validationService.EnsureValidPurchaseInvoiceForSubmissionAsync(invoice, input.CompanyId);
        }

        // Step 2: Check certificate configuration & optional EInvoice.DocumentVersion setting
        // ("1.1" signed vs "1.0" unsigned per myinvois createxml.py: get_invoice_type_code)
        var pfxBase64 = await _settingProvider.GetOrNullAsync("EInvoice.CertificatePfxBase64");
        var pfxPassword = await _settingProvider.GetOrNullAsync("EInvoice.CertificatePassword");
        var configuredVersion = await _settingProvider.GetOrNullAsync("EInvoice.DocumentVersion");
        var hasCertificate = !string.IsNullOrEmpty(pfxBase64);
        var effectiveVersion = string.IsNullOrWhiteSpace(configuredVersion)
            ? (hasCertificate ? "1.1" : "1.0")
            : InvoiceDocumentBuilder.ResolveDocumentVersion(hasCertificate, configuredVersion);

        var documentData = await BuildDocumentDataAsync(input.CompanyId, input.SourceDocumentType, input.SourceDocumentId);
        documentData.DocumentVersion = effectiveVersion;
        var xmlDocument = _documentBuilder.Build(documentData);

        // Step 3: Digital signature (XAdES) only when version 1.1 and certificate is configured
        if (hasCertificate && effectiveVersion == "1.1")
        {
            var pfxBytes = Convert.FromBase64String(pfxBase64!);
            xmlDocument = _documentSigner.Sign(xmlDocument, pfxBytes, pfxPassword ?? string.Empty);
        }

        // Step 4: Get credentials from settings (auto-fetch via ClientId/ClientSecret if token missing per myinvois taxpayerlogin.py)
        var environment = TaxpayerValidationService.ParseEnvironment(await _settingProvider.GetOrNullAsync("EInvoice.Environment"));
        var accessToken = await ResolveAccessTokenAsync(environment);

        // Step 5: Submit to LHDN
        var tenantId = LazyServiceProvider?.LazyGetService<Volo.Abp.MultiTenancy.ICurrentTenant>()?.Id;
        var submission = await _eInvoiceService.SubmitAsync(
            input.CompanyId,
            input.SourceDocumentType,
            input.SourceDocumentId,
            xmlDocument,
            accessToken,
            environment,
            tenantId,
            refreshTokenAsync: () => ForceRefreshAccessTokenAsync(environment),
            sourceDocumentNumber: documentData.InvoiceNumber,
            documentTypeCode: documentData.DocumentTypeCode,
            grandTotal: documentData.GrandTotal,
            currencyCode: documentData.CurrencyCode);

        // Update source document e-Invoice status
        await UpdateSourceDocumentStatusAsync(input.SourceDocumentType, input.SourceDocumentId, submission);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "EInvoiceSubmission", submission.Id,
                "Submitted", submission.CompanyId,
                submission.DocumentUuid ?? submission.Id.ToString(), "Draft", submission.Status, CurrentUser.Id,
                $"LHDN e-Invoice submitted. UUID: {submission.DocumentUuid}", CurrentTenant.Id));
        }

        var mapper = LazyServiceProvider?.LazyGetService<Volo.Abp.ObjectMapping.IObjectMapper>();
        return mapper?.Map<EInvoiceSubmission, EInvoiceSubmissionDto>(submission)
            ?? new EInvoiceSubmissionDto
            {
                Id = submission.Id,
                CompanyId = submission.CompanyId,
                SourceDocumentType = submission.SourceDocumentType,
                SourceDocumentId = submission.SourceDocumentId,
                DocumentTypeCode = submission.DocumentTypeCode,
                Status = submission.Status,
                Reason = submission.Reason,
                SubmissionUid = submission.SubmissionUid,
                DocumentUuid = submission.DocumentUuid,
                LongId = submission.LongId,
                QrCodeUrl = submission.QrCodeUrl,
                SubmittedAt = submission.SubmittedAt,
                ValidatedAt = submission.ValidatedAt,
                CancelledAt = submission.CancelledAt,
            };
    }

    private async Task<EInvoiceDocumentData> BuildDocumentDataAsync(Guid companyId, string sourceDocType, Guid sourceDocId)
    {
        var company = await _companyRepository.GetAsync(companyId);

        var supplier = new EInvoicePartyData
        {
            Name = company.Name,
            Tin = company.TaxId ?? "",
            IdType = "BRN",
            IdValue = company.RegistrationNumber ?? "",
            SstRegistration = company.SstRegistrationNumber,
            Address = company.Address,
            City = company.City,
            State = company.State,
            PostalCode = company.PostalCode,
            CountryCode = company.Country ?? "MYS",
            Phone = company.Phone,
            Email = company.Email,
            MsicCode = company.MsicCode,
        };

        return sourceDocType switch
        {
            "SalesInvoice" => await BuildFromSalesInvoiceAsync(sourceDocId, supplier),
            "PurchaseInvoice" => await BuildFromPurchaseInvoiceAsync(sourceDocId, supplier, company),
            _ => throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.UnsupportedEntityType)
                .WithData("entityType", sourceDocType),
        };
    }

    private async Task<Dictionary<Guid, (string? ClassificationCode, Guid? TaxCategoryId)>> ResolveItemEInvoiceMetaMapAsync(IEnumerable<Guid> itemIds)
    {
        var ids = itemIds.Where(id => id != Guid.Empty).Distinct().ToList();
        var itemRepo = _itemRepository ?? LazyServiceProvider?.LazyGetService<IRepository<Inventory.Entities.Item, Guid>>();
        if (ids.Count == 0 || itemRepo == null)
            return new Dictionary<Guid, (string?, Guid?)>();

        var items = await itemRepo.GetListAsync(i => ids.Contains(i.Id));
        return items == null
            ? new Dictionary<Guid, (string?, Guid?)>()
            : items.ToDictionary(i => i.Id, i => (i.LhdnClassificationCode, i.TaxCategoryId));
    }

    private async Task<Dictionary<Guid, Tax.Entities.TaxCategory>> ResolveTaxCategoryMapAsync(IEnumerable<Guid?> taxCategoryIds)
    {
        var ids = taxCategoryIds.Where(id => id.HasValue && id.Value != Guid.Empty).Select(id => id!.Value).Distinct().ToList();
        var taxCatRepo = LazyServiceProvider?.LazyGetService<IRepository<Tax.Entities.TaxCategory, Guid>>();
        if (ids.Count == 0 || taxCatRepo == null)
            return new Dictionary<Guid, Tax.Entities.TaxCategory>();

        var categories = await taxCatRepo.GetListAsync(c => ids.Contains(c.Id));
        return categories == null
            ? new Dictionary<Guid, Tax.Entities.TaxCategory>()
            : categories.ToDictionary(c => c.Id);
    }

    private static (string CategoryCode, decimal Rate, string? ExemptionReason) ResolveLineTaxDetails(
        Guid? taxCategoryId,
        decimal lineTotal,
        decimal taxAmount,
        Dictionary<Guid, Tax.Entities.TaxCategory> taxCategoryMap)
    {
        Tax.Entities.TaxCategory? category = null;
        if (taxCategoryId.HasValue)
            taxCategoryMap.TryGetValue(taxCategoryId.Value, out category);

        var categoryCode = InvoiceDocumentBuilder.MapTaxTypeToLhdnCategoryCode(category?.TaxType, taxAmount);
        var rate = lineTotal != 0 && taxAmount != 0
            ? Math.Round(Math.Abs(taxAmount) / Math.Abs(lineTotal) * 100m, 2)
            : 0m;
        var exemptionReason = string.Equals(categoryCode, "E", StringComparison.OrdinalIgnoreCase)
            ? (!string.IsNullOrWhiteSpace(category?.Description) ? category!.Description : category?.Name ?? "NA")
            : null;
        return (categoryCode, rate, exemptionReason);
    }

    private async Task<EInvoiceDocumentData> BuildFromSalesInvoiceAsync(Guid invoiceId, EInvoicePartyData supplier)
    {
        var invoice = await _salesInvoiceRepository.GetAsync(invoiceId, includeDetails: true);
        var customer = await _customerRepository.GetAsync(invoice.CustomerId);
        var itemMetaMap = await ResolveItemEInvoiceMetaMapAsync(invoice.Items.Select(i => i.ItemId));
        var taxCategoryMap = await ResolveTaxCategoryMapAsync(
            invoice.Items.Select(i => i.TaxCategoryId ?? itemMetaMap.GetValueOrDefault(i.ItemId).TaxCategoryId));

        var docTypeCode = invoice.EInvoiceDocType.HasValue
            ? ((int)invoice.EInvoiceDocType.Value).ToString("D2")
            : (invoice.IsDebitNote ? "03"
                : (invoice.IsReturn && invoice.IsReturnRefund) ? "04"
                : invoice.IsReturn ? "02" : "01");

        // Per LHDN schema, a Credit/Debit Note's BillingReference carries the original invoice number (cbc:ID)
        // and original LHDN-assigned UUID (cbc:UUID).
        string? billingReferenceNumber = null;
        string? billingReferenceUuid = null;
        if (invoice.ReturnAgainstId.HasValue)
        {
            var originalInvoice = await _salesInvoiceRepository.FindAsync(invoice.ReturnAgainstId.Value);
            billingReferenceNumber = originalInvoice?.InvoiceNumber;
            billingReferenceUuid = originalInvoice?.LhdnUuid;
        }
        billingReferenceNumber ??= invoice.OriginalInvoiceNumber;
        billingReferenceUuid ??= invoice.OriginalInvoiceUuid;

        var (buyerTin, buyerStateCode, buyerCountryCode) = InvoiceDocumentBuilder.ResolveBuyerTinAndStateForCountry(
            !string.IsNullOrWhiteSpace(invoice.BuyerTin) ? invoice.BuyerTin : customer.Tin,
            customer.State,
            customer.Country);
        var isForeignCustomer = buyerCountryCode != "MYS";

        var salesLines = invoice.Items.Select(item =>
        {
            var itemMeta = itemMetaMap.GetValueOrDefault(item.ItemId);
            var effectiveTaxCategoryId = item.TaxCategoryId ?? itemMeta.TaxCategoryId;
            var (taxCode, taxRate, exemptionReason) = ResolveLineTaxDetails(
                effectiveTaxCategoryId, item.LineTotal, item.TaxAmount, taxCategoryMap);
            return new EInvoiceLineData
            {
                Description = item.Description,
                Uom = item.Uom ?? "C62",
                Quantity = item.Quantity,
                UnitPrice = item.UnitPrice,
                TaxAmount = item.TaxAmount,
                TaxCategoryCode = taxCode,
                TaxRate = taxRate,
                TaxExemptionReason = exemptionReason,
                ClassificationCode = InvoiceDocumentBuilder.NormalizeClassificationCode(
                    LhdnClassificationCodes.Normalize(item.ClassificationCode)
                        ?? LhdnClassificationCodes.Normalize(itemMeta.ClassificationCode)
                        ?? item.ClassificationCode,
                    invoice.IsConsolidated),
            };
        }).ToList();

        // An e-Invoice-only document is marked settled to keep it out of receivables; nobody prepaid it.
        var prepaidTotal = invoice.IsEInvoiceOnly
            ? 0m
            : Math.Max(0m, invoice.TotalAdvance) + Math.Max(0m, invoice.AmountPaid);

        var buyerParty = invoice.IsConsolidated
            ? new EInvoicePartyData
            {
                Name = EInvoiceConsts.ConsolidatedBuyerName,
                Tin = EInvoiceConsts.ConsolidatedBuyerTin,
                IdType = "BRN",
                IdValue = "NA",
                SstRegistration = "NA",
                TourismTaxNumber = "NA",
                Address = "NA",
                CountryCode = "MYS",
            }
            : new EInvoicePartyData
            {
                Name = customer.Name,
                Tin = buyerTin,
                IdType = customer.IdType ?? (isForeignCustomer ? "PASSPORT" : "BRN"),
                IdValue = customer.IdValue ?? customer.RegistrationNumber ?? (isForeignCustomer ? "NA" : ""),
                SstRegistration = customer.SstRegistrationNumber,
                Address = customer.Address,
                City = customer.City,
                State = buyerStateCode,
                PostalCode = customer.PostalCode,
                CountryCode = buyerCountryCode,
                Phone = customer.Phone,
                Email = customer.Email,
            };

        var netDiscount = InvoiceDocumentBuilder.GetNetDiscount(salesLines, invoice.NetTotal, invoice.DiscountAmount);
        // Per LHDN MyInvois & myinvois createxml.py: cbc:IssueDate/IssueTime use current UTC submission time
        // (avoids 72h & UTC+8 future-timestamp rejections); accounting dates go in cac:InvoicePeriod.
        var submissionUtcNow = DateTime.UtcNow;
        return new EInvoiceDocumentData
        {
            InvoiceNumber = invoice.InvoiceNumber,
            IssueDate = submissionUtcNow,
            InvoicePeriodStartDate = invoice.IssueDate,
            InvoicePeriodEndDate = invoice.DueDate ?? invoice.IssueDate,
            InvoicePeriodDescription = "Monthly",
            DocumentTypeCode = docTypeCode,
            CurrencyCode = invoice.CurrencyCode,
            ExchangeRate = invoice.ExchangeRate,
            IsConsolidated = invoice.IsConsolidated,
            EmitIcvBillingReference = docTypeCode == "01",
            BillingReferenceNumber = billingReferenceNumber ?? billingReferenceUuid,
            BillingReferenceUuid = billingReferenceUuid,
            PaymentTermsNote = !string.IsNullOrWhiteSpace(invoice.Terms) ? invoice.Terms : null,
            PrepaidPayment = prepaidTotal > 0m
                ? new EInvoicePrepaidPaymentData
                {
                    PaidAmount = prepaidTotal,
                    PaidDate = invoice.IssueDate,
                }
                : null,
            Payment = new EInvoicePaymentData
            {
                PaymentModeCode = invoice.IsPos ? "01" : "03",
            },
            Delivery = new EInvoiceDeliveryData
            {
                RecipientName = invoice.IsConsolidated ? "Consolidated Buyers" : buyerParty.Name,
                Tin = buyerParty.Tin,
                IdType = buyerParty.IdType,
                IdValue = buyerParty.IdValue,
                Address = buyerParty.Address,
                City = buyerParty.City,
                State = buyerParty.State,
                PostalCode = buyerParty.PostalCode,
                CountryCode = buyerParty.CountryCode,
            },
            Supplier = supplier,
            Buyer = buyerParty,
            NetTotal = invoice.NetTotal,
            TaxAmount = invoice.TaxAmount,
            GrandTotal = invoice.GrandTotal,
            DiscountAmount = netDiscount,
            Lines = salesLines,
            TaxBreakdown = InvoiceDocumentBuilder.BuildTaxBreakdown(salesLines, netDiscount, invoice.TaxAmount),
        };
    }

    private async Task<EInvoiceDocumentData> BuildFromPurchaseInvoiceAsync(
        Guid invoiceId, EInvoicePartyData buyer, Company company)
    {
        var invoice = await _purchaseInvoiceRepository.GetAsync(invoiceId, includeDetails: true);
        var supplier = await _supplierRepository.GetAsync(invoice.SupplierId);
        var itemMetaMap = await ResolveItemEInvoiceMetaMapAsync(invoice.Items.Select(i => i.ItemId));
        var taxCategoryMap = await ResolveTaxCategoryMapAsync(
            invoice.Items.Select(i => i.TaxCategoryId ?? itemMetaMap.GetValueOrDefault(i.ItemId).TaxCategoryId));

        var docTypeCode = invoice.EInvoiceDocType.HasValue
            ? ((int)invoice.EInvoiceDocType.Value).ToString("D2")
            : (invoice.IsDebitNote ? "13"
                : (invoice.IsReturn && invoice.IsReturnRefund) ? "14"
                : invoice.IsReturn ? "12" : "11");

        string? billingReferenceNumber = null;
        string? billingReferenceUuid = null;
        if (invoice.ReturnAgainstId.HasValue)
        {
            var originalInvoice = await _purchaseInvoiceRepository.FindAsync(invoice.ReturnAgainstId.Value);
            billingReferenceNumber = originalInvoice?.InvoiceNumber;
            billingReferenceUuid = originalInvoice?.LhdnUuid;
        }
        billingReferenceNumber ??= invoice.OriginalInvoiceNumber;
        billingReferenceUuid ??= invoice.OriginalInvoiceUuid;

        var (supplierTin, supplierStateCode, supplierCountryCode) = InvoiceDocumentBuilder.ResolveSupplierTinAndStateForCountry(
            !string.IsNullOrWhiteSpace(invoice.SupplierTin) ? invoice.SupplierTin : supplier.Tin,
            supplier.State,
            supplier.Country);
        var isForeignSupplier = supplierCountryCode != "MYS";

        var purchaseLines = invoice.Items.Select(item =>
        {
            var itemMeta = itemMetaMap.GetValueOrDefault(item.ItemId);
            var effectiveTaxCategoryId = item.TaxCategoryId ?? itemMeta.TaxCategoryId;
            var (taxCode, taxRate, exemptionReason) = ResolveLineTaxDetails(
                effectiveTaxCategoryId, item.LineTotal, item.TaxAmount, taxCategoryMap);
            return new EInvoiceLineData
            {
                Description = item.Description,
                Uom = item.Uom ?? "C62",
                Quantity = item.Quantity,
                UnitPrice = item.UnitPrice,
                TaxAmount = item.TaxAmount,
                TaxCategoryCode = taxCode,
                TaxRate = taxRate,
                TaxExemptionReason = exemptionReason,
                ClassificationCode = LhdnClassificationCodes.Normalize(item.ClassificationCode)
                    ?? LhdnClassificationCodes.Normalize(itemMeta.ClassificationCode)
                    ?? (!string.IsNullOrWhiteSpace(item.ClassificationCode)
                        ? InvoiceDocumentBuilder.NormalizeClassificationCode(item.ClassificationCode)
                        : EInvoiceConsts.DefaultSelfBilledClassificationCode),
            };
        }).ToList();

        var prepaidTotal = Math.Max(0m, invoice.TotalAdvance) + Math.Max(0m, invoice.AmountPaid);

        // For purchase: supplier is the seller, company is the buyer
        var netDiscount = InvoiceDocumentBuilder.GetNetDiscount(purchaseLines, invoice.NetTotal, invoice.DiscountAmount);
        var submissionUtcNow = DateTime.UtcNow;
        return new EInvoiceDocumentData
        {
            InvoiceNumber = invoice.InvoiceNumber,
            IssueDate = submissionUtcNow,
            InvoicePeriodStartDate = invoice.IssueDate,
            InvoicePeriodEndDate = invoice.DueDate ?? invoice.IssueDate,
            InvoicePeriodDescription = "Monthly",
            DocumentTypeCode = docTypeCode,
            CurrencyCode = invoice.CurrencyCode,
            ExchangeRate = invoice.ExchangeRate,
            EmitIcvBillingReference = docTypeCode == "11",
            BillingReferenceNumber = billingReferenceNumber ?? billingReferenceUuid,
            BillingReferenceUuid = billingReferenceUuid,
            PaymentTermsNote = !string.IsNullOrWhiteSpace(invoice.Terms) ? invoice.Terms : null,
            PrepaidPayment = prepaidTotal > 0m
                ? new EInvoicePrepaidPaymentData
                {
                    PaidAmount = prepaidTotal,
                    PaidDate = invoice.IssueDate,
                }
                : null,
            Payment = new EInvoicePaymentData
            {
                PaymentModeCode = "03",
            },
            Delivery = new EInvoiceDeliveryData
            {
                RecipientName = buyer.Name,
                Tin = buyer.Tin,
                IdType = buyer.IdType,
                IdValue = buyer.IdValue,
                Address = buyer.Address,
                City = buyer.City,
                State = buyer.State,
                PostalCode = buyer.PostalCode,
                CountryCode = buyer.CountryCode,
            },
            Supplier = new EInvoicePartyData
            {
                Name = supplier.Name,
                Tin = supplierTin,
                IdType = supplier.IdType ?? (isForeignSupplier ? "PASSPORT" : "BRN"),
                IdValue = supplier.IdValue ?? supplier.RegistrationNumber ?? (isForeignSupplier ? "NA" : ""),
                SstRegistration = supplier.SstRegistrationNumber,
                Address = supplier.Address,
                City = supplier.City,
                State = supplierStateCode,
                PostalCode = supplier.PostalCode,
                CountryCode = supplierCountryCode,
                Phone = supplier.Phone,
                Email = supplier.Email,
                MsicCode = "00000",
                MsicDescription = "NOT APPLICABLE",
            },
            Buyer = buyer,
            NetTotal = invoice.NetTotal,
            TaxAmount = invoice.TaxAmount,
            GrandTotal = invoice.GrandTotal,
            DiscountAmount = netDiscount,
            Lines = purchaseLines,
            TaxBreakdown = InvoiceDocumentBuilder.BuildTaxBreakdown(purchaseLines, netDiscount, invoice.TaxAmount),
        };
    }

    private async Task UpdateSourceDocumentStatusAsync(string docType, Guid docId, EInvoiceSubmission submission)
    {
        var mappedStatus = (submission.Status?.Trim().ToUpperInvariant()) switch
        {
            "ACCEPTED" or "PENDING" or "SUBMITTED" or "INPROGRESS" or "IN PROGRESS" => Sales.EInvoiceStatus.Pending,
            "VALID" => Sales.EInvoiceStatus.Valid,
            "REJECTED" => Sales.EInvoiceStatus.Rejected,
            "CANCELLED" => Sales.EInvoiceStatus.Cancelled,
            _ => Sales.EInvoiceStatus.Invalid,
        };

        if (docType == "SalesInvoice")
        {
            var invoice = await _salesInvoiceRepository.GetAsync(docId);
            invoice.EInvoiceStatus = mappedStatus;
            if (!string.IsNullOrWhiteSpace(submission.DocumentUuid))
                invoice.LhdnUuid = submission.DocumentUuid;
            if (!string.IsNullOrWhiteSpace(submission.LongId))
                invoice.LhdnLongId = submission.LongId;
            if (!string.IsNullOrWhiteSpace(submission.QrCodeUrl))
                invoice.QrCodeUrl = submission.QrCodeUrl;
            if (submission.ValidatedAt.HasValue)
                invoice.LhdnValidationDate = submission.ValidatedAt;
            invoice.LhdnSubmissionId = submission.Id;
            invoice.LhdnSubmittedAt = DateTime.UtcNow;
            await _salesInvoiceRepository.UpdateAsync(invoice);
            if (invoice.IsConsolidated)
            {
                await PropagateConsolidatedStatusToChildrenAsync(invoice, submission, mappedStatus, updateSubmissionMeta: true);
            }
        }
        else if (docType == "PurchaseInvoice")
        {
            var invoice = await _purchaseInvoiceRepository.GetAsync(docId);
            invoice.EInvoiceStatus = mappedStatus;
            if (!string.IsNullOrWhiteSpace(submission.DocumentUuid))
                invoice.LhdnUuid = submission.DocumentUuid;
            if (!string.IsNullOrWhiteSpace(submission.LongId))
                invoice.LhdnLongId = submission.LongId;
            if (!string.IsNullOrWhiteSpace(submission.QrCodeUrl))
                invoice.QrCodeUrl = submission.QrCodeUrl;
            invoice.LhdnSubmissionId = submission.Id;
            invoice.LhdnSubmittedAt = DateTime.UtcNow;
            await _purchaseInvoiceRepository.UpdateAsync(invoice);
        }
    }

    [Authorize(MyERPPermissions.EInvoice.Submit)]
    public async Task<BatchSubmitResultDto> BatchSubmitAsync(BatchSubmitEInvoiceDto input)
    {
        var uniqueDocIds = input.DocumentIds?
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToList() ?? new List<Guid>();
        if (uniqueDocIds.Count == 0)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems)
                .WithData("documentType", "BatchEInvoice");

        var company = await _companyRepository.GetAsync(input.CompanyId);
        if (!company.EnableLhdnInvoice)
        {
            // Per MyInvois PR d9adf36: Gracefully bypass LHDN submission if disabled.
            return new BatchSubmitResultDto
            {
                TotalRequested = uniqueDocIds.Count,
                SkippedCount = uniqueDocIds.Count,
                Results = uniqueDocIds.Select(id => new BatchSubmitItemResult
                {
                    DocumentId = id,
                    DocumentNumber = id.ToShortCode(),
                    Success = false,
                    ErrorMessage = "LHDN Invoice Submission is not enabled in company settings.",
                    Status = "NotSubmitted"
                }).ToList()
            };
        }

        var normalizedDocType = NormalizeBatchSourceDocumentType(input.SourceDocumentType);
        var result = new BatchSubmitResultDto { TotalRequested = uniqueDocIds.Count };

        foreach (var docId in uniqueDocIds)
        {
            string? docNumber = null;
            try
            {
                if (normalizedDocType == "SalesInvoice")
                {
                    var si = await _salesInvoiceRepository.FindAsync(docId);
                    if (si == null) { result.SkippedCount++; continue; }
                    docNumber = si.InvoiceNumber;
                    if (input.CompanyId != Guid.Empty && si.CompanyId != Guid.Empty && si.CompanyId != input.CompanyId)
                    {
                        throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                            .WithData("invoiceCompany", si.CompanyId)
                            .WithData("requestedCompany", input.CompanyId);
                    }
                    if (TrySkipBatchItem(result, docId, si.InvoiceNumber, si.IsSubmitToLhdn, si.EInvoiceStatus,
                        si.ConsolidatedSalesInvoiceId.HasValue, si.IsEInvoiceOnly))
                    {
                        continue;
                    }
                }
                else if (normalizedDocType == "PurchaseInvoice")
                {
                    var pi = await _purchaseInvoiceRepository.FindAsync(docId);
                    if (pi == null) { result.SkippedCount++; continue; }
                    docNumber = pi.InvoiceNumber;
                    if (input.CompanyId != Guid.Empty && pi.CompanyId != Guid.Empty && pi.CompanyId != input.CompanyId)
                    {
                        throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                            .WithData("invoiceCompany", pi.CompanyId)
                            .WithData("requestedCompany", input.CompanyId);
                    }
                    if (TrySkipBatchItem(result, docId, pi.InvoiceNumber, pi.IsSubmitToLhdn, pi.EInvoiceStatus,
                        isConsolidated: false, isEInvoiceOnly: false))
                    {
                        continue;
                    }
                }

                var submission = await SubmitAsync(new SubmitEInvoiceDto
                {
                    CompanyId = input.CompanyId,
                    SourceDocumentType = normalizedDocType,
                    SourceDocumentId = docId,
                });

                var isRejected = string.Equals(submission.Status, "Rejected", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(submission.Status, "Invalid", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(submission.Status, "Failed", StringComparison.OrdinalIgnoreCase);
                var isNotSubmitted = string.IsNullOrWhiteSpace(submission.Status)
                    || string.Equals(submission.Status, "NotSubmitted", StringComparison.OrdinalIgnoreCase);

                if (isRejected)
                {
                    result.Results.Add(new BatchSubmitItemResult
                    {
                        DocumentId = docId,
                        DocumentNumber = docNumber ?? docId.ToShortCode(),
                        Success = false,
                        ErrorMessage = !string.IsNullOrWhiteSpace(submission.Reason)
                            ? submission.Reason
                            : $"LHDN returned status '{submission.Status}'.",
                        LhdnUuid = submission.DocumentUuid,
                        Status = submission.Status,
                    });
                    result.FailedCount++;
                }
                else if (isNotSubmitted)
                {
                    result.Results.Add(new BatchSubmitItemResult
                    {
                        DocumentId = docId,
                        DocumentNumber = docNumber ?? docId.ToShortCode(),
                        Success = false,
                        ErrorMessage = "LHDN submission was skipped.",
                        Status = submission.Status ?? "NotSubmitted",
                    });
                    result.SkippedCount++;
                }
                else
                {
                    result.Results.Add(new BatchSubmitItemResult
                    {
                        DocumentId = docId,
                        DocumentNumber = docNumber ?? docId.ToShortCode(),
                        Success = true,
                        LhdnUuid = submission.DocumentUuid,
                        Status = submission.Status,
                    });
                    result.SucceededCount++;
                }
            }
            catch (Exception ex)
            {
                var errorMessage = ex is Volo.Abp.BusinessException bex
                    ? (bex.Data["detail"]?.ToString()
                        ?? bex.Data["reason"]?.ToString()
                        ?? (!string.IsNullOrWhiteSpace(bex.Code) ? bex.Code : bex.Message))
                    : ex.Message;

                result.Results.Add(new BatchSubmitItemResult
                {
                    DocumentId = docId,
                    DocumentNumber = docNumber ?? docId.ToShortCode(),
                    Success = false,
                    ErrorMessage = errorMessage
                });
                result.FailedCount++;
            }
        }

        return result;
    }

    private static string NormalizeBatchSourceDocumentType(string? sourceDocumentType)
    {
        var trimmed = sourceDocumentType?.Trim();
        return trimmed switch
        {
            "CreditNote" or "DebitNote" or "RefundNote" => "SalesInvoice",
            "SelfBilledInvoice" or "SelfBilledCreditNote" or "SelfBilledDebitNote" or "SelfBilledRefundNote" => "PurchaseInvoice",
            null or "" => "SalesInvoice",
            _ => trimmed,
        };
    }

    private static bool TrySkipBatchItem(
        BatchSubmitResultDto result,
        Guid docId,
        string? docNumber,
        bool isSubmitToLhdn,
        Sales.EInvoiceStatus status,
        bool isConsolidated,
        bool isEInvoiceOnly = false)
    {
        string? skipReason = null;
        if (isConsolidated)
        {
            skipReason = "Consolidated invoice cannot be submitted to LHDN individually.";
        }
        else if (isEInvoiceOnly && status == Sales.EInvoiceStatus.Cancelled)
        {
            skipReason = "Cancelled consolidated e-Invoice cannot be resubmitted; consolidate or submit original invoices instead.";
        }
        else if (!isSubmitToLhdn)
        {
            skipReason = "Submit to LHDN is not checked for this invoice.";
        }
        else if (status is not (Sales.EInvoiceStatus.NotSubmitted
            or Sales.EInvoiceStatus.Invalid
            or Sales.EInvoiceStatus.Rejected
            or Sales.EInvoiceStatus.Cancelled))
        {
            skipReason = "Already submitted to LHDN";
        }

        if (skipReason == null)
        {
            return false;
        }

        result.Results.Add(new BatchSubmitItemResult
        {
            DocumentId = docId,
            DocumentNumber = docNumber ?? docId.ToShortCode(),
            Success = false,
            ErrorMessage = skipReason,
            Status = status.ToString(),
        });
        result.SkippedCount++;
        return true;
    }

    public async Task<EInvoiceSubmissionDto> GetStatusAsync(Guid submissionId)
    {
        var environment = TaxpayerValidationService.ParseEnvironment(await _settingProvider.GetOrNullAsync("EInvoice.Environment"));
        var accessToken = await ResolveAccessTokenAsync(environment);

        var submission = await _eInvoiceService.RefreshStatusAsync(
            submissionId,
            accessToken,
            environment,
            refreshTokenAsync: () => ForceRefreshAccessTokenAsync(environment));

        // Propagate LHDN validation status to source document
        // Per myinvois get_status.py: updates source invoice EInvoiceStatus field
        await PropagateStatusToSourceAsync(submission);

        return ObjectMapper.Map<EInvoiceSubmission, EInvoiceSubmissionDto>(submission);
    }

    /// <summary>
    /// Propagates LHDN validation status back to the source SI/PI.
    /// Per myinvois: "Valid" → EInvoiceStatus.Valid, includes QR code URL.
    /// Per myinvois: "Cancelled" → EInvoiceStatus.Cancelled.
    /// </summary>
    private async Task PropagateStatusToSourceAsync(EInvoiceSubmission submission)
    {
        if (submission.SourceDocumentType == "SalesInvoice")
        {
            var invoice = await _salesInvoiceRepository.FindAsync(submission.SourceDocumentId);
            if (invoice == null) return;

            invoice.EInvoiceStatus = (submission.Status?.Trim().ToUpperInvariant()) switch
            {
                "VALID" => Sales.EInvoiceStatus.Valid,
                "CANCELLED" => Sales.EInvoiceStatus.Cancelled,
                "REJECTED" => Sales.EInvoiceStatus.Rejected,
                "INVALID" => Sales.EInvoiceStatus.Invalid,
                _ => invoice.EInvoiceStatus // preserve existing
            };
            if (!string.IsNullOrWhiteSpace(submission.DocumentUuid))
                invoice.LhdnUuid = submission.DocumentUuid;
            if (!string.IsNullOrWhiteSpace(submission.LongId))
                invoice.LhdnLongId = submission.LongId;
            if (!string.IsNullOrWhiteSpace(submission.QrCodeUrl))
                invoice.QrCodeUrl = submission.QrCodeUrl;
            if (submission.ValidatedAt.HasValue)
                invoice.LhdnValidationDate = submission.ValidatedAt;
            await _salesInvoiceRepository.UpdateAsync(invoice);
            if (invoice.IsConsolidated)
            {
                await PropagateConsolidatedStatusToChildrenAsync(invoice, submission, invoice.EInvoiceStatus, updateSubmissionMeta: false);
            }
        }
        else if (submission.SourceDocumentType == "PurchaseInvoice")
        {
            var invoice = await _purchaseInvoiceRepository.FindAsync(submission.SourceDocumentId);
            if (invoice == null) return;

            invoice.EInvoiceStatus = (submission.Status?.Trim().ToUpperInvariant()) switch
            {
                "VALID" => Sales.EInvoiceStatus.Valid,
                "CANCELLED" => Sales.EInvoiceStatus.Cancelled,
                "REJECTED" => Sales.EInvoiceStatus.Rejected,
                "INVALID" => Sales.EInvoiceStatus.Invalid,
                _ => invoice.EInvoiceStatus
            };
            if (!string.IsNullOrWhiteSpace(submission.DocumentUuid))
                invoice.LhdnUuid = submission.DocumentUuid;
            if (!string.IsNullOrWhiteSpace(submission.LongId))
                invoice.LhdnLongId = submission.LongId;
            if (!string.IsNullOrWhiteSpace(submission.QrCodeUrl))
                invoice.QrCodeUrl = submission.QrCodeUrl;
            await _purchaseInvoiceRepository.UpdateAsync(invoice);
        }
    }

    private async Task PropagateConsolidatedStatusToChildrenAsync(
        SalesInvoice parentInvoice,
        EInvoiceSubmission submission,
        Sales.EInvoiceStatus status,
        bool updateSubmissionMeta)
    {
        var siQuery = await _salesInvoiceRepository.GetQueryableAsync();
        var children = siQuery
            .Where(i => i.ConsolidatedSalesInvoiceId == parentInvoice.Id)
            .ToList();

        foreach (var child in children)
        {
            if (status == Sales.EInvoiceStatus.Cancelled)
            {
                // Per LHDN MyInvois consolidation lifecycle: keep Cancelled status on child invoices
                // while releasing ConsolidatedSalesInvoiceId and stale LHDN validation artifacts so they
                // can be re-consolidated or re-submitted individually.
                child.EInvoiceStatus = Sales.EInvoiceStatus.Cancelled;
                child.ConsolidatedSalesInvoiceId = null;
                child.LhdnUuid = null;
                child.LhdnLongId = null;
                child.QrCodeUrl = null;
                child.LhdnValidationDate = null;
            }
            else
            {
                child.EInvoiceStatus = status;
                if (!string.IsNullOrWhiteSpace(submission.DocumentUuid))
                    child.LhdnUuid = submission.DocumentUuid;
                if (!string.IsNullOrWhiteSpace(submission.LongId))
                    child.LhdnLongId = submission.LongId;
                if (!string.IsNullOrWhiteSpace(submission.QrCodeUrl))
                    child.QrCodeUrl = submission.QrCodeUrl;
                if (submission.ValidatedAt.HasValue)
                    child.LhdnValidationDate = submission.ValidatedAt;
                if (updateSubmissionMeta)
                {
                    child.LhdnSubmissionId = submission.Id;
                    child.LhdnSubmittedAt = parentInvoice.LhdnSubmittedAt;
                }
            }
            await _salesInvoiceRepository.UpdateAsync(child);
        }
    }

    [Authorize(MyERPPermissions.EInvoice.Cancel)]
    public async Task<EInvoiceSubmissionDto> CancelAsync(CancelEInvoiceDto input)
    {
        if (string.IsNullOrWhiteSpace(input.Reason))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.EInvoiceValidationFailed)
                .WithData("reason", "Cancellation reason is required by LHDN.");
        }

        var normalizedReason = input.Reason.Trim();
        if (normalizedReason.Length > 300)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.EInvoiceCancellationFailed)
                .WithData("reason", "LHDN cancellation reason must be 300 characters or fewer.");
        }
        var environment = TaxpayerValidationService.ParseEnvironment(await _settingProvider.GetOrNullAsync("EInvoice.Environment"));
        var accessToken = await ResolveAccessTokenAsync(environment);

        var existingSubmission = await _submissionRepository.FindAsync(input.SubmissionId);
        var previousStatus = existingSubmission?.Status ?? "Submitted";

        var submission = await _eInvoiceService.CancelAsync(
            input.SubmissionId,
            normalizedReason,
            accessToken,
            environment,
            refreshTokenAsync: () => ForceRefreshAccessTokenAsync(environment));

        // Propagate cancellation status back to source invoice
        await PropagateStatusToSourceAsync(submission);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "EInvoiceSubmission", submission.Id,
                "Cancelled", submission.CompanyId,
                submission.DocumentUuid ?? submission.Id.ToString(), previousStatus, "Cancelled", CurrentUser.Id,
                $"LHDN e-Invoice {submission.DocumentUuid} cancelled. Reason: {normalizedReason}", CurrentTenant.Id));
        }

        return ObjectMapper.Map<EInvoiceSubmission, EInvoiceSubmissionDto>(submission);
    }

    [Authorize(MyERPPermissions.EInvoice.Cancel)]
    public async Task<EInvoiceSubmissionDto> RejectAsync(RejectEInvoiceDto input)
    {
        if (string.IsNullOrWhiteSpace(input.Reason))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.EInvoiceValidationFailed)
                .WithData("reason", "Rejection reason is required by LHDN.");
        }

        var normalizedReason = input.Reason.Trim();
        if (normalizedReason.Length > 300)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.EInvoiceValidationFailed)
                .WithData("reason", "LHDN rejection reason must be 300 characters or fewer.");
        }
        var environment = TaxpayerValidationService.ParseEnvironment(await _settingProvider.GetOrNullAsync("EInvoice.Environment"));
        var accessToken = await ResolveAccessTokenAsync(environment);

        var existingSubmission = await _submissionRepository.FindAsync(input.SubmissionId);
        var previousStatus = existingSubmission?.Status ?? "Valid";

        var submission = await _eInvoiceService.RejectAsync(
            input.SubmissionId,
            normalizedReason,
            accessToken,
            environment,
            refreshTokenAsync: () => ForceRefreshAccessTokenAsync(environment));

        await PropagateStatusToSourceAsync(submission);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "EInvoiceSubmission", submission.Id,
                "Rejected", submission.CompanyId,
                submission.DocumentUuid ?? submission.Id.ToString(), previousStatus, "Rejected", CurrentUser.Id,
                $"LHDN e-Invoice {submission.DocumentUuid} rejected by buyer. Reason: {normalizedReason}", CurrentTenant.Id));
        }

        return ObjectMapper.Map<EInvoiceSubmission, EInvoiceSubmissionDto>(submission);
    }

    [Authorize(MyERPPermissions.EInvoice.Default)]
    public async Task<LhdnRecentDocumentsResultDto> GetRecentDocumentsAsync(GetRecentLhdnDocumentsDto input)
    {
        var lhdnApiClient = LazyServiceProvider?.LazyGetService<ILhdnApiClient>();
        if (lhdnApiClient == null)
        {
            return new LhdnRecentDocumentsResultDto
            {
                IsSuccess = false,
                ErrorMessage = "LHDN API client is not configured."
            };
        }

        var environment = TaxpayerValidationService.ParseEnvironment(await _settingProvider.GetOrNullAsync("EInvoice.Environment"));
        var accessToken = await ResolveAccessTokenAsync(environment);

        var response = await lhdnApiClient.GetRecentDocumentsAsync(
            accessToken, environment, input.PageNo, input.PageSize, input.Direction, input.Status);

        if (!response.IsSuccess && response.StatusCode is 401 or 500)
        {
            var refreshedToken = await ForceRefreshAccessTokenAsync(environment);
            if (!string.IsNullOrWhiteSpace(refreshedToken))
            {
                response = await lhdnApiClient.GetRecentDocumentsAsync(
                    refreshedToken, environment, input.PageNo, input.PageSize, input.Direction, input.Status);
            }
        }

        return MapRecentDocumentsResult(response);
    }

    [Authorize(MyERPPermissions.EInvoice.Default)]
    public async Task<LhdnRecentDocumentsResultDto> SearchDocumentsAsync(SearchLhdnDocumentsDto input)
    {
        var lhdnApiClient = LazyServiceProvider?.LazyGetService<ILhdnApiClient>();
        if (lhdnApiClient == null)
        {
            return new LhdnRecentDocumentsResultDto
            {
                IsSuccess = false,
                ErrorMessage = "LHDN API client is not configured."
            };
        }

        var environment = TaxpayerValidationService.ParseEnvironment(await _settingProvider.GetOrNullAsync("EInvoice.Environment"));
        var accessToken = await ResolveAccessTokenAsync(environment);

        var request = new LhdnSearchDocumentsRequest
        {
            Uuid = input.Uuid,
            SubmissionDateFrom = input.SubmissionDateFrom,
            SubmissionDateTo = input.SubmissionDateTo,
            IssueDateFrom = input.IssueDateFrom,
            IssueDateTo = input.IssueDateTo,
            Direction = input.Direction,
            Status = input.Status,
            DocumentType = input.DocumentType,
            ReceiverId = input.ReceiverId,
            IssuerId = input.IssuerId,
            PageNo = input.PageNo,
            PageSize = input.PageSize,
        };

        var response = await lhdnApiClient.SearchDocumentsAsync(accessToken, request, environment);
        if (!response.IsSuccess && response.StatusCode is 401 or 500)
        {
            var refreshedToken = await ForceRefreshAccessTokenAsync(environment);
            if (!string.IsNullOrWhiteSpace(refreshedToken))
            {
                response = await lhdnApiClient.SearchDocumentsAsync(refreshedToken, request, environment);
            }
        }

        return MapRecentDocumentsResult(response);
    }

    private static LhdnRecentDocumentsResultDto MapRecentDocumentsResult(LhdnRecentDocumentsResponse response) =>
        new()
        {
            IsSuccess = response.IsSuccess,
            TotalCount = response.TotalCount,
            ErrorMessage = response.ErrorMessage,
            Documents = response.Documents.Select(d => new LhdnRecentDocumentDto
            {
                Uuid = d.Uuid,
                SubmissionUid = d.SubmissionUid,
                LongId = d.LongId,
                InternalId = d.InternalId,
                TypeName = d.TypeName,
                IssuerTin = d.IssuerTin,
                IssuerName = d.IssuerName,
                ReceiverId = d.ReceiverId,
                ReceiverName = d.ReceiverName,
                DateTimeIssued = d.DateTimeIssued,
                DateTimeReceived = d.DateTimeReceived,
                DateTimeValidated = d.DateTimeValidated,
                TotalExcludingTax = d.TotalExcludingTax,
                TotalPayableAmount = d.TotalPayableAmount,
                Status = d.Status,
                Direction = d.Direction,
                DocumentStatusReason = d.DocumentStatusReason,
                QrCodeUrl = d.QrCodeUrl,
            }).ToList()
        };

    [Authorize(MyERPPermissions.EInvoice.Cancel)]
    public async Task<LhdnRecentDocumentDto> RejectDocumentByUuidAsync(RejectLhdnDocumentByUuidDto input)
    {
        if (string.IsNullOrWhiteSpace(input.DocumentUuid))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.EInvoiceValidationFailed)
                .WithData("reason", "LHDN document UUID is required.");
        }
        if (string.IsNullOrWhiteSpace(input.Reason))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.EInvoiceValidationFailed)
                .WithData("reason", "Rejection reason is required by LHDN.");
        }

        var trimmedUuid = input.DocumentUuid.Trim();
        var trimmedReason = input.Reason.Trim();
        if (trimmedReason.Length > 300)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.EInvoiceValidationFailed)
                .WithData("reason", "LHDN rejection reason must be 300 characters or fewer.");
        }

        var lhdnApiClient = LazyServiceProvider?.LazyGetService<ILhdnApiClient>()
            ?? throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.EInvoiceValidationFailed)
                .WithData("reason", "LHDN API client is not configured.");

        var environment = TaxpayerValidationService.ParseEnvironment(await _settingProvider.GetOrNullAsync("EInvoice.Environment"));
        var accessToken = await ResolveAccessTokenAsync(environment);

        var response = await lhdnApiClient.RejectDocumentAsync(accessToken, trimmedUuid, trimmedReason, environment);
        if (!response.IsSuccess && response.StatusCode is 401 or 500)
        {
            var refreshedToken = await ForceRefreshAccessTokenAsync(environment);
            if (!string.IsNullOrWhiteSpace(refreshedToken))
            {
                response = await lhdnApiClient.RejectDocumentAsync(refreshedToken, trimmedUuid, trimmedReason, environment);
            }
        }

        if (!response.IsSuccess)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.EInvoiceValidationFailed)
                .WithData("reason", response.ErrorMessage ?? "LHDN document rejection failed.");
        }

        // Sync any matching local submission record if one exists
        var localSubmission = (await _submissionRepository.GetQueryableAsync())
            .FirstOrDefault(s => s.DocumentUuid == trimmedUuid);
        if (localSubmission != null)
        {
            localSubmission.MarkBuyerRejected(trimmedReason, response.RawJson);
            await _submissionRepository.UpdateAsync(localSubmission);
            await PropagateStatusToSourceAsync(localSubmission);
        }

        return new LhdnRecentDocumentDto
        {
            Uuid = trimmedUuid,
            Status = "Rejected",
            DocumentStatusReason = trimmedReason,
        };
    }

    [Authorize(MyERPPermissions.EInvoice.Default)]
    public async Task<LhdnDocumentRawDto> GetDocumentRawAsync(string documentUuid)
    {
        if (string.IsNullOrWhiteSpace(documentUuid))
        {
            return new LhdnDocumentRawDto { IsSuccess = false, ErrorMessage = "Document UUID is required." };
        }

        var lhdnApiClient = LazyServiceProvider?.LazyGetService<ILhdnApiClient>();
        if (lhdnApiClient == null)
        {
            return new LhdnDocumentRawDto { IsSuccess = false, ErrorMessage = "LHDN API client is not configured." };
        }

        var environment = TaxpayerValidationService.ParseEnvironment(await _settingProvider.GetOrNullAsync("EInvoice.Environment"));
        var accessToken = await ResolveAccessTokenAsync(environment);

        var response = await lhdnApiClient.GetDocumentRawAsync(accessToken, documentUuid.Trim(), environment);
        if (!response.IsSuccess && response.StatusCode is 401 or 500)
        {
            var refreshedToken = await ForceRefreshAccessTokenAsync(environment);
            if (!string.IsNullOrWhiteSpace(refreshedToken))
            {
                response = await lhdnApiClient.GetDocumentRawAsync(refreshedToken, documentUuid.Trim(), environment);
            }
        }

        return new LhdnDocumentRawDto
        {
            IsSuccess = response.IsSuccess,
            Uuid = response.Uuid,
            InternalId = response.InternalId,
            Status = response.Status,
            Document = response.Document,
            RawJson = response.RawJson,
            ErrorMessage = response.ErrorMessage,
        };
    }

    [Authorize(MyERPPermissions.EInvoice.Default)]
    public async Task<LhdnDocumentDetailsDto> GetDocumentDetailsAsync(string documentUuid)
    {
        if (string.IsNullOrWhiteSpace(documentUuid))
        {
            return new LhdnDocumentDetailsDto { IsSuccess = false, ErrorMessage = "LHDN document UUID is required." };
        }

        var lhdnApiClient = LazyServiceProvider?.LazyGetService<ILhdnApiClient>();
        if (lhdnApiClient == null)
        {
            return new LhdnDocumentDetailsDto { IsSuccess = false, ErrorMessage = "LHDN API client is not configured." };
        }

        var environment = TaxpayerValidationService.ParseEnvironment(await _settingProvider.GetOrNullAsync("EInvoice.Environment"));
        var accessToken = await ResolveAccessTokenAsync(environment);
        var trimmedUuid = documentUuid.Trim();

        var response = await lhdnApiClient.GetDocumentDetailsAsync(accessToken, trimmedUuid, environment);
        if (!response.IsSuccess && response.StatusCode is 401 or 500)
        {
            var refreshedToken = await ForceRefreshAccessTokenAsync(environment);
            if (!string.IsNullOrWhiteSpace(refreshedToken))
            {
                response = await lhdnApiClient.GetDocumentDetailsAsync(refreshedToken, trimmedUuid, environment);
            }
        }

        return new LhdnDocumentDetailsDto
        {
            IsSuccess = response.IsSuccess,
            Uuid = response.Uuid,
            SubmissionUid = response.SubmissionUid,
            LongId = response.LongId,
            InternalId = response.InternalId,
            Status = response.Status,
            DocumentStatusReason = response.DocumentStatusReason,
            DateTimeIssued = response.DateTimeIssued,
            DateTimeValidated = response.DateTimeValidated,
            QrCodeUrl = response.QrCodeUrl,
            ValidationSteps = response.ValidationSteps.Select(s => new LhdnValidationStepDto
            {
                Name = s.Name,
                Status = s.Status,
                ErrorMessage = s.ErrorMessage,
            }).ToList(),
            RawJson = response.RawJson,
            ErrorMessage = response.ErrorMessage,
        };
    }

    [Authorize(MyERPPermissions.EInvoice.Default)]
    public async Task<LhdnNotificationsResultDto> GetNotificationsAsync(GetLhdnNotificationsDto input)
    {
        var lhdnApiClient = LazyServiceProvider?.LazyGetService<ILhdnApiClient>();
        if (lhdnApiClient == null)
        {
            return new LhdnNotificationsResultDto { IsSuccess = false, ErrorMessage = "LHDN API client is not configured." };
        }

        var environment = TaxpayerValidationService.ParseEnvironment(await _settingProvider.GetOrNullAsync("EInvoice.Environment"));
        var accessToken = await ResolveAccessTokenAsync(environment);
        var req = new LhdnNotificationsRequest
        {
            DateFrom = input?.DateFrom,
            DateTo = input?.DateTo,
            Type = input?.Type,
            Language = input?.Language,
            Status = input?.Status,
            Channel = input?.Channel,
            PageNo = input?.PageNo ?? 1,
            PageSize = input?.PageSize ?? 20,
        };

        var response = await lhdnApiClient.GetNotificationsAsync(accessToken, req, environment);
        if (!response.IsSuccess && response.StatusCode is 401 or 500)
        {
            var refreshedToken = await ForceRefreshAccessTokenAsync(environment);
            if (!string.IsNullOrWhiteSpace(refreshedToken))
            {
                response = await lhdnApiClient.GetNotificationsAsync(refreshedToken, req, environment);
            }
        }

        return new LhdnNotificationsResultDto
        {
            IsSuccess = response.IsSuccess,
            HasNext = response.HasNext,
            ErrorMessage = response.ErrorMessage,
            Notifications = response.Notifications.Select(n => new LhdnNotificationDto
            {
                NotificationId = n.NotificationId,
                ReceiverName = n.ReceiverName,
                NotificationDeliveryId = n.NotificationDeliveryId,
                CreationDateTime = n.CreationDateTime,
                ReceivedDateTime = n.ReceivedDateTime,
                DeliveredDateTime = n.DeliveredDateTime,
                NotificationSubject = n.NotificationSubject,
                TypeId = n.TypeId,
                TypeName = n.TypeName,
                FinalMessage = n.FinalMessage,
                Address = n.Address,
                Language = n.Language,
                Status = n.Status,
            }).ToList(),
        };
    }

    public async Task<PagedResultDto<EInvoiceSubmissionDto>> GetListAsync(GetEInvoiceSubmissionListDto input)
    {
        var query = await _submissionRepository.GetQueryableAsync();

        if (input.CompanyId.HasValue)
        {
            query = query.Where(s => s.CompanyId == input.CompanyId.Value);
        }

        if (!string.IsNullOrWhiteSpace(input.SourceDocumentType))
        {
            var docType = input.SourceDocumentType.Trim();
            query = query.Where(s => s.SourceDocumentType == docType);
        }

        if (!string.IsNullOrWhiteSpace(input.Status))
        {
            var status = input.Status.Trim();
            if (string.Equals(status, "AwaitingValidation", StringComparison.OrdinalIgnoreCase))
            {
                var awaiting = EInvoiceConsts.AwaitingValidationStatuses;
                query = query.Where(s => awaiting.Contains(s.Status));
            }
            else
            {
                query = query.Where(s => s.Status == status);
            }
        }

        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var term = input.Filter.Trim().ToLowerInvariant();
            var matchingSiIds = (await _salesInvoiceRepository.GetQueryableAsync())
                .Where(si => si.InvoiceNumber != null && si.InvoiceNumber.ToLower().Contains(term))
                .Select(si => si.Id)
                .ToHashSet();
            var matchingPiIds = (await _purchaseInvoiceRepository.GetQueryableAsync())
                .Where(pi => pi.InvoiceNumber != null && pi.InvoiceNumber.ToLower().Contains(term))
                .Select(pi => pi.Id)
                .ToHashSet();

            query = query.Where(s =>
                (s.DocumentUuid != null && s.DocumentUuid.ToLower().Contains(term))
                || (s.SubmissionUid != null && s.SubmissionUid.ToLower().Contains(term))
                || (s.LongId != null && s.LongId.ToLower().Contains(term))
                || (s.SourceDocumentType != null && s.SourceDocumentType.ToLower().Contains(term))
                || (s.Reason != null && s.Reason.ToLower().Contains(term))
                || matchingSiIds.Contains(s.SourceDocumentId)
                || matchingPiIds.Contains(s.SourceDocumentId));
        }

        var totalCount = query.Count();
        var submissions = query
            .OrderByDescending(s => s.SubmittedAt ?? s.CreationTime)
            .Skip(input.SkipCount)
            .Take(input.MaxResultCount)
            .ToList();

        var siIds = submissions.Where(s => s.SourceDocumentType == "SalesInvoice").Select(s => s.SourceDocumentId).Distinct().ToList();
        var piIds = submissions.Where(s => s.SourceDocumentType == "PurchaseInvoice").Select(s => s.SourceDocumentId).Distinct().ToList();

        var siNumbers = siIds.Count > 0
            ? (await _salesInvoiceRepository.GetQueryableAsync())
                .Where(si => siIds.Contains(si.Id))
                .ToDictionary(si => si.Id, si => si.InvoiceNumber)
            : new Dictionary<Guid, string>();

        var piNumbers = piIds.Count > 0
            ? (await _purchaseInvoiceRepository.GetQueryableAsync())
                .Where(pi => piIds.Contains(pi.Id))
                .ToDictionary(pi => pi.Id, pi => pi.InvoiceNumber)
            : new Dictionary<Guid, string>();

        var dtos = submissions.Select(s =>
        {
            var dto = ObjectMapper.Map<EInvoiceSubmission, EInvoiceSubmissionDto>(s);
            if (s.SourceDocumentType == "SalesInvoice" && siNumbers.TryGetValue(s.SourceDocumentId, out var siNo))
                dto.SourceDocumentNumber = siNo;
            else if (s.SourceDocumentType == "PurchaseInvoice" && piNumbers.TryGetValue(s.SourceDocumentId, out var piNo))
                dto.SourceDocumentNumber = piNo;
            return dto;
        }).ToList();

        return new PagedResultDto<EInvoiceSubmissionDto>(totalCount, dtos);
    }

    /// <summary>
    /// Submit a consolidated POS invoice to LHDN.
    /// Per myinvois consolidate_invoice.py:
    /// - Uses generic buyer TIN "EI00000000020" for walk-in customers
    /// - Document type = "01" (standard invoice, not self-billed)
    /// - Aggregates line items from the consolidated SI
    /// Per DO-NOT: "Create return for consolidated POS invoices (blocked entirely)"
    /// </summary>
    [Authorize(MyERPPermissions.EInvoice.Submit)]
    public async Task<EInvoiceSubmissionDto> SubmitConsolidatedAsync(SubmitEInvoiceDto input)
    {
        var invoice = await _salesInvoiceRepository.GetAsync(input.SourceDocumentId, includeDetails: true);
        if (input.CompanyId != Guid.Empty && invoice.CompanyId != Guid.Empty && invoice.CompanyId != input.CompanyId)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("invoiceCompany", invoice.CompanyId)
                .WithData("requestedCompany", input.CompanyId);
        }

        // A line above RM 10,000 was split off precisely because it may not go out as consolidated: it needs
        // the individual document with its own buyer and classification code (consolidate_invoice.py:829).
        if (invoice.IsEInvoiceOnly && !invoice.IsConsolidated)
            return await SubmitAsync(input);

        // Build document with generic buyer for walk-in POS customers
        var company = await _companyRepository.GetAsync(input.CompanyId);
        if (!EInvoiceValidationService.ShouldProceedWithLhdnSubmission(
            company.EnableLhdnInvoice,
            invoice.IsSubmitToLhdn,
            isExplicitManualSubmission: input.IsExplicitManualSubmission))
        {
            // Per MyInvois PR d9adf36: Gracefully bypass LHDN submission if disabled in automatic hooks;
            // explicit manual submissions throw clear validation error instead of silently skipping.
            return new EInvoiceSubmissionDto { Status = "NotSubmitted" };
        }

        // Pre-submission guards for consolidated invoices (matching LHDN / MyInvois rules)
        if (invoice.IsReturn || invoice.IsDebitNote)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.EInvoiceValidationFailed)
                .WithData("reason", "Return/Credit Note and Debit Note invoices cannot be submitted as consolidated B2C e-Invoices.");

        if (invoice.Status != Core.DocumentStatus.Posted && invoice.Status != Core.DocumentStatus.Submitted)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.EInvoiceValidationFailed)
                .WithData("reason", "Consolidated invoice must be in Submitted or Posted status before e-Invoice submission.");

        if (invoice.EInvoiceStatus == Sales.EInvoiceStatus.Valid)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.EInvoiceValidationFailed)
                .WithData("reason", "Consolidated invoice already has a Valid LHDN e-Invoice submission and cannot be resubmitted.");

        if (invoice.EInvoiceStatus == Sales.EInvoiceStatus.Pending)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.EInvoiceValidationFailed)
                .WithData("reason", "Consolidated invoice already has a Pending LHDN e-Invoice submission awaiting validation and cannot be resubmitted.");

        if (invoice.IsEInvoiceOnly && invoice.EInvoiceStatus == Sales.EInvoiceStatus.Cancelled)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.EInvoiceValidationFailed)
                .WithData("reason", "This consolidated e-Invoice was cancelled at LHDN and its original invoices were released. Consolidate them again instead.");

        if (invoice.ConsolidatedSalesInvoiceId.HasValue)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.EInvoiceValidationFailed)
                .WithData("reason", "This invoice has already been merged into a consolidated invoice and cannot be submitted individually.");

        if (invoice.Items.Count == 0)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.EInvoiceValidationFailed)
                .WithData("reason", "Consolidated invoice must have at least one line item.");

        if (invoice.GrandTotal <= 0)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.EInvoiceValidationFailed)
                .WithData("reason", "Consolidated invoice has no value to submit.");

        if (string.IsNullOrWhiteSpace(invoice.CurrencyCode))
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.EInvoiceValidationFailed)
                .WithData("reason", "Currency code is required.");

        if (!string.Equals(invoice.CurrencyCode, "MYR", StringComparison.OrdinalIgnoreCase) && invoice.ExchangeRate <= 0)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.EInvoiceValidationFailed)
                .WithData("reason", "Currency conversion rate must be greater than zero for foreign currency e-Invoice.");

        if (string.IsNullOrWhiteSpace(company.TaxId))
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.EInvoiceValidationFailed)
                .WithData("reason", "Company TIN (Tax Identification Number) is required for e-Invoice submission.");

        if (string.IsNullOrWhiteSpace(company.MsicCode))
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.EInvoiceValidationFailed)
                .WithData("reason", "Company MSIC code is required for e-Invoice submission.");

        if (string.IsNullOrWhiteSpace(company.RegistrationNumber))
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.EInvoiceValidationFailed)
                .WithData("reason", "Company registration number (BRN) is required for e-Invoice submission.");

        var supplier = new EInvoicePartyData
        {
            Name = company.Name,
            Tin = company.TaxId ?? "",
            IdType = "BRN",
            IdValue = company.RegistrationNumber ?? "",
            SstRegistration = company.SstRegistrationNumber,
            Address = company.Address,
            City = company.City,
            State = company.State,
            PostalCode = company.PostalCode,
            CountryCode = company.Country ?? "MYS",
            Phone = company.Phone,
            Email = company.Email,
            MsicCode = company.MsicCode,
        };

        // Per LHDN MyInvois & myinvois consolidate_invoice.py: consolidated invoices use
        // TIN EI00000000010, RegistrationName "Consolidated Buyers", and "NA" identifiers.
        var buyer = new EInvoicePartyData
        {
            Name = EInvoiceConsts.ConsolidatedBuyerName,
            Tin = EInvoiceConsts.ConsolidatedBuyerTin,
            IdType = "BRN",
            IdValue = "NA",
            SstRegistration = "NA",
            TourismTaxNumber = "NA",
            Address = "NA",
            CountryCode = "MYS",
        };

        var pfxBase64 = await _settingProvider.GetOrNullAsync("EInvoice.CertificatePfxBase64");
        var pfxPassword = await _settingProvider.GetOrNullAsync("EInvoice.CertificatePassword");
        var configuredVersion = await _settingProvider.GetOrNullAsync("EInvoice.DocumentVersion");
        var hasCertificate = !string.IsNullOrEmpty(pfxBase64);
        var effectiveVersion = string.IsNullOrWhiteSpace(configuredVersion)
            ? (hasCertificate ? "1.1" : "1.0")
            : InvoiceDocumentBuilder.ResolveDocumentVersion(hasCertificate, configuredVersion);

        var itemMetaMap = await ResolveItemEInvoiceMetaMapAsync(invoice.Items.Select(i => i.ItemId));
        var taxCategoryMap = await ResolveTaxCategoryMapAsync(
            invoice.Items.Select(i => i.TaxCategoryId ?? itemMetaMap.GetValueOrDefault(i.ItemId).TaxCategoryId));
        var consolidatedLines = invoice.Items.Select(item =>
        {
            var effectiveTaxCategoryId = item.TaxCategoryId ?? itemMetaMap.GetValueOrDefault(item.ItemId).TaxCategoryId;
            var (taxCode, taxRate, exemptionReason) = ResolveLineTaxDetails(
                effectiveTaxCategoryId, item.LineTotal, item.TaxAmount, taxCategoryMap);
            return new EInvoiceLineData
            {
                Description = item.Description,
                Uom = item.Uom ?? "C62",
                Quantity = item.Quantity,
                UnitPrice = item.UnitPrice,
                TaxAmount = item.TaxAmount,
                TaxCategoryCode = taxCode,
                TaxRate = taxRate,
                TaxExemptionReason = exemptionReason,
                ClassificationCode = "004",
            };
        }).ToList();

        var netDiscount = InvoiceDocumentBuilder.GetNetDiscount(consolidatedLines, invoice.NetTotal, invoice.DiscountAmount);
        var submissionUtcNow = DateTime.UtcNow;
        var documentData = new EInvoiceDocumentData
        {
            InvoiceNumber = invoice.InvoiceNumber,
            IssueDate = submissionUtcNow,
            InvoicePeriodStartDate = invoice.IssueDate,
            InvoicePeriodEndDate = invoice.DueDate ?? invoice.IssueDate,
            InvoicePeriodDescription = "Monthly",
            DocumentTypeCode = "01", // Standard invoice
            DocumentVersion = effectiveVersion,
            CurrencyCode = invoice.CurrencyCode,
            ExchangeRate = invoice.ExchangeRate,
            IsConsolidated = true,
            EmitIcvBillingReference = true,
            Payment = new EInvoicePaymentData
            {
                PaymentModeCode = "01",
            },
            Delivery = new EInvoiceDeliveryData
            {
                RecipientName = EInvoiceConsts.ConsolidatedBuyerName,
                Tin = EInvoiceConsts.ConsolidatedBuyerTin,
                IdType = "BRN",
                IdValue = "NA",
                Address = "NA",
                CountryCode = "MYS",
            },
            Supplier = supplier,
            Buyer = buyer,
            NetTotal = invoice.NetTotal,
            TaxAmount = invoice.TaxAmount,
            GrandTotal = invoice.GrandTotal,
            DiscountAmount = netDiscount,
            Lines = consolidatedLines,
            TaxBreakdown = InvoiceDocumentBuilder.BuildTaxBreakdown(consolidatedLines, netDiscount, invoice.TaxAmount),
        };

        var xmlDocument = _documentBuilder.Build(documentData);

        // Sign only when version 1.1 and certificate configured (matching SubmitAsync)
        if (hasCertificate && effectiveVersion == "1.1")
        {
            var pfxBytes = Convert.FromBase64String(pfxBase64!);
            xmlDocument = _documentSigner.Sign(xmlDocument, pfxBytes, pfxPassword ?? string.Empty);
        }

        var environment = TaxpayerValidationService.ParseEnvironment(await _settingProvider.GetOrNullAsync("EInvoice.Environment"));
        var accessToken = await ResolveAccessTokenAsync(environment);

        var tenantId = LazyServiceProvider?.LazyGetService<Volo.Abp.MultiTenancy.ICurrentTenant>()?.Id;
        var submission = await _eInvoiceService.SubmitAsync(
            input.CompanyId, "SalesInvoice", input.SourceDocumentId,
            xmlDocument, accessToken, environment, tenantId,
            refreshTokenAsync: () => ForceRefreshAccessTokenAsync(environment),
            sourceDocumentNumber: documentData.InvoiceNumber,
            documentTypeCode: documentData.DocumentTypeCode,
            grandTotal: documentData.GrandTotal,
            currencyCode: documentData.CurrencyCode);

        await UpdateSourceDocumentStatusAsync("SalesInvoice", input.SourceDocumentId, submission);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "EInvoiceSubmission", submission.Id,
                "Submitted", submission.CompanyId,
                submission.DocumentUuid ?? submission.Id.ToString(), "Draft", submission.Status, CurrentUser.Id,
                $"Consolidated LHDN e-Invoice submitted. UUID: {submission.DocumentUuid}", tenantId));
        }

        var mapper = LazyServiceProvider?.LazyGetService<Volo.Abp.ObjectMapping.IObjectMapper>();
        return mapper?.Map<EInvoiceSubmission, EInvoiceSubmissionDto>(submission)
            ?? new EInvoiceSubmissionDto
            {
                Id = submission.Id,
                CompanyId = submission.CompanyId,
                SourceDocumentType = submission.SourceDocumentType,
                SourceDocumentId = submission.SourceDocumentId,
                DocumentTypeCode = submission.DocumentTypeCode,
                Status = submission.Status,
                Reason = submission.Reason,
                SubmissionUid = submission.SubmissionUid,
                DocumentUuid = submission.DocumentUuid,
                LongId = submission.LongId,
                QrCodeUrl = submission.QrCodeUrl,
                SubmittedAt = submission.SubmittedAt,
                ValidatedAt = submission.ValidatedAt,
                CancelledAt = submission.CancelledAt,
            };
    }

    [Authorize(MyERPPermissions.EInvoice.Submit)]
    public async Task<List<Guid>> ConsolidateInvoicesAsync(ConsolidateInvoicesDto input)
    {
        return await _consolidationService.ConsolidateInvoicesAsync(input.InvoiceIds, input.CompanyId, CurrentTenant.Id);
    }

    [Authorize(MyERPPermissions.EInvoice.Default)]
    public async Task<TaxpayerSearchResultDto> SearchTaxpayerAsync(SearchTaxpayerDto input)
    {
        try
        {
            // Auto-resolve missing ID details from target entities (matching myinvois search_taxpayer.py)
            if (input.CustomerId.HasValue)
            {
                var customer = await _customerRepository.FindAsync(input.CustomerId.Value);
                if (customer != null)
                {
                    if (string.IsNullOrWhiteSpace(input.IdType)) input.IdType = customer.IdType ?? "BRN";
                    if (string.IsNullOrWhiteSpace(input.IdValue)) input.IdValue = customer.IdValue ?? customer.RegistrationNumber;
                    if (string.IsNullOrWhiteSpace(input.TaxpayerName)) input.TaxpayerName = customer.Name;
                }
            }
            else if (input.SupplierId.HasValue)
            {
                var supplier = await _supplierRepository.FindAsync(input.SupplierId.Value);
                if (supplier != null)
                {
                    if (string.IsNullOrWhiteSpace(input.IdType)) input.IdType = supplier.IdType ?? "BRN";
                    if (string.IsNullOrWhiteSpace(input.IdValue)) input.IdValue = supplier.IdValue ?? supplier.RegistrationNumber;
                    if (string.IsNullOrWhiteSpace(input.TaxpayerName)) input.TaxpayerName = supplier.Name;
                }
            }
            else if (input.CompanyId.HasValue)
            {
                var company = await _companyRepository.FindAsync(input.CompanyId.Value);
                if (company != null)
                {
                    if (string.IsNullOrWhiteSpace(input.IdType)) input.IdType = "BRN";
                    if (string.IsNullOrWhiteSpace(input.IdValue)) input.IdValue = company.RegistrationNumber;
                    if (string.IsNullOrWhiteSpace(input.TaxpayerName)) input.TaxpayerName = company.Name;
                }
            }
            else if (input.SalesInvoiceId.HasValue)
            {
                var si = await _salesInvoiceRepository.FindAsync(input.SalesInvoiceId.Value);
                if (si != null)
                {
                    var customer = await _customerRepository.FindAsync(si.CustomerId);
                    if (customer != null)
                    {
                        if (string.IsNullOrWhiteSpace(input.IdType)) input.IdType = customer.IdType ?? "BRN";
                        if (string.IsNullOrWhiteSpace(input.IdValue)) input.IdValue = customer.IdValue ?? customer.RegistrationNumber;
                        if (string.IsNullOrWhiteSpace(input.TaxpayerName)) input.TaxpayerName = customer.Name;
                    }
                }
            }
            else if (input.PurchaseInvoiceId.HasValue)
            {
                var pi = await _purchaseInvoiceRepository.FindAsync(input.PurchaseInvoiceId.Value);
                if (pi != null)
                {
                    var supplier = await _supplierRepository.FindAsync(pi.SupplierId);
                    if (supplier != null)
                    {
                        if (string.IsNullOrWhiteSpace(input.IdType)) input.IdType = supplier.IdType ?? "BRN";
                        if (string.IsNullOrWhiteSpace(input.IdValue)) input.IdValue = supplier.IdValue ?? supplier.RegistrationNumber;
                        if (string.IsNullOrWhiteSpace(input.TaxpayerName)) input.TaxpayerName = supplier.Name;
                    }
                }
            }

            if ((string.IsNullOrWhiteSpace(input.IdType) || string.IsNullOrWhiteSpace(input.IdValue)) && string.IsNullOrWhiteSpace(input.TaxpayerName))
            {
                return new TaxpayerSearchResultDto
                {
                    IsSuccess = false,
                    ErrorMessage = "As per LHDN Regulations, either ID Type and Value or Taxpayer Name must be present."
                };
            }

            var response = await _taxpayerValidationService.ValidateTaxpayerAsync(input.IdType, input.IdValue, input.TaxpayerName);
            if (!response.IsFound || string.IsNullOrWhiteSpace(response.Tin))
            {
                return new TaxpayerSearchResultDto
                {
                    IsSuccess = false,
                    IdType = input.IdType,
                    IdValue = input.IdValue,
                    ErrorMessage = response.ErrorMessage ?? "Taxpayer not found"
                };
            }

            bool isPersisted = false;
            string? persistedTarget = null;

            // Auto-persist TIN to specified target entities.
            // Invoice detail pages pass both CustomerId+SalesInvoiceId (or SupplierId+PurchaseInvoiceId),
            // so invoice TIN persistence must not be skipped behind an `else if`.
            Guid? updatedCustomerId = null;
            Guid? updatedSupplierId = null;

            if (input.CustomerId.HasValue)
            {
                var customer = await _customerRepository.FindAsync(input.CustomerId.Value);
                if (customer != null)
                {
                    customer.Tin = response.Tin;
                    if (string.IsNullOrWhiteSpace(customer.IdType) && !string.IsNullOrWhiteSpace(input.IdType))
                        customer.IdType = input.IdType;
                    if (string.IsNullOrWhiteSpace(customer.IdValue) && !string.IsNullOrWhiteSpace(input.IdValue))
                        customer.IdValue = input.IdValue;
                    await _customerRepository.UpdateAsync(customer);
                    updatedCustomerId = customer.Id;
                    isPersisted = true;
                    persistedTarget = "Customer";
                }
            }
            if (input.SupplierId.HasValue)
            {
                var supplier = await _supplierRepository.FindAsync(input.SupplierId.Value);
                if (supplier != null)
                {
                    supplier.Tin = response.Tin;
                    if (string.IsNullOrWhiteSpace(supplier.IdType) && !string.IsNullOrWhiteSpace(input.IdType))
                        supplier.IdType = input.IdType;
                    if (string.IsNullOrWhiteSpace(supplier.IdValue) && !string.IsNullOrWhiteSpace(input.IdValue))
                        supplier.IdValue = input.IdValue;
                    await _supplierRepository.UpdateAsync(supplier);
                    updatedSupplierId = supplier.Id;
                    isPersisted = true;
                    persistedTarget = "Supplier";
                }
            }
            if (input.CompanyId.HasValue)
            {
                var company = await _companyRepository.FindAsync(input.CompanyId.Value);
                if (company != null)
                {
                    company.TaxId = response.Tin;
                    await _companyRepository.UpdateAsync(company);
                    isPersisted = true;
                    persistedTarget = "Company";
                }
            }
            if (input.SalesInvoiceId.HasValue)
            {
                var si = await _salesInvoiceRepository.FindAsync(input.SalesInvoiceId.Value);
                if (si != null)
                {
                    si.BuyerTin = response.Tin;
                    await _salesInvoiceRepository.UpdateAsync(si);
                    isPersisted = true;
                    persistedTarget = "SalesInvoice";

                    // Per Gotcha #223 / search_taxpayer.py after_insert: backfill customer TIN if empty
                    if (updatedCustomerId != si.CustomerId)
                    {
                        var customer = await _customerRepository.FindAsync(si.CustomerId);
                        if (customer != null && string.IsNullOrWhiteSpace(customer.Tin))
                        {
                            customer.Tin = response.Tin;
                            await _customerRepository.UpdateAsync(customer);
                        }
                    }
                }
            }
            if (input.PurchaseInvoiceId.HasValue)
            {
                var pi = await _purchaseInvoiceRepository.FindAsync(input.PurchaseInvoiceId.Value);
                if (pi != null)
                {
                    pi.SupplierTin = response.Tin;
                    await _purchaseInvoiceRepository.UpdateAsync(pi);
                    isPersisted = true;
                    persistedTarget = "PurchaseInvoice";

                    // Backfill supplier TIN if empty
                    if (updatedSupplierId != pi.SupplierId)
                    {
                        var supplier = await _supplierRepository.FindAsync(pi.SupplierId);
                        if (supplier != null && string.IsNullOrWhiteSpace(supplier.Tin))
                        {
                            supplier.Tin = response.Tin;
                            await _supplierRepository.UpdateAsync(supplier);
                        }
                    }
                }
            }

            return new TaxpayerSearchResultDto
            {
                IsSuccess = true,
                Tin = response.Tin,
                Name = response.TaxpayerName,
                IdType = input.IdType,
                IdValue = input.IdValue,
                IsPersisted = isPersisted,
                PersistedTarget = persistedTarget
            };
        }
        catch (Exception ex)
        {
            return new TaxpayerSearchResultDto
            {
                IsSuccess = false,
                IdType = input.IdType,
                IdValue = input.IdValue,
                ErrorMessage = ex.Message
            };
        }
    }

    [Authorize(MyERPPermissions.EInvoice.Default)]
    public async Task<TaxpayerTinValidationResultDto> ValidateTaxpayerTinAsync(ValidateTaxpayerTinDto input)
    {
        try
        {
            var response = await _taxpayerValidationService.ValidateTaxpayerTinAsync(input.Tin, input.IdType, input.IdValue);
            return new TaxpayerTinValidationResultDto
            {
                IsValid = response.IsValid,
                StatusCode = response.StatusCode,
                Tin = response.Tin ?? input.Tin,
                IdType = response.IdType ?? input.IdType,
                IdValue = response.IdValue ?? input.IdValue,
                ErrorMessage = response.ErrorMessage,
            };
        }
        catch (Exception ex)
        {
            return new TaxpayerTinValidationResultDto
            {
                IsValid = false,
                StatusCode = 400,
                Tin = input.Tin,
                IdType = input.IdType,
                IdValue = input.IdValue,
                ErrorMessage = ex.Message,
            };
        }
    }

    [Authorize(MyERPPermissions.EInvoice.Default)]
    public async Task<List<LhdnStatusReportItemDto>> GetSalesStatusReportAsync(LhdnStatusReportRequestDto input)
    {
        if (input.FromDate.HasValue && input.ToDate.HasValue && input.FromDate.Value.Date > input.ToDate.Value.Date)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DateRangeInvalid);
        }

        var salesQuery = await _salesInvoiceRepository.GetQueryableAsync();
        var customerQuery = await _customerRepository.GetQueryableAsync();

        if (input.CompanyId.HasValue)
        {
            salesQuery = salesQuery.Where(x => x.CompanyId == input.CompanyId.Value);
        }
        if (input.FromDate.HasValue)
        {
            var fromDate = DateRangeHelper.StartOfDay(input.FromDate.Value);
            salesQuery = salesQuery.Where(x => x.IssueDate >= fromDate);
        }
        if (input.ToDate.HasValue)
        {
            var toDateExclusive = DateRangeHelper.ExclusiveNextDay(input.ToDate.Value);
            salesQuery = salesQuery.Where(x => x.IssueDate < toDateExclusive);
        }

        if (!string.IsNullOrWhiteSpace(input.Status))
        {
            if (input.Status.Equals("Not Submitted", StringComparison.OrdinalIgnoreCase) ||
                input.Status.Equals("NotSubmitted", StringComparison.OrdinalIgnoreCase))
            {
                salesQuery = salesQuery.Where(x => x.EInvoiceStatus == Sales.EInvoiceStatus.NotSubmitted);
            }
            else if (input.Status.Equals("Submitted", StringComparison.OrdinalIgnoreCase))
            {
                salesQuery = salesQuery.Where(x => x.EInvoiceStatus == Sales.EInvoiceStatus.Pending);
            }
            else if (input.Status.Equals("Failed", StringComparison.OrdinalIgnoreCase))
            {
                salesQuery = salesQuery.Where(x => x.EInvoiceStatus == Sales.EInvoiceStatus.Invalid || x.EInvoiceStatus == Sales.EInvoiceStatus.Rejected);
            }
            else if (Enum.TryParse<Sales.EInvoiceStatus>(input.Status, true, out var parsedStatus))
            {
                salesQuery = salesQuery.Where(x => x.EInvoiceStatus == parsedStatus);
            }
        }

        var query = from si in salesQuery
                    join c in customerQuery on si.CustomerId equals c.Id into custJoin
                    from c in custJoin.DefaultIfEmpty()
                    orderby si.IssueDate descending, si.InvoiceNumber descending
                    select new LhdnStatusReportItemDto
                    {
                        InvoiceId = si.Id,
                        InvoiceNumber = si.InvoiceNumber,
                        PostingDate = si.IssueDate,
                        PartyName = c != null ? c.Name : "—",
                        GrandTotal = Math.Round(si.GrandTotal * (si.ExchangeRate > 0m ? si.ExchangeRate : 1m), 2),
                        TaxAmount = Math.Round(si.TaxAmount * (si.ExchangeRate > 0m ? si.ExchangeRate : 1m), 2),
                        Status = si.EInvoiceStatus.ToString(),
                        DocumentUuid = si.LhdnUuid,
                        QrCodeUrl = si.QrCodeUrl,
                        SubmittedAt = si.LhdnSubmittedAt
                    };

        return await AsyncExecuter.ToListAsync(query);
    }

    [Authorize(MyERPPermissions.EInvoice.Default)]
    public async Task<List<LhdnStatusReportItemDto>> GetPurchaseStatusReportAsync(LhdnStatusReportRequestDto input)
    {
        if (input.FromDate.HasValue && input.ToDate.HasValue && input.FromDate.Value.Date > input.ToDate.Value.Date)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DateRangeInvalid);
        }

        var purchaseQuery = await _purchaseInvoiceRepository.GetQueryableAsync();
        var supplierQuery = await _supplierRepository.GetQueryableAsync();

        if (input.CompanyId.HasValue)
        {
            purchaseQuery = purchaseQuery.Where(x => x.CompanyId == input.CompanyId.Value);
        }
        if (input.FromDate.HasValue)
        {
            var fromDate = DateRangeHelper.StartOfDay(input.FromDate.Value);
            purchaseQuery = purchaseQuery.Where(x => x.IssueDate >= fromDate);
        }
        if (input.ToDate.HasValue)
        {
            var toDateExclusive = DateRangeHelper.ExclusiveNextDay(input.ToDate.Value);
            purchaseQuery = purchaseQuery.Where(x => x.IssueDate < toDateExclusive);
        }

        if (!string.IsNullOrWhiteSpace(input.Status))
        {
            if (input.Status.Equals("Not Submitted", StringComparison.OrdinalIgnoreCase) ||
                input.Status.Equals("NotSubmitted", StringComparison.OrdinalIgnoreCase))
            {
                purchaseQuery = purchaseQuery.Where(x => x.EInvoiceStatus == Sales.EInvoiceStatus.NotSubmitted);
            }
            else if (input.Status.Equals("Submitted", StringComparison.OrdinalIgnoreCase))
            {
                purchaseQuery = purchaseQuery.Where(x => x.EInvoiceStatus == Sales.EInvoiceStatus.Pending);
            }
            else if (input.Status.Equals("Failed", StringComparison.OrdinalIgnoreCase))
            {
                purchaseQuery = purchaseQuery.Where(x => x.EInvoiceStatus == Sales.EInvoiceStatus.Invalid || x.EInvoiceStatus == Sales.EInvoiceStatus.Rejected);
            }
            else if (Enum.TryParse<Sales.EInvoiceStatus>(input.Status, true, out var parsedStatus))
            {
                purchaseQuery = purchaseQuery.Where(x => x.EInvoiceStatus == parsedStatus);
            }
        }

        var submissionQuery = await _submissionRepository.GetQueryableAsync();

        var query = from pi in purchaseQuery
                    join s in supplierQuery on pi.SupplierId equals s.Id into suppJoin
                    from s in suppJoin.DefaultIfEmpty()
                    join sub in submissionQuery on pi.LhdnSubmissionId equals (Guid?)sub.Id into subJoin
                    from sub in subJoin.DefaultIfEmpty()
                    orderby pi.IssueDate descending, pi.InvoiceNumber descending
                    select new LhdnStatusReportItemDto
                    {
                        InvoiceId = pi.Id,
                        InvoiceNumber = pi.InvoiceNumber,
                        PostingDate = pi.IssueDate,
                        PartyName = s != null ? s.Name : "—",
                        GrandTotal = Math.Round(pi.GrandTotal * (pi.ExchangeRate > 0m ? pi.ExchangeRate : 1m), 2),
                        TaxAmount = Math.Round(pi.TaxAmount * (pi.ExchangeRate > 0m ? pi.ExchangeRate : 1m), 2),
                        Status = pi.EInvoiceStatus.ToString(),
                        DocumentUuid = pi.LhdnUuid,
                        QrCodeUrl = !string.IsNullOrEmpty(pi.QrCodeUrl) ? pi.QrCodeUrl : (sub != null ? sub.QrCodeUrl : null),
                        SubmittedAt = pi.LhdnSubmittedAt ?? (sub != null ? sub.SubmittedAt : null)
                    };

        return await AsyncExecuter.ToListAsync(query);
    }

    [Authorize(MyERPPermissions.EInvoice.Default)]
    public async Task<LhdnVatReportDto> GetVatReportAsync(LhdnVatReportRequestDto input)
    {
        if (input.FromDate.HasValue && input.ToDate.HasValue && input.FromDate.Value.Date > input.ToDate.Value.Date)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DateRangeInvalid);
        }

        var taxCategories = new Dictionary<string, string>
        {
            { "01", "Sales Tax" },
            { "02", "Service Tax" },
            { "03", "Tourism Tax" },
            { "04", "High-Value Goods Tax" },
            { "05", "Sales Tax on Low Value Goods" },
            { "06", "Not Applicable" },
            { "E", "Tax Exemption" }
        };

        var salesQuery = await _salesInvoiceRepository.WithDetailsAsync(si => si.Items);
        var purchaseQuery = await _purchaseInvoiceRepository.WithDetailsAsync(pi => pi.Items);

        if (input.CompanyId.HasValue)
        {
            salesQuery = salesQuery.Where(x => x.CompanyId == input.CompanyId.Value);
            purchaseQuery = purchaseQuery.Where(x => x.CompanyId == input.CompanyId.Value);
        }
        if (input.FromDate.HasValue)
        {
            var fromDate = DateRangeHelper.StartOfDay(input.FromDate.Value);
            salesQuery = salesQuery.Where(x => x.IssueDate >= fromDate);
            purchaseQuery = purchaseQuery.Where(x => x.IssueDate >= fromDate);
        }
        if (input.ToDate.HasValue)
        {
            var toDateExclusive = DateRangeHelper.ExclusiveNextDay(input.ToDate.Value);
            salesQuery = salesQuery.Where(x => x.IssueDate < toDateExclusive);
            purchaseQuery = purchaseQuery.Where(x => x.IssueDate < toDateExclusive);
        }

        var consolQuery = await _consolidationRepository.GetQueryableAsync();
        var consolidationWrapperIds = consolQuery.Select(c => c.ConsolidatedInvoiceId);

        salesQuery = salesQuery.Where(x => (x.Status == Core.DocumentStatus.Submitted || x.Status == Core.DocumentStatus.Posted)
            && !(x.IsConsolidated && !x.IsPos)
            && !consolidationWrapperIds.Contains(x.Id));
        purchaseQuery = purchaseQuery.Where(x => x.Status == Core.DocumentStatus.Submitted || x.Status == Core.DocumentStatus.Posted);

        var salesInvoices = await AsyncExecuter.ToListAsync(salesQuery);
        var purchaseInvoices = await AsyncExecuter.ToListAsync(purchaseQuery);

        var taxCategoryRepo = LazyServiceProvider?.LazyGetService<IRepository<Tax.Entities.TaxCategory, Guid>>();
        var allTaxCategories = taxCategoryRepo != null
            ? await taxCategoryRepo.GetListAsync()
            : new List<Tax.Entities.TaxCategory>();
        var taxCatById = allTaxCategories.ToDictionary(tc => tc.Id, tc => tc);

        string ResolveCategoryCode(Guid? taxCategoryId, decimal taxAmount, bool isSales)
        {
            if (taxCategoryId.HasValue && taxCatById.TryGetValue(taxCategoryId.Value, out var cat))
            {
                var code = cat.Code?.Trim();
                if (!string.IsNullOrEmpty(code))
                {
                    if (code.Contains(':'))
                        code = code.Split(':')[0].Trim();

                    if (taxCategories.ContainsKey(code))
                        return code;

                    if (code.StartsWith("SST-S", StringComparison.OrdinalIgnoreCase)) return "01";
                    if (code.StartsWith("SST-SV", StringComparison.OrdinalIgnoreCase)) return "02";
                    if (code.StartsWith("SST-E", StringComparison.OrdinalIgnoreCase)) return "E";
                    if (code.StartsWith("SST-ZR", StringComparison.OrdinalIgnoreCase)) return "06";
                    if (code.StartsWith("SST-OS", StringComparison.OrdinalIgnoreCase)) return "06";
                }

                switch (cat.TaxType)
                {
                    case Tax.TaxType.Sales: return "01";
                    case Tax.TaxType.Service: return "02";
                    case Tax.TaxType.Exempt: return "E";
                    case Tax.TaxType.ZeroRated: return "06";
                    case Tax.TaxType.OutOfScope: return "06";
                }
            }

            if (taxAmount == 0) return "E";
            return isSales ? "01" : "02";
        }

        var allItemIds = salesInvoices.SelectMany(si => si.Items).Where(i => !i.TaxCategoryId.HasValue).Select(i => i.ItemId)
            .Concat(purchaseInvoices.SelectMany(pi => pi.Items).Where(i => !i.TaxCategoryId.HasValue).Select(i => i.ItemId));
        var itemMetaMap = await ResolveItemEInvoiceMetaMapAsync(allItemIds);

        var salesCatMap = taxCategories.ToDictionary(k => k.Key, v => new LhdnVatCategorySummaryDto
        {
            CategoryCode = v.Key,
            CategoryName = v.Value
        });

        foreach (var si in salesInvoices)
        {
            var siFx = si.ExchangeRate > 0 ? si.ExchangeRate : 1m;
            var hasEffectiveItemTaxCat = si.Items.Any(i => (i.TaxCategoryId ?? itemMetaMap.GetValueOrDefault(i.ItemId).TaxCategoryId).HasValue);
            if (hasEffectiveItemTaxCat)
            {
                foreach (var item in si.Items)
                {
                    var effectiveTaxCatId = item.TaxCategoryId ?? itemMetaMap.GetValueOrDefault(item.ItemId).TaxCategoryId;
                    var catCode = ResolveCategoryCode(effectiveTaxCatId, item.TaxAmount, isSales: true);
                    if (!salesCatMap.ContainsKey(catCode)) catCode = "E";

                    var amt = Math.Abs(item.LineTotal) * siFx;
                    var vat = Math.Abs(item.TaxAmount) * siFx;

                    if (si.IsReturn)
                    {
                        salesCatMap[catCode].Adjustment += amt;
                        salesCatMap[catCode].VatAmount -= vat;
                    }
                    else
                    {
                        salesCatMap[catCode].Amount += amt;
                        salesCatMap[catCode].VatAmount += vat;
                    }
                }
            }
            else
            {
                var catCode = ResolveCategoryCode(null, si.TaxAmount, isSales: true);
                if (!salesCatMap.ContainsKey(catCode)) catCode = "E";

                // Use NetTotal (tax-exclusive base) matching itemized rows instead of GrandTotal
                var baseAmt = si.NetTotal != 0m ? si.NetTotal : (si.GrandTotal - si.TaxAmount);
                var amt = Math.Abs(baseAmt) * siFx;
                var vat = Math.Abs(si.TaxAmount) * siFx;

                if (si.IsReturn)
                {
                    salesCatMap[catCode].Adjustment += amt;
                    salesCatMap[catCode].VatAmount -= vat;
                }
                else
                {
                    salesCatMap[catCode].Amount += amt;
                    salesCatMap[catCode].VatAmount += vat;
                }
            }
        }

        var purchaseCatMap = taxCategories.ToDictionary(k => k.Key, v => new LhdnVatCategorySummaryDto
        {
            CategoryCode = v.Key,
            CategoryName = v.Value
        });

        foreach (var pi in purchaseInvoices)
        {
            var piFx = pi.ExchangeRate > 0 ? pi.ExchangeRate : 1m;
            var hasEffectiveItemTaxCat = pi.Items.Any(i => (i.TaxCategoryId ?? itemMetaMap.GetValueOrDefault(i.ItemId).TaxCategoryId).HasValue);
            if (hasEffectiveItemTaxCat)
            {
                foreach (var item in pi.Items)
                {
                    var effectiveTaxCatId = item.TaxCategoryId ?? itemMetaMap.GetValueOrDefault(item.ItemId).TaxCategoryId;
                    var catCode = ResolveCategoryCode(effectiveTaxCatId, item.TaxAmount, isSales: false);
                    if (!purchaseCatMap.ContainsKey(catCode)) catCode = "E";

                    var amt = Math.Abs(item.LineTotal) * piFx;
                    var vat = Math.Abs(item.TaxAmount) * piFx;

                    if (pi.IsReturn)
                    {
                        purchaseCatMap[catCode].Adjustment += amt;
                        purchaseCatMap[catCode].VatAmount -= vat;
                    }
                    else
                    {
                        purchaseCatMap[catCode].Amount += amt;
                        purchaseCatMap[catCode].VatAmount += vat;
                    }
                }
            }
            else
            {
                var catCode = ResolveCategoryCode(null, pi.TaxAmount, isSales: false);
                if (!purchaseCatMap.ContainsKey(catCode)) catCode = "E";

                // Use NetTotal (tax-exclusive base) matching itemized rows instead of GrandTotal
                var baseAmt = pi.NetTotal != 0m ? pi.NetTotal : (pi.GrandTotal - pi.TaxAmount);
                var amt = Math.Abs(baseAmt) * piFx;
                var vat = Math.Abs(pi.TaxAmount) * piFx;

                if (pi.IsReturn)
                {
                    purchaseCatMap[catCode].Adjustment += amt;
                    purchaseCatMap[catCode].VatAmount -= vat;
                }
                else
                {
                    purchaseCatMap[catCode].Amount += amt;
                    purchaseCatMap[catCode].VatAmount += vat;
                }
            }
        }

        var report = new LhdnVatReportDto
        {
            SalesCategories = salesCatMap.Values.ToList(),
            PurchaseCategories = purchaseCatMap.Values.ToList(),
            TotalSalesAmount = salesCatMap.Values.Sum(x => x.Amount),
            TotalSalesAdjustment = salesCatMap.Values.Sum(x => x.Adjustment),
            TotalSalesVat = salesCatMap.Values.Sum(x => x.VatAmount),
            TotalPurchaseAmount = purchaseCatMap.Values.Sum(x => x.Amount),
            TotalPurchaseAdjustment = purchaseCatMap.Values.Sum(x => x.Adjustment),
            TotalPurchaseVat = purchaseCatMap.Values.Sum(x => x.VatAmount)
        };
        report.NetVatPayable = report.TotalSalesVat - report.TotalPurchaseVat;

        return report;
    }

    [Authorize(MyERPPermissions.EInvoice.Default)]
    public async Task<LhdnDashboardStatsDto> GetDashboardStatsAsync(Guid? companyId)
    {
        var salesQuery = await _salesInvoiceRepository.GetQueryableAsync();
        var purchaseQuery = await _purchaseInvoiceRepository.GetQueryableAsync();

        if (companyId.HasValue)
        {
            salesQuery = salesQuery.Where(x => x.CompanyId == companyId.Value);
            purchaseQuery = purchaseQuery.Where(x => x.CompanyId == companyId.Value);
        }

        var stats = new LhdnDashboardStatsDto
        {
            SalesValid = await AsyncExecuter.CountAsync(salesQuery.Where(x => x.EInvoiceStatus == Sales.EInvoiceStatus.Valid)),
            SalesInvalid = await AsyncExecuter.CountAsync(salesQuery.Where(x => x.EInvoiceStatus == Sales.EInvoiceStatus.Invalid)),
            SalesSubmitted = await AsyncExecuter.CountAsync(salesQuery.Where(x => x.EInvoiceStatus == Sales.EInvoiceStatus.Pending)),
            SalesCancelled = await AsyncExecuter.CountAsync(salesQuery.Where(x => x.EInvoiceStatus == Sales.EInvoiceStatus.Cancelled)),
            SalesFailed = await AsyncExecuter.CountAsync(salesQuery.Where(x => x.EInvoiceStatus == Sales.EInvoiceStatus.Rejected)),
            SalesNotSubmitted = await AsyncExecuter.CountAsync(salesQuery.Where(x => x.EInvoiceStatus == Sales.EInvoiceStatus.NotSubmitted)),

            PurchaseValid = await AsyncExecuter.CountAsync(purchaseQuery.Where(x => x.EInvoiceStatus == Sales.EInvoiceStatus.Valid)),
            PurchaseInvalid = await AsyncExecuter.CountAsync(purchaseQuery.Where(x => x.EInvoiceStatus == Sales.EInvoiceStatus.Invalid)),
            PurchaseSubmitted = await AsyncExecuter.CountAsync(purchaseQuery.Where(x => x.EInvoiceStatus == Sales.EInvoiceStatus.Pending)),
            PurchaseCancelled = await AsyncExecuter.CountAsync(purchaseQuery.Where(x => x.EInvoiceStatus == Sales.EInvoiceStatus.Cancelled)),
            PurchaseFailed = await AsyncExecuter.CountAsync(purchaseQuery.Where(x => x.EInvoiceStatus == Sales.EInvoiceStatus.Rejected)),
            PurchaseNotSubmitted = await AsyncExecuter.CountAsync(purchaseQuery.Where(x => x.EInvoiceStatus == Sales.EInvoiceStatus.NotSubmitted))
        };

        return stats;
    }

    [Authorize(MyERPPermissions.EInvoice.Default)]
    public async Task<List<LhdnMonthlyTrendDto>> GetMonthlyTrendAsync(Guid? companyId)
    {
        var salesQuery = await _salesInvoiceRepository.GetQueryableAsync();
        var purchaseQuery = await _purchaseInvoiceRepository.GetQueryableAsync();

        if (companyId.HasValue)
        {
            salesQuery = salesQuery.Where(x => x.CompanyId == companyId.Value);
            purchaseQuery = purchaseQuery.Where(x => x.CompanyId == companyId.Value);
        }

        var trend = new List<LhdnMonthlyTrendDto>();
        var monthStart = new DateTime(MalaysiaTime.Now.Year, MalaysiaTime.Now.Month, 1);

        for (var i = 5; i >= 0; i--)
        {
            var periodStart = monthStart.AddMonths(-i);
            var periodEnd = periodStart.AddMonths(1);
            var periodSales = salesQuery.Where(x => x.IssueDate >= periodStart && x.IssueDate < periodEnd);
            var periodPurchases = purchaseQuery.Where(x => x.IssueDate >= periodStart && x.IssueDate < periodEnd);

            trend.Add(new LhdnMonthlyTrendDto
            {
                Month = periodStart.ToString("MMM yyyy"),
                Valid = await AsyncExecuter.CountAsync(periodSales.Where(x => x.EInvoiceStatus == Sales.EInvoiceStatus.Valid))
                    + await AsyncExecuter.CountAsync(periodPurchases.Where(x => x.EInvoiceStatus == Sales.EInvoiceStatus.Valid)),
                Invalid = await AsyncExecuter.CountAsync(periodSales.Where(x => x.EInvoiceStatus == Sales.EInvoiceStatus.Invalid))
                    + await AsyncExecuter.CountAsync(periodPurchases.Where(x => x.EInvoiceStatus == Sales.EInvoiceStatus.Invalid)),
                Submitted = await AsyncExecuter.CountAsync(periodSales.Where(x => x.EInvoiceStatus == Sales.EInvoiceStatus.Pending))
                    + await AsyncExecuter.CountAsync(periodPurchases.Where(x => x.EInvoiceStatus == Sales.EInvoiceStatus.Pending)),
            });
        }

        return trend;
    }

    [Authorize(MyERPPermissions.EInvoice.Default)]
    public async Task<List<ConsolidationCandidateDto>> GetConsolidationCandidatesAsync(GetConsolidationCandidatesInputDto input)
    {
        if (input.FromDate.HasValue && input.ToDate.HasValue && input.FromDate.Value.Date > input.ToDate.Value.Date)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DateRangeInvalid);
        }

        if (input.MaxAmount.HasValue && input.MaxAmount.Value <= 0m)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "MaxAmount");
        }

        var salesQuery = await _salesInvoiceRepository.GetQueryableAsync();
        var custQuery = await _customerRepository.GetQueryableAsync();
        var consolQuery = await _consolidationRepository.GetQueryableAsync();

        if (input.CompanyId.HasValue)
        {
            salesQuery = salesQuery.Where(x => x.CompanyId == input.CompanyId.Value);
        }
        if (input.FromDate.HasValue)
        {
            var fromDate = DateRangeHelper.StartOfDay(input.FromDate.Value);
            salesQuery = salesQuery.Where(x => x.IssueDate >= fromDate);
        }
        if (input.ToDate.HasValue)
        {
            var toDateExclusive = DateRangeHelper.ExclusiveNextDay(input.ToDate.Value);
            salesQuery = salesQuery.Where(x => x.IssueDate < toDateExclusive);
        }

        // Only submitted or posted B2C sales invoices not actively submitted to LHDN,
        // excluding returns/credit notes, debit notes, consolidated parent invoices, and currently-merged POS invoices.
        salesQuery = salesQuery.Where(x => (x.Status == Core.DocumentStatus.Submitted || x.Status == Core.DocumentStatus.Posted) &&
                                           (x.EInvoiceStatus == Sales.EInvoiceStatus.NotSubmitted || x.EInvoiceStatus == Sales.EInvoiceStatus.Cancelled) &&
                                           !x.IsReturn &&
                                           !x.IsDebitNote &&
                                           !x.IsConsolidated &&
                                           !x.IsEInvoiceOnly &&
                                           !x.ConsolidatedSalesInvoiceId.HasValue);

        var allSalesQuery = await _salesInvoiceRepository.GetQueryableAsync();
        var activeConsolidatedIds =
            from c in consolQuery
            join parent in allSalesQuery on c.ConsolidatedInvoiceId equals parent.Id into parentJoin
            from parent in parentJoin.DefaultIfEmpty()
            where parent == null
                || (parent.Status != Core.DocumentStatus.Cancelled
                    && parent.EInvoiceStatus != Sales.EInvoiceStatus.Cancelled)
            select c.OriginalInvoiceId;
        salesQuery = salesQuery.Where(x => !activeConsolidatedIds.Contains(x.Id));

        var maxAmount = input.MaxAmount ?? 10000m;
        // LHDN B2C consolidation ceiling (RM 10,000) applies per line item in MYR base currency
        // (per myinvois consolidate_invoice.py:829 & EInvoiceConsolidationService splitting rule).
        // Empty-item invoices are excluded because EInvoiceConsolidationService rejects itemless docs.
        salesQuery = salesQuery.Where(x =>
            x.Items.Any()
            && x.Items.Any(i =>
                (i.Quantity * i.UnitPrice) * (x.ExchangeRate > 0 ? x.ExchangeRate : 1m) <= maxAmount
                && (i.Quantity * i.UnitPrice) * (x.ExchangeRate > 0 ? x.ExchangeRate : 1m) >= -maxAmount));

        // B2C consolidation only: LHDN requires B2B invoices (real buyer TIN) to be submitted
        // individually so the buyer's own TIN is on record — never merged into an anonymous
        // consolidated document. "Has a real TIN" mirrors the same resolution
        // EInvoiceAppService.BuildFromSalesInvoiceAsync uses: invoice.BuyerTin first, else
        // customer.Tin; only the generic consumer fallback ("no TIN on either") is eligible.
        var query = from si in salesQuery
                    join c in custQuery on si.CustomerId equals c.Id into custJoin
                    from c in custJoin.DefaultIfEmpty()
                    where (si.BuyerTin == null || si.BuyerTin == "" || si.BuyerTin == EInvoiceConsts.ConsolidatedBuyerTin || si.BuyerTin == EInvoiceConsts.ForeignBuyerTin || si.BuyerTin == EInvoiceConsts.ForeignSupplierTin)
                       && (c == null || c.Tin == null || c.Tin == "" || c.Tin == EInvoiceConsts.ConsolidatedBuyerTin || c.Tin == EInvoiceConsts.ForeignBuyerTin || c.Tin == EInvoiceConsts.ForeignSupplierTin)
                    orderby si.IssueDate descending, si.InvoiceNumber descending
                    select new ConsolidationCandidateDto
                    {
                        InvoiceId = si.Id,
                        InvoiceNumber = si.InvoiceNumber,
                        IssueDate = si.IssueDate,
                        CustomerId = si.CustomerId,
                        CustomerName = c != null ? c.Name : "General Public",
                        GrandTotal = si.GrandTotal,
                        ItemCount = si.Items.Count,
                        CurrencyCode = si.CurrencyCode ?? "MYR",
                        IsEligible = true
                    };

        return await AsyncExecuter.ToListAsync(query);
    }

    [Authorize(MyERPPermissions.EInvoice.Default)]
    public async Task<PagedResultDto<EInvoiceConsolidationDto>> GetConsolidationsAsync(GetConsolidationsInputDto input)
    {
        if (input.FromDate.HasValue && input.ToDate.HasValue && input.FromDate.Value.Date > input.ToDate.Value.Date)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DateRangeInvalid);
        }

        var consolQuery = await _consolidationRepository.GetQueryableAsync();
        var salesQuery = await _salesInvoiceRepository.GetQueryableAsync();
        var custQuery = await _customerRepository.GetQueryableAsync();

        if (input.CompanyId.HasValue)
        {
            consolQuery = consolQuery.Where(x => x.CompanyId == input.CompanyId.Value);
        }
        if (input.FromDate.HasValue)
        {
            var fromDate = DateRangeHelper.StartOfDay(input.FromDate.Value);
            consolQuery = consolQuery.Where(x => x.CreationTime >= fromDate);
        }
        if (input.ToDate.HasValue)
        {
            var toDateExclusive = DateRangeHelper.ExclusiveNextDay(input.ToDate.Value);
            consolQuery = consolQuery.Where(x => x.CreationTime < toDateExclusive);
        }

        var totalCount = await AsyncExecuter.CountAsync(
            consolQuery.Select(x => x.ConsolidatedInvoiceId).Distinct()
        );

        var consolidatedInvoiceIds = await AsyncExecuter.ToListAsync(
            consolQuery
                .OrderByDescending(x => x.CreationTime)
                .Select(x => x.ConsolidatedInvoiceId)
                .Distinct()
                .Skip(input.SkipCount)
                .Take(input.MaxResultCount)
        );

        var consolidatedInvoices = await AsyncExecuter.ToListAsync(
            salesQuery.Where(x => consolidatedInvoiceIds.Contains(x.Id))
        );
        var consolidatedInvoiceMap = consolidatedInvoices.ToDictionary(x => x.Id);

        var consolRecords = await AsyncExecuter.ToListAsync(
            consolQuery.Where(x => consolidatedInvoiceIds.Contains(x.ConsolidatedInvoiceId))
        );

        var originalInvoiceIds = consolRecords.Select(x => x.OriginalInvoiceId).Distinct().ToList();
        var salesWithItemsQuery = await _salesInvoiceRepository.WithDetailsAsync(x => x.Items);
        var originalInvoices = originalInvoiceIds.Count > 0 && salesWithItemsQuery != null
            ? await AsyncExecuter.ToListAsync(salesWithItemsQuery.Where(x => originalInvoiceIds.Contains(x.Id)))
            : new List<SalesInvoice>();
        if (originalInvoiceIds.Count > 0 && originalInvoices.Count == 0)
        {
            originalInvoices = await AsyncExecuter.ToListAsync(
                salesQuery.Where(x => originalInvoiceIds.Contains(x.Id))
            );
        }
        var originalCustomerIds = originalInvoices.Select(x => x.CustomerId).Distinct().ToList();
        var customers = await AsyncExecuter.ToListAsync(
            custQuery.Where(x => originalCustomerIds.Contains(x.Id))
        );
        var custMap = customers.ToDictionary(k => k.Id, v => v.Name);

        var origMap = originalInvoices.ToDictionary(k => k.Id, v => new ConsolidationCandidateDto
        {
            InvoiceId = v.Id,
            InvoiceNumber = v.InvoiceNumber,
            IssueDate = v.IssueDate,
            CustomerId = v.CustomerId,
            CustomerName = custMap.TryGetValue(v.CustomerId, out var cName) ? cName : "General Public",
            GrandTotal = v.GrandTotal,
            ItemCount = v.Items.Count,
            CurrencyCode = v.CurrencyCode ?? "MYR",
            IsEligible = true
        });

        var resultList = new List<EInvoiceConsolidationDto>();
        foreach (var cInvId in consolidatedInvoiceIds)
        {
            if (!consolidatedInvoiceMap.TryGetValue(cInvId, out var cInv))
                continue;

            var matchedConsols = consolRecords.Where(x => x.ConsolidatedInvoiceId == cInv.Id).ToList();
            var origList = matchedConsols
                .Where(m => origMap.ContainsKey(m.OriginalInvoiceId))
                .Select(m => origMap[m.OriginalInvoiceId])
                .ToList();

            resultList.Add(new EInvoiceConsolidationDto
            {
                Id = matchedConsols.FirstOrDefault()?.Id ?? cInv.Id,
                CompanyId = cInv.CompanyId,
                ConsolidatedInvoiceId = cInv.Id,
                ConsolidatedInvoiceNumber = cInv.InvoiceNumber,
                ConsolidatedIssueDate = cInv.IssueDate,
                ConsolidatedGrandTotal = cInv.GrandTotal,
                LhdnUuid = cInv.LhdnUuid,
                LhdnSubmissionId = cInv.LhdnSubmissionId,
                LhdnSubmittedAt = cInv.LhdnSubmittedAt,
                EInvoiceStatus = cInv.EInvoiceStatus.ToString(),
                QrCodeUrl = cInv.QrCodeUrl,
                OriginalInvoices = origList,
                CreationTime = matchedConsols.FirstOrDefault()?.CreationTime ?? cInv.CreationTime
            });
        }

        return new PagedResultDto<EInvoiceConsolidationDto>(totalCount, resultList);
    }

    [Authorize(MyERPPermissions.EInvoice.Default)]
    public async Task<PagedResultDto<LhdnSuccessLogDto>> GetSuccessLogsAsync(GetLhdnSuccessLogsInputDto input)
    {
        if (input.FromDate.HasValue && input.ToDate.HasValue && input.FromDate.Value.Date > input.ToDate.Value.Date)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DateRangeInvalid);
        }

        var logQuery = await _successLogRepository.GetQueryableAsync();

        if (input.CompanyId.HasValue)
        {
            logQuery = logQuery.Where(x => x.CompanyId == input.CompanyId.Value);
        }
        if (!string.IsNullOrWhiteSpace(input.SourceDocumentType))
        {
            logQuery = logQuery.Where(x => x.SourceDocumentType == input.SourceDocumentType);
        }
        if (input.FromDate.HasValue)
        {
            var fromDate = DateRangeHelper.StartOfDay(input.FromDate.Value);
            logQuery = logQuery.Where(x => x.SubmittedAt >= fromDate);
        }
        if (input.ToDate.HasValue)
        {
            var toDateExclusive = DateRangeHelper.ExclusiveNextDay(input.ToDate.Value);
            logQuery = logQuery.Where(x => x.SubmittedAt < toDateExclusive);
        }
        if (!string.IsNullOrWhiteSpace(input.SearchFilter))
        {
            var filter = input.SearchFilter.Trim().ToLower();
            logQuery = logQuery.Where(x => x.DocumentUuid.ToLower().Contains(filter) ||
                                           (x.SourceDocumentNumber != null && x.SourceDocumentNumber.ToLower().Contains(filter)));
        }

        var totalCount = await AsyncExecuter.CountAsync(logQuery);

        var logs = await AsyncExecuter.ToListAsync(
            logQuery.OrderByDescending(x => x.SubmittedAt)
                    .Skip(input.SkipCount)
                    .Take(input.MaxResultCount)
        );

        var dtoList = logs.Select(x => new LhdnSuccessLogDto
        {
            Id = x.Id,
            CompanyId = x.CompanyId,
            SubmissionId = x.SubmissionId,
            DocumentUuid = x.DocumentUuid,
            LongId = x.LongId,
            SourceDocumentType = x.SourceDocumentType,
            SourceDocumentId = x.SourceDocumentId,
            SourceDocumentNumber = x.SourceDocumentNumber,
            DocumentTypeCode = x.DocumentTypeCode,
            SubmittedAt = x.SubmittedAt,
            ValidatedAt = x.ValidatedAt,
            ResponseJson = x.ResponseJson,
            QrCodeUrl = x.QrCodeUrl,
            GrandTotal = x.GrandTotal,
            CurrencyCode = x.CurrencyCode
        }).ToList();

        return new PagedResultDto<LhdnSuccessLogDto>(totalCount, dtoList);
    }

    [Authorize(MyERPPermissions.EInvoice.Default)]
    public async Task<EInvoiceSubmissionDto> RefreshStatusAsync(Guid submissionId)
    {
        var environment = TaxpayerValidationService.ParseEnvironment(await _settingProvider.GetOrNullAsync("EInvoice.Environment"));
        var accessToken = await ResolveAccessTokenAsync(environment);

        var submission = await _eInvoiceService.RefreshStatusAsync(
            submissionId,
            accessToken,
            environment,
            refreshTokenAsync: () => ForceRefreshAccessTokenAsync(environment));
        await PropagateStatusToSourceAsync(submission);

        return ObjectMapper.Map<EInvoiceSubmission, EInvoiceSubmissionDto>(submission);
    }

    private async Task<string> ResolveAccessTokenAsync(LhdnEnvironment environment)
    {
        var accessToken = await _settingProvider.GetOrNullAsync("EInvoice.AccessToken");
        var tokenExpiry = await _settingProvider.GetOrNullAsync("EInvoice.TokenExpiresAt");
        var isTokenExpired = DateTime.TryParse(
            tokenExpiry,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out var parsedExpiry) && parsedExpiry < DateTime.UtcNow;

        if (!string.IsNullOrWhiteSpace(accessToken) && !isTokenExpired)
        {
            return accessToken;
        }

        var freshToken = await ForceRefreshAccessTokenAsync(environment);
        if (!string.IsNullOrWhiteSpace(freshToken))
        {
            return freshToken;
        }

        throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.EInvoiceValidationFailed)
            .WithData("reason", "LHDN access token not configured. Please authenticate first.");
    }

    private async Task<string?> ForceRefreshAccessTokenAsync(LhdnEnvironment environment)
    {
        var clientId = await _settingProvider.GetOrNullAsync("EInvoice.ClientId");
        var clientSecret = await _settingProvider.GetOrNullAsync("EInvoice.ClientSecret");
        var lhdnApiClient = LazyServiceProvider?.LazyGetService<ILhdnApiClient>();

        if (!string.IsNullOrWhiteSpace(clientId) && !string.IsNullOrWhiteSpace(clientSecret) && lhdnApiClient != null)
        {
            var freshToken = await lhdnApiClient.GetAccessTokenAsync(clientId, clientSecret, environment);
            if (!string.IsNullOrWhiteSpace(freshToken))
            {
                var settingManager = LazyServiceProvider?.LazyGetService<Volo.Abp.SettingManagement.ISettingManager>();
                if (settingManager != null)
                {
                    var expiry = DateTime.UtcNow.AddMinutes(55).ToString("O");
                    if (CurrentTenant.IsAvailable)
                    {
                        await settingManager.SetForCurrentTenantAsync("EInvoice.AccessToken", freshToken);
                        await settingManager.SetForCurrentTenantAsync("EInvoice.TokenExpiresAt", expiry);
                    }
                    else
                    {
                        await settingManager.SetGlobalAsync("EInvoice.AccessToken", freshToken);
                        await settingManager.SetGlobalAsync("EInvoice.TokenExpiresAt", expiry);
                    }
                }

                return freshToken;
            }
        }

        return null;
    }
}

