using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Sales.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Inventory.Entities;
using MyERP.Accounting.Entities;
using MyERP.Manufacturing.Entities;
using MyERP.Assets.Entities;
using MyERP.Maintenance.Entities;
using MyERP.Projects.Entities;
using MyERP.HumanResources.Entities;
using MyERP.EInvoice.Entities;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Core;

/// <summary>
/// Returns linked/related documents for a given source document (connections panel).
/// Per ERPNext dashboard.py pattern: shows upstream sources + downstream creations + payments.
/// </summary>
[Authorize]
public class DocumentConnectionsAppService : ApplicationService, IDocumentConnectionsAppService
{
    public async Task<DocumentConnectionsDto> GetConnectionsAsync(string documentType, Guid documentId)
    {
        return documentType switch
        {
            "SalesInvoice" => await GetSalesInvoiceConnectionsAsync(documentId),
            "PurchaseInvoice" => await GetPurchaseInvoiceConnectionsAsync(documentId),
            "SalesOrder" => await GetSalesOrderConnectionsAsync(documentId),
            "PurchaseOrder" => await GetPurchaseOrderConnectionsAsync(documentId),
            "DeliveryNote" => await GetDeliveryNoteConnectionsAsync(documentId),
            "PurchaseReceipt" => await GetPurchaseReceiptConnectionsAsync(documentId),
            "PaymentEntry" => await GetPaymentEntryConnectionsAsync(documentId),
            "StockEntry" => await GetStockEntryConnectionsAsync(documentId),
            "WorkOrder" => await GetWorkOrderConnectionsAsync(documentId),
            "Quotation" => await GetQuotationConnectionsAsync(documentId),
            "Customer" => await GetCustomerConnectionsAsync(documentId),
            "Supplier" => await GetSupplierConnectionsAsync(documentId),
            "MaterialRequest" => await GetMaterialRequestConnectionsAsync(documentId),
            "SupplierQuotation" => await GetSupplierQuotationConnectionsAsync(documentId),
            "ProductionPlan" => await GetProductionPlanConnectionsAsync(documentId),
            "JobCard" => await GetJobCardConnectionsAsync(documentId),
            "BillOfMaterials" or "BOM" => await GetBillOfMaterialsConnectionsAsync(documentId),
            "JournalEntry" => await GetJournalEntryConnectionsAsync(documentId),
            "SupplierScorecard" => await GetSupplierScorecardConnectionsAsync(documentId),
            "PayrollEntry" => await GetPayrollEntryConnectionsAsync(documentId),
            "ExpenseClaim" => await GetExpenseClaimConnectionsAsync(documentId),
            "Loan" => await GetLoanConnectionsAsync(documentId),
            "Asset" => await GetAssetConnectionsAsync(documentId),
            "WarrantyClaim" => await GetWarrantyClaimConnectionsAsync(documentId),
            "MaintenanceSchedule" => await GetMaintenanceScheduleConnectionsAsync(documentId),
            "SubcontractingOrder" => await GetSubcontractingOrderConnectionsAsync(documentId),
            "QualityInspection" => await GetQualityInspectionConnectionsAsync(documentId),
            "RequestForQuotation" => await GetRequestForQuotationConnectionsAsync(documentId),
            "PickList" => await GetPickListConnectionsAsync(documentId),
            "AssetRepair" => await GetAssetRepairConnectionsAsync(documentId),
            "SalarySlip" => await GetSalarySlipConnectionsAsync(documentId),
            "PaymentOrder" => await GetPaymentOrderConnectionsAsync(documentId),
            "Timesheet" => await GetTimesheetConnectionsAsync(documentId),
            "InstallationNote" => await GetInstallationNoteConnectionsAsync(documentId),
            "AssetCapitalization" => await GetAssetCapitalizationConnectionsAsync(documentId),
            "PackingSlip" => await GetPackingSlipConnectionsAsync(documentId),
            "LandedCostVoucher" => await GetLandedCostVoucherConnectionsAsync(documentId),
            "PaymentRequest" => await GetPaymentRequestConnectionsAsync(documentId),
            "ProformaInvoice" => await GetProformaInvoiceConnectionsAsync(documentId),
            "Dunning" => await GetDunningConnectionsAsync(documentId),
            "BlanketOrder" => await GetBlanketOrderConnectionsAsync(documentId),
            "Employee" => await GetEmployeeConnectionsAsync(documentId),
            "Project" => await GetProjectConnectionsAsync(documentId),
            "Lead" => await GetLeadConnectionsAsync(documentId),
            "Opportunity" => await GetOpportunityConnectionsAsync(documentId),
            "Subscription" => await GetSubscriptionConnectionsAsync(documentId),
            "Contract" => await GetContractConnectionsAsync(documentId),
            "ExchangeRateRevaluation" => await GetExchangeRateRevaluationConnectionsAsync(documentId),
            "ProcessDeferredAccounting" => await GetProcessDeferredAccountingConnectionsAsync(documentId),
            "UnreconcilePayment" => await GetUnreconcilePaymentConnectionsAsync(documentId),
            "StockReconciliation" => await GetStockReconciliationConnectionsAsync(documentId),
            "PosOpeningEntry" => await GetPosOpeningEntryConnectionsAsync(documentId),
            "PosClosingEntry" => await GetPosClosingEntryConnectionsAsync(documentId),
            "BankAccount" => await GetBankAccountConnectionsAsync(documentId),
            "StockReservationEntry" => await GetStockReservationEntryConnectionsAsync(documentId),
            "MaintenanceVisit" => await GetMaintenanceVisitConnectionsAsync(documentId),
            "Issue" => await GetIssueConnectionsAsync(documentId),
            "Shipment" => await GetShipmentConnectionsAsync(documentId),
            "Batch" => await GetBatchConnectionsAsync(documentId),
            "Item" => await GetItemConnectionsAsync(documentId),
            "SerialNo" => await GetSerialNoConnectionsAsync(documentId),
            "BankGuarantee" => await GetBankGuaranteeConnectionsAsync(documentId),
            "Budget" => await GetBudgetConnectionsAsync(documentId),
            "CashierClosing" => await GetCashierClosingConnectionsAsync(documentId),
            "SubcontractingInwardOrder" => await GetSubcontractingInwardOrderConnectionsAsync(documentId),
            "Workstation" => await GetWorkstationConnectionsAsync(documentId),
            "Prospect" => await GetProspectConnectionsAsync(documentId),
            "LeaveApplication" => await GetLeaveApplicationConnectionsAsync(documentId),
            "CostCenterAllocation" => await GetCostCenterAllocationConnectionsAsync(documentId),
            "StockClosingEntry" => await GetStockClosingEntryConnectionsAsync(documentId),
            "HolidayList" => await GetHolidayListConnectionsAsync(documentId),
            "Appointment" => await GetAppointmentConnectionsAsync(documentId),
            "LoyaltyProgram" => await GetLoyaltyProgramConnectionsAsync(documentId),
            "PricingRule" => await GetPricingRuleConnectionsAsync(documentId),
            "SalesPerson" => await GetSalesPersonConnectionsAsync(documentId),
            "ShippingRule" => await GetShippingRuleConnectionsAsync(documentId),
            "BulkTransactionLog" => await GetBulkTransactionLogConnectionsAsync(documentId),
            _ => new DocumentConnectionsDto()
        };
    }

    private static decimal ToBaseAmount(decimal amount, decimal exchangeRate)
    {
        var fx = exchangeRate > 0m ? exchangeRate : 1m;
        return Math.Round(amount * fx, 2, MidpointRounding.AwayFromZero);
    }

    private static decimal ToBasePaymentAmount(
        decimal paidAmount,
        decimal sourceExchangeRate,
        decimal targetExchangeRate,
        decimal exchangeRate)
    {
        var fx = sourceExchangeRate > 0m && (sourceExchangeRate != 1m || targetExchangeRate != 1m)
            ? sourceExchangeRate
            : (exchangeRate > 0m ? exchangeRate : 1m);
        return Math.Round(paidAmount * fx, 2, MidpointRounding.AwayFromZero);
    }

    private async Task<DocumentConnectionsDto> GetSalesInvoiceConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();

        // Payment group
        var peRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PaymentEntry, Guid>>();
        var peQuery = await peRepo.GetQueryableAsync();
        var payments = peQuery
            .Where(pe => pe.References.Any(r => r.ReferenceType == "SalesInvoice" && r.ReferenceId == id)
                         || pe.AgainstInvoiceId == id)
            .Select(pe => new { pe.Id, pe.PaymentNumber, pe.Status, pe.PaidAmount, pe.SourceExchangeRate, pe.TargetExchangeRate, pe.ExchangeRate, pe.PostingDate })
            .ToList()
            .Select(pe => new ConnectionDocumentDto
            {
                Id = pe.Id,
                DocumentNumber = pe.PaymentNumber,
                Status = pe.Status.ToString(),
                Amount = ToBasePaymentAmount(pe.PaidAmount, pe.SourceExchangeRate, pe.TargetExchangeRate, pe.ExchangeRate),
                Date = pe.PostingDate,
                Route = "/accounting/payments/" + pe.Id
            }).ToList();

        // Returns
        var siRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesInvoice, Guid>>();
        var siQuery = await siRepo.GetQueryableAsync();
        var returns = siQuery
            .Where(si => si.ReturnAgainstId == id)
            .Select(si => new { si.Id, si.InvoiceNumber, si.Status, si.GrandTotal, si.ExchangeRate, si.IssueDate })
            .ToList()
            .Select(si => new ConnectionDocumentDto
            {
                Id = si.Id,
                DocumentNumber = si.InvoiceNumber,
                Status = si.Status.ToString(),
                Amount = ToBaseAmount(si.GrandTotal, si.ExchangeRate),
                Date = si.IssueDate,
                Route = "/sales/invoices/" + si.Id
            }).ToList();

        // Source: SO via items
        var si = await siRepo.GetAsync(id);
        var soIds = si.Items.Where(i => i.SalesOrderItemId.HasValue)
            .Select(i => i.SalesOrderItemId!.Value).Distinct().ToList();

        var soConnections = new List<ConnectionDocumentDto>();
        if (soIds.Any())
        {
            var soItemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrderItem, Guid>>();
            var soItemQuery = await soItemRepo.GetQueryableAsync();
            var linkedSoIds = soItemQuery.Where(soi => soIds.Contains(soi.Id))
                .Select(soi => soi.SalesOrderId).Distinct().ToList();

            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrder, Guid>>();
            var soQuery = await soRepo.GetQueryableAsync();
            soConnections = soQuery.Where(so => linkedSoIds.Contains(so.Id))
                .Select(so => new { so.Id, so.OrderNumber, so.Status, so.GrandTotal, so.ExchangeRate, so.OrderDate })
                .ToList()
                .Select(so => new ConnectionDocumentDto
                {
                    Id = so.Id,
                    DocumentNumber = so.OrderNumber,
                    Status = so.Status.ToString(),
                    Amount = ToBaseAmount(so.GrandTotal, so.ExchangeRate),
                    Date = so.OrderDate,
                    Route = "/sales/orders/" + so.Id
                }).ToList();
        }

        // Source: DN via items
        var dnIds = si.Items.Where(i => i.DeliveryNoteItemId.HasValue)
            .Select(i => i.DeliveryNoteItemId!.Value).Distinct().ToList();

        var dnConnections = new List<ConnectionDocumentDto>();
        if (dnIds.Any())
        {
            var dnRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<DeliveryNote, Guid>>();
            var dnQuery = await dnRepo.GetQueryableAsync();
            // Items link to DN item IDs, we need DN IDs — query DN items to get parent IDs
            var dnItemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<DeliveryNoteItem, Guid>>();
            var dnItemQuery = await dnItemRepo.GetQueryableAsync();
            var linkedDnIds = dnItemQuery.Where(dni => dnIds.Contains(dni.Id))
                .Select(dni => dni.DeliveryNoteId).Distinct().ToList();

            dnConnections = dnQuery.Where(dn => linkedDnIds.Contains(dn.Id))
                .Select(dn => new ConnectionDocumentDto
                {
                    Id = dn.Id,
                    DocumentNumber = dn.DeliveryNumber,
                    Status = dn.Status.ToString(),
                    Date = dn.PostingDate,
                    Route = "/sales/delivery-notes/" + dn.Id
                }).ToList();
        }

        // Build groups
        var paymentGroup = new ConnectionGroupDto { Label = "Payment", Items = new() };
        if (payments.Any())
            paymentGroup.Items.Add(new ConnectionItemDto
            {
                DocumentType = "Payment Entry",
                Count = payments.Count,
                Route = "/accounting/payments",
                Documents = payments
            });

        var referenceGroup = new ConnectionGroupDto { Label = "Reference", Items = new() };
        if (soConnections.Any())
            referenceGroup.Items.Add(new ConnectionItemDto
            {
                DocumentType = "Sales Order",
                Count = soConnections.Count,
                Route = "/sales/orders",
                Documents = soConnections
            });
        if (dnConnections.Any())
            referenceGroup.Items.Add(new ConnectionItemDto
            {
                DocumentType = "Delivery Note",
                Count = dnConnections.Count,
                Route = "/sales/delivery-notes",
                Documents = dnConnections
            });

        var returnGroup = new ConnectionGroupDto { Label = "Returns", Items = new() };
        if (returns.Any())
            returnGroup.Items.Add(new ConnectionItemDto
            {
                DocumentType = "Credit Note",
                Count = returns.Count,
                Route = "/sales/invoices",
                Documents = returns
            });

        // Timesheets billed to this SI (via TimesheetDetail rows)
        var tsRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Timesheet, Guid>>();
        var tsQuery = await tsRepo.GetQueryableAsync();
        var timesheets = tsQuery.Where(ts => ts.Details.Any(d => d.SalesInvoiceId == id))
            .Select(ts => new ConnectionDocumentDto
            {
                Id = ts.Id, DocumentNumber = ts.StartDate.ToString("d") + " - " + ts.EndDate.ToString("d"),
                Status = ts.Status.ToString(), Date = ts.StartDate, Route = "/projects/timesheets/" + ts.Id
            }).ToList();

        // Dunning notices issued for this SI (via DunningOverduePayment rows)
        var dunRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Dunning, Guid>>();
        var dunQuery = await dunRepo.GetQueryableAsync();
        var dunnings = dunQuery.Where(d => d.OverduePayments.Any(op => op.SalesInvoiceId == id))
            .Select(d => new ConnectionDocumentDto
            {
                Id = d.Id, Status = d.Status.ToString(), Date = d.PostingDate, Route = "/sales/dunnings/" + d.Id
            }).ToList();

        var otherGroup = new ConnectionGroupDto { Label = "Other", Items = new() };
        if (timesheets.Any())
            otherGroup.Items.Add(new ConnectionItemDto { DocumentType = "Timesheet", Count = timesheets.Count, Route = "/projects/timesheets", Documents = timesheets });
        if (dunnings.Any())
            otherGroup.Items.Add(new ConnectionItemDto { DocumentType = "Dunning", Count = dunnings.Count, Route = "/sales/dunnings", Documents = dunnings });

        // LHDN MyInvois e-Invoice submissions for this SI
        var einvRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<EInvoiceSubmission, Guid>>();
        var einvQuery = await einvRepo.GetQueryableAsync();
        var einvoices = einvQuery
            .Where(e => e.SourceDocumentType == "SalesInvoice" && e.SourceDocumentId == id)
            .OrderByDescending(e => e.CreationTime)
            .Select(e => new ConnectionDocumentDto
            {
                Id = e.Id,
                DocumentNumber = e.DocumentUuid ?? e.SubmissionUid ?? e.Id.ToString(),
                Status = e.Status,
                Date = e.SubmittedAt ?? e.CreationTime,
                Route = "/einvoice"
            }).ToList();
        if (einvoices.Any())
            otherGroup.Items.Add(new ConnectionItemDto { DocumentType = "E-Invoice", Count = einvoices.Count, Route = "/einvoice", Documents = einvoices });

        if (paymentGroup.Items.Any()) result.Groups.Add(paymentGroup);
        if (referenceGroup.Items.Any()) result.Groups.Add(referenceGroup);
        if (returnGroup.Items.Any()) result.Groups.Add(returnGroup);
        if (otherGroup.Items.Any()) result.Groups.Add(otherGroup);

        return result;
    }

    private async Task<DocumentConnectionsDto> GetPurchaseInvoiceConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();

        var peRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PaymentEntry, Guid>>();
        var peQuery = await peRepo.GetQueryableAsync();
        var payments = peQuery
            .Where(pe => pe.References.Any(r => r.ReferenceType == "PurchaseInvoice" && r.ReferenceId == id)
                         || pe.AgainstInvoiceId == id)
            .Select(pe => new { pe.Id, pe.PaymentNumber, pe.Status, pe.PaidAmount, pe.SourceExchangeRate, pe.TargetExchangeRate, pe.ExchangeRate, pe.PostingDate })
            .ToList()
            .Select(pe => new ConnectionDocumentDto
            {
                Id = pe.Id, DocumentNumber = pe.PaymentNumber, Status = pe.Status.ToString(),
                Amount = ToBasePaymentAmount(pe.PaidAmount, pe.SourceExchangeRate, pe.TargetExchangeRate, pe.ExchangeRate), Date = pe.PostingDate, Route = "/accounting/payments/" + pe.Id
            }).ToList();

        var piRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseInvoice, Guid>>();
        var piQuery = await piRepo.GetQueryableAsync();
        var returns = piQuery.Where(pi => pi.ReturnAgainstId == id)
            .Select(pi => new { pi.Id, pi.InvoiceNumber, pi.Status, pi.GrandTotal, pi.ExchangeRate, pi.IssueDate })
            .ToList()
            .Select(pi => new ConnectionDocumentDto
            {
                Id = pi.Id, DocumentNumber = pi.InvoiceNumber, Status = pi.Status.ToString(),
                Amount = ToBaseAmount(pi.GrandTotal, pi.ExchangeRate), Date = pi.IssueDate, Route = "/purchasing/invoices/" + pi.Id
            }).ToList();

        var pi = await piRepo.GetAsync(id);
        var poIds = pi.Items.Where(i => i.PurchaseOrderItemId.HasValue)
            .Select(i => i.PurchaseOrderItemId!.Value).Distinct().ToList();

        var poConnections = new List<ConnectionDocumentDto>();
        if (poIds.Any())
        {
            var poItemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseOrderItem, Guid>>();
            var poItemQuery = await poItemRepo.GetQueryableAsync();
            var linkedPoIds = poItemQuery.Where(poi => poIds.Contains(poi.Id))
                .Select(poi => poi.PurchaseOrderId).Distinct().ToList();

            var poRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseOrder, Guid>>();
            var poQuery = await poRepo.GetQueryableAsync();
            poConnections = poQuery.Where(po => linkedPoIds.Contains(po.Id))
                .Select(po => new { po.Id, po.OrderNumber, po.Status, po.GrandTotal, po.ExchangeRate, po.OrderDate })
                .ToList()
                .Select(po => new ConnectionDocumentDto
                {
                    Id = po.Id, DocumentNumber = po.OrderNumber, Status = po.Status.ToString(),
                    Amount = ToBaseAmount(po.GrandTotal, po.ExchangeRate), Date = po.OrderDate, Route = "/purchasing/orders/" + po.Id
                }).ToList();
        }

        var paymentGroup = new ConnectionGroupDto { Label = "Payment", Items = new() };
        if (payments.Any())
            paymentGroup.Items.Add(new ConnectionItemDto { DocumentType = "Payment Entry", Count = payments.Count, Route = "/accounting/payments", Documents = payments });

        var refGroup = new ConnectionGroupDto { Label = "Reference", Items = new() };
        if (poConnections.Any())
            refGroup.Items.Add(new ConnectionItemDto { DocumentType = "Purchase Order", Count = poConnections.Count, Route = "/purchasing/orders", Documents = poConnections });

        // Linked Purchase Receipts: the ones this invoice bills, and the ones made from it
        var prIds = pi.Items.Where(i => i.PurchaseReceiptItemId.HasValue)
            .Select(i => i.PurchaseReceiptItemId!.Value).Distinct().ToList();
        var piItemIds = pi.Items.Select(i => i.Id).ToList();
        var prRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseReceipt, Guid>>();
        var prQuery = await prRepo.GetQueryableAsync();
        var prConnections = prQuery
            .Where(pr => pr.Items.Any(i => prIds.Contains(i.Id)
                || (i.PurchaseInvoiceItemId.HasValue && piItemIds.Contains(i.PurchaseInvoiceItemId.Value))))
            .Select(pr => new ConnectionDocumentDto
            {
                Id = pr.Id, DocumentNumber = pr.ReceiptNumber, Status = pr.Status.ToString(),
                Date = pr.PostingDate, Route = "/purchasing/receipts/" + pr.Id
            }).ToList();
        if (prConnections.Any())
            refGroup.Items.Add(new ConnectionItemDto { DocumentType = "Purchase Receipt", Count = prConnections.Count, Route = "/purchasing/receipts", Documents = prConnections });

        var returnGroup = new ConnectionGroupDto { Label = "Returns", Items = new() };
        if (returns.Any())
            returnGroup.Items.Add(new ConnectionItemDto { DocumentType = "Debit Note", Count = returns.Count, Route = "/purchasing/invoices", Documents = returns });

        // Assets capitalized from this PI
        var assetRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Asset, Guid>>();
        var assetQuery = await assetRepo.GetQueryableAsync();
        var assets = assetQuery.Where(a => a.PurchaseInvoiceId == id)
            .Select(a => new ConnectionDocumentDto
            {
                Id = a.Id, DocumentNumber = a.AssetName, Status = a.Status.ToString(),
                Route = "/assets/" + a.Id
            }).ToList();

        // Landed Cost Vouchers that allocated charges to this PI
        var lciRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<LandedCostItem, Guid>>();
        var lciQuery = await lciRepo.GetQueryableAsync();
        var lcvIds = lciQuery.Where(lci => lci.ReceiptType == "PurchaseInvoice" && lci.ReceiptId == id)
            .Select(lci => lci.LandedCostVoucherId).Distinct().ToList();

        var lcvConnections = new List<ConnectionDocumentDto>();
        if (lcvIds.Any())
        {
            var lcvRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<LandedCostVoucher, Guid>>();
            var lcvQuery = await lcvRepo.GetQueryableAsync();
            lcvConnections = lcvQuery.Where(lcv => lcvIds.Contains(lcv.Id))
                .Select(lcv => new ConnectionDocumentDto
                {
                    Id = lcv.Id, DocumentNumber = lcv.VoucherNumber, Status = lcv.Status.ToString(),
                    Date = lcv.PostingDate, Route = "/inventory/landed-costs/" + lcv.Id
                }).ToList();
        }

        var otherGroup = new ConnectionGroupDto { Label = "Other", Items = new() };
        if (assets.Any())
            otherGroup.Items.Add(new ConnectionItemDto { DocumentType = "Asset", Count = assets.Count, Route = "/assets", Documents = assets });
        if (lcvConnections.Any())
            otherGroup.Items.Add(new ConnectionItemDto { DocumentType = "Landed Cost Voucher", Count = lcvConnections.Count, Route = "/inventory/landed-costs", Documents = lcvConnections });

        // LHDN Self-Billed e-Invoice submissions for this PI
        var einvPiRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<EInvoiceSubmission, Guid>>();
        var einvPiQuery = await einvPiRepo.GetQueryableAsync();
        var piEinvoices = einvPiQuery
            .Where(e => e.SourceDocumentType == "PurchaseInvoice" && e.SourceDocumentId == id)
            .OrderByDescending(e => e.CreationTime)
            .Select(e => new ConnectionDocumentDto
            {
                Id = e.Id,
                DocumentNumber = e.DocumentUuid ?? e.SubmissionUid ?? e.Id.ToString(),
                Status = e.Status,
                Date = e.SubmittedAt ?? e.CreationTime,
                Route = "/einvoice"
            }).ToList();
        if (piEinvoices.Any())
            otherGroup.Items.Add(new ConnectionItemDto { DocumentType = "E-Invoice", Count = piEinvoices.Count, Route = "/einvoice", Documents = piEinvoices });

        if (paymentGroup.Items.Any()) result.Groups.Add(paymentGroup);
        if (refGroup.Items.Any()) result.Groups.Add(refGroup);
        if (returnGroup.Items.Any()) result.Groups.Add(returnGroup);
        if (otherGroup.Items.Any()) result.Groups.Add(otherGroup);

        return result;
    }

    private async Task<DocumentConnectionsDto> GetSalesOrderConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();

        // Delivery Notes linked to this SO
        var dnRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<DeliveryNote, Guid>>();
        var dnQuery = await dnRepo.GetQueryableAsync();
        var dns = dnQuery.Where(dn => dn.SalesOrderId == id)
            .Select(dn => new ConnectionDocumentDto
            {
                Id = dn.Id, DocumentNumber = dn.DeliveryNumber, Status = dn.Status.ToString(),
                Date = dn.PostingDate, Route = "/sales/delivery-notes/" + dn.Id
            }).ToList();

        // Sales Invoices linked via items — matched the same way GetPurchaseOrderConnectionsAsync
        // matches Purchase Invoices to a Purchase Order below: resolve this order's own item ids,
        // then filter invoices whose items reference one of them.
        var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrder, Guid>>();
        var so = await soRepo.GetAsync(id);
        var soItemIds = so.Items.Select(i => i.Id).ToList();

        var siRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesInvoice, Guid>>();
        var siQuery = await siRepo.GetQueryableAsync();
        var sis = siQuery
            .Where(si => si.Items.Any(i => i.SalesOrderItemId.HasValue && soItemIds.Contains(i.SalesOrderItemId.Value)))
            .Select(si => new { si.Id, si.InvoiceNumber, si.Status, si.GrandTotal, si.ExchangeRate, si.IssueDate })
            .ToList()
            .Select(si => new ConnectionDocumentDto
            {
                Id = si.Id, DocumentNumber = si.InvoiceNumber, Status = si.Status.ToString(),
                Amount = ToBaseAmount(si.GrandTotal, si.ExchangeRate), Date = si.IssueDate, Route = "/sales/invoices/" + si.Id
            }).ToList();

        // Payment Entries
        var peRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PaymentEntry, Guid>>();
        var peQuery = await peRepo.GetQueryableAsync();
        var payments = peQuery
            .Where(pe => pe.AgainstOrderId == id && pe.AgainstOrderType == "SalesOrder")
            .Select(pe => new { pe.Id, pe.PaymentNumber, pe.Status, pe.PaidAmount, pe.SourceExchangeRate, pe.TargetExchangeRate, pe.ExchangeRate, pe.PostingDate })
            .ToList()
            .Select(pe => new ConnectionDocumentDto
            {
                Id = pe.Id, DocumentNumber = pe.PaymentNumber, Status = pe.Status.ToString(),
                Amount = ToBasePaymentAmount(pe.PaidAmount, pe.SourceExchangeRate, pe.TargetExchangeRate, pe.ExchangeRate), Date = pe.PostingDate, Route = "/accounting/payments/" + pe.Id
            }).ToList();

        // Work Orders
        var woRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<WorkOrder, Guid>>();
        var woQuery = await woRepo.GetQueryableAsync();
        var wos = woQuery.Where(wo => wo.SalesOrderId == id)
            .Select(wo => new ConnectionDocumentDto
            {
                Id = wo.Id, DocumentNumber = wo.WorkOrderNumber, Status = wo.Status.ToString(),
                Date = wo.PlannedStartDate, Route = "/manufacturing/work-orders/" + wo.Id
            }).ToList();

        // Pick Lists
        var plRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PickList, Guid>>();
        var plQuery = await plRepo.GetQueryableAsync();
        var pickLists = plQuery.Where(pl => pl.SalesOrderId == id)
            .Select(pl => new ConnectionDocumentDto
            {
                Id = pl.Id, DocumentNumber = pl.PickListNumber, Status = pl.Status.ToString(),
                Route = "/inventory/pick-lists/" + pl.Id
            }).ToList();

        // Maintenance Schedules & Maintenance Visits linked to this SO (ERPNext PR #70613)
        var maintenanceSchedules = new List<ConnectionDocumentDto>();
        var maintenanceVisits = new List<ConnectionDocumentDto>();
        var msRepo = LazyServiceProvider.LazyGetService<IRepository<MaintenanceSchedule, Guid>>();
        if (msRepo != null)
        {
            var msQuery = await msRepo.GetQueryableAsync();
            var msRows = msQuery.Where(ms => ms.SalesOrderId == id)
                .Select(ms => new { ms.Id, ms.Status, ms.StartDate, ms.Periodicity })
                .ToList();

            maintenanceSchedules = msRows
                .Select(ms => new ConnectionDocumentDto
                {
                    Id = ms.Id,
                    DocumentNumber = $"MS-{ms.Id.ToShortCode()}",
                    Status = ms.Status.ToString(),
                    Date = ms.StartDate,
                    Route = "/maintenance/schedules/" + ms.Id
                }).ToList();

            if (msRows.Count > 0)
            {
                var mvRepo = LazyServiceProvider.LazyGetService<IRepository<MaintenanceVisit, Guid>>();
                if (mvRepo != null)
                {
                    var scheduleIds = msRows.Select(ms => ms.Id).ToList();
                    var mvQuery = await mvRepo.GetQueryableAsync();
                    maintenanceVisits = mvQuery
                        .Where(mv => mv.MaintenanceScheduleId.HasValue && scheduleIds.Contains(mv.MaintenanceScheduleId.Value))
                        .Select(mv => new { mv.Id, mv.CompletionStatus, mv.VisitDate })
                        .ToList()
                        .Select(mv => new ConnectionDocumentDto
                        {
                            Id = mv.Id,
                            DocumentNumber = $"MV-{mv.Id.ToShortCode()}",
                            Status = mv.CompletionStatus.ToString(),
                            Date = mv.VisitDate,
                            Route = "/maintenance/visits/" + mv.Id
                        }).ToList();
                }
            }
        }

        // Purchase Orders (internal transactions / drop-ship linked to this SO, per ERPNext commit e3e6503076)
        var poRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseOrder, Guid>>();
        var poQuery = await poRepo.GetQueryableAsync();
        var pos = poQuery.Where(po => po.InterCompanySalesOrderId == id)
            .Select(po => new { po.Id, po.OrderNumber, po.Status, po.GrandTotal, po.ExchangeRate, po.OrderDate })
            .ToList()
            .Select(po => new ConnectionDocumentDto
            {
                Id = po.Id, DocumentNumber = po.OrderNumber, Status = po.Status.ToString(),
                Amount = ToBaseAmount(po.GrandTotal, po.ExchangeRate), Date = po.OrderDate, Route = "/purchasing/orders/" + po.Id
            }).ToList();

        var refGroup = new ConnectionGroupDto { Label = "Reference", Items = new() };
        if (pos.Any())
            refGroup.Items.Add(new ConnectionItemDto { DocumentType = "Purchase Order", Count = pos.Count, Route = "/purchasing/orders", Documents = pos });

        var fulfillGroup = new ConnectionGroupDto { Label = "Fulfillment", Items = new() };
        if (dns.Any())
            fulfillGroup.Items.Add(new ConnectionItemDto { DocumentType = "Delivery Note", Count = dns.Count, Route = "/sales/delivery-notes", Documents = dns });
        if (pickLists.Any())
            fulfillGroup.Items.Add(new ConnectionItemDto { DocumentType = "Pick List", Count = pickLists.Count, Route = "/inventory/pick-lists", Documents = pickLists });
        if (maintenanceSchedules.Any())
            fulfillGroup.Items.Add(new ConnectionItemDto { DocumentType = "Maintenance Schedule", Count = maintenanceSchedules.Count, Route = "/maintenance/schedules", Documents = maintenanceSchedules });
        if (maintenanceVisits.Any())
            fulfillGroup.Items.Add(new ConnectionItemDto { DocumentType = "Maintenance Visit", Count = maintenanceVisits.Count, Route = "/maintenance/visits", Documents = maintenanceVisits });

        var billingGroup = new ConnectionGroupDto { Label = "Billing", Items = new() };
        if (sis.Any())
            billingGroup.Items.Add(new ConnectionItemDto { DocumentType = "Sales Invoice", Count = sis.Count, Route = "/sales/invoices", Documents = sis });

        var paymentGroup = new ConnectionGroupDto { Label = "Payment", Items = new() };
        if (payments.Any())
            paymentGroup.Items.Add(new ConnectionItemDto { DocumentType = "Payment Entry", Count = payments.Count, Route = "/accounting/payments", Documents = payments });

        var mfgGroup = new ConnectionGroupDto { Label = "Manufacturing", Items = new() };
        if (wos.Any())
            mfgGroup.Items.Add(new ConnectionItemDto { DocumentType = "Work Order", Count = wos.Count, Route = "/manufacturing/work-orders", Documents = wos });

        if (refGroup.Items.Any()) result.Groups.Add(refGroup);
        if (fulfillGroup.Items.Any()) result.Groups.Add(fulfillGroup);
        if (billingGroup.Items.Any()) result.Groups.Add(billingGroup);
        if (paymentGroup.Items.Any()) result.Groups.Add(paymentGroup);
        if (mfgGroup.Items.Any()) result.Groups.Add(mfgGroup);

        return result;
    }

    private async Task<DocumentConnectionsDto> GetPurchaseOrderConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();

        var prRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseReceipt, Guid>>();
        var prQuery = await prRepo.GetQueryableAsync();
        var receipts = prQuery.Where(pr => pr.PurchaseOrderId == id)
            .Select(pr => new ConnectionDocumentDto
            {
                Id = pr.Id, DocumentNumber = pr.ReceiptNumber, Status = pr.Status.ToString(),
                Date = pr.PostingDate, Route = "/purchasing/receipts/" + pr.Id
            }).ToList();

        // Linked Purchase Invoices (via PI items referencing this PO's items)
        var poRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseOrder, Guid>>();
        var po = await poRepo.GetAsync(id);
        var poItemIds = po.Items.Select(i => i.Id).ToList();

        var piRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseInvoice, Guid>>();
        var piQuery = await piRepo.GetQueryableAsync();
        var invoices = piQuery
            .Where(pi => pi.Items.Any(i => i.PurchaseOrderItemId.HasValue && poItemIds.Contains(i.PurchaseOrderItemId.Value)))
            .Select(pi => new { pi.Id, pi.InvoiceNumber, pi.Status, pi.GrandTotal, pi.ExchangeRate, pi.IssueDate })
            .ToList()
            .Select(pi => new ConnectionDocumentDto
            {
                Id = pi.Id, DocumentNumber = pi.InvoiceNumber, Status = pi.Status.ToString(),
                Amount = ToBaseAmount(pi.GrandTotal, pi.ExchangeRate), Date = pi.IssueDate, Route = "/purchasing/invoices/" + pi.Id
            }).ToList();

        var peRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PaymentEntry, Guid>>();
        var peQuery = await peRepo.GetQueryableAsync();
        var payments = peQuery
            .Where(pe => pe.AgainstOrderId == id && pe.AgainstOrderType == "PurchaseOrder")
            .Select(pe => new { pe.Id, pe.PaymentNumber, pe.Status, pe.PaidAmount, pe.SourceExchangeRate, pe.TargetExchangeRate, pe.ExchangeRate, pe.PostingDate })
            .ToList()
            .Select(pe => new ConnectionDocumentDto
            {
                Id = pe.Id, DocumentNumber = pe.PaymentNumber, Status = pe.Status.ToString(),
                Amount = ToBasePaymentAmount(pe.PaidAmount, pe.SourceExchangeRate, pe.TargetExchangeRate, pe.ExchangeRate), Date = pe.PostingDate, Route = "/accounting/payments/" + pe.Id
            }).ToList();

        // Source Supplier Quotation
        var sqConnections = new List<ConnectionDocumentDto>();
        if (po.SupplierQuotationId.HasValue)
        {
            var sqRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SupplierQuotation, Guid>>();
            var sq = await sqRepo.FindAsync(po.SupplierQuotationId.Value);
            if (sq != null)
                sqConnections.Add(new ConnectionDocumentDto
                {
                    Id = sq.Id, DocumentNumber = sq.QuotationNumber, Status = sq.Status.ToString(),
                    Route = "/purchasing/supplier-quotations/" + sq.Id
                });
        }

        // Source Sales Order (inter-company transaction)
        var soConnections = new List<ConnectionDocumentDto>();
        if (po.InterCompanySalesOrderId.HasValue)
        {
            var soRepoForPo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrder, Guid>>();
            var linkedSo = await soRepoForPo.FindAsync(po.InterCompanySalesOrderId.Value);
            if (linkedSo != null)
                soConnections.Add(new ConnectionDocumentDto
                {
                    Id = linkedSo.Id, DocumentNumber = linkedSo.OrderNumber, Status = linkedSo.Status.ToString(),
                    Amount = ToBaseAmount(linkedSo.GrandTotal, linkedSo.ExchangeRate), Date = linkedSo.OrderDate, Route = "/sales/orders/" + linkedSo.Id
                });
        }

        var receivingGroup = new ConnectionGroupDto { Label = "Receiving", Items = new() };
        if (receipts.Any())
            receivingGroup.Items.Add(new ConnectionItemDto { DocumentType = "Purchase Receipt", Count = receipts.Count, Route = "/purchasing/receipts", Documents = receipts });

        var billingGroup = new ConnectionGroupDto { Label = "Billing", Items = new() };
        if (invoices.Any())
            billingGroup.Items.Add(new ConnectionItemDto { DocumentType = "Purchase Invoice", Count = invoices.Count, Route = "/purchasing/invoices", Documents = invoices });

        var paymentGroup = new ConnectionGroupDto { Label = "Payment", Items = new() };
        if (payments.Any())
            paymentGroup.Items.Add(new ConnectionItemDto { DocumentType = "Payment Entry", Count = payments.Count, Route = "/accounting/payments", Documents = payments });

        var refGroup = new ConnectionGroupDto { Label = "Reference", Items = new() };
        if (sqConnections.Any())
            refGroup.Items.Add(new ConnectionItemDto { DocumentType = "Supplier Quotation", Count = sqConnections.Count, Route = "/purchasing/supplier-quotations", Documents = sqConnections });
        if (soConnections.Any())
            refGroup.Items.Add(new ConnectionItemDto { DocumentType = "Sales Order", Count = soConnections.Count, Route = "/sales/orders", Documents = soConnections });

        if (refGroup.Items.Any()) result.Groups.Add(refGroup);
        if (receivingGroup.Items.Any()) result.Groups.Add(receivingGroup);
        if (billingGroup.Items.Any()) result.Groups.Add(billingGroup);
        if (paymentGroup.Items.Any()) result.Groups.Add(paymentGroup);

        return result;
    }

    private async Task<DocumentConnectionsDto> GetDeliveryNoteConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();

        // Source SO
        var dnRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<DeliveryNote, Guid>>();
        var dn = await dnRepo.GetAsync(id);

        // Linked SI — matched by this DN's own item ids, same pattern as GetPurchaseOrderConnectionsAsync.
        var dnItemIds = dn.Items.Select(i => i.Id).ToList();
        var siRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesInvoice, Guid>>();
        var siQuery = await siRepo.GetQueryableAsync();
        var invoices = siQuery
            .Where(si => si.Items.Any(i => i.DeliveryNoteItemId.HasValue && dnItemIds.Contains(i.DeliveryNoteItemId.Value)))
            .Select(si => new { si.Id, si.InvoiceNumber, si.Status, si.GrandTotal, si.ExchangeRate, si.IssueDate })
            .ToList()
            .Select(si => new ConnectionDocumentDto
            {
                Id = si.Id, DocumentNumber = si.InvoiceNumber, Status = si.Status.ToString(),
                Amount = ToBaseAmount(si.GrandTotal, si.ExchangeRate), Date = si.IssueDate, Route = "/sales/invoices/" + si.Id
            }).ToList();

        var soConnections = new List<ConnectionDocumentDto>();
        if (dn.SalesOrderId.HasValue)
        {
            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrder, Guid>>();
            var so = await soRepo.FindAsync(dn.SalesOrderId.Value);
            if (so != null)
                soConnections.Add(new ConnectionDocumentDto
                {
                    Id = so.Id, DocumentNumber = so.OrderNumber, Status = so.Status.ToString(),
                    Amount = ToBaseAmount(so.GrandTotal, so.ExchangeRate), Date = so.OrderDate, Route = "/sales/orders/" + so.Id
                });
        }

        var billingGroup = new ConnectionGroupDto { Label = "Billing", Items = new() };
        if (invoices.Any())
            billingGroup.Items.Add(new ConnectionItemDto { DocumentType = "Sales Invoice", Count = invoices.Count, Route = "/sales/invoices", Documents = invoices });

        var refGroup = new ConnectionGroupDto { Label = "Reference", Items = new() };
        if (soConnections.Any())
            refGroup.Items.Add(new ConnectionItemDto { DocumentType = "Sales Order", Count = soConnections.Count, Route = "/sales/orders", Documents = soConnections });

        // Quality Inspections against this DN
        var qiRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<QualityInspection, Guid>>();
        var qiQuery = await qiRepo.GetQueryableAsync();
        var inspections = qiQuery.Where(qi => qi.ReferenceType == "DeliveryNote" && qi.ReferenceId == id)
            .Select(qi => new ConnectionDocumentDto
            {
                Id = qi.Id, DocumentNumber = qi.InspectionNumber, Status = qi.DocStatus.ToString(),
                Date = qi.InspectionDate, Route = "/inventory/quality-inspections/" + qi.Id
            }).ToList();

        // Packing Slips
        var psRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PackingSlip, Guid>>();
        var psQuery = await psRepo.GetQueryableAsync();
        var packingSlips = psQuery.Where(ps => ps.DeliveryNoteId == id)
            .Select(ps => new ConnectionDocumentDto
            {
                Id = ps.Id, DocumentNumber = "Cases " + ps.FromCaseNo + "-" + ps.ToCaseNo,
                Route = "/sales/packing-slips/" + ps.Id
            }).ToList();

        // Shipments (many-to-many via ShipmentDeliveryNote)
        var shipRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Shipment, Guid>>();
        var shipQuery = await shipRepo.GetQueryableAsync();
        var shipments = shipQuery.Where(sh => sh.DeliveryNotes.Any(dnl => dnl.DeliveryNoteId == id))
            .Select(sh => new ConnectionDocumentDto
            {
                Id = sh.Id, DocumentNumber = sh.ShipmentNumber, Status = sh.Status.ToString(),
                Route = "/sales/shipments/" + sh.Id
            }).ToList();

        var otherGroup = new ConnectionGroupDto { Label = "Other", Items = new() };
        if (inspections.Any())
            otherGroup.Items.Add(new ConnectionItemDto { DocumentType = "Quality Inspection", Count = inspections.Count, Route = "/inventory/quality-inspections", Documents = inspections });
        if (packingSlips.Any())
            otherGroup.Items.Add(new ConnectionItemDto { DocumentType = "Packing Slip", Count = packingSlips.Count, Route = "/sales/packing-slips", Documents = packingSlips });
        if (shipments.Any())
            otherGroup.Items.Add(new ConnectionItemDto { DocumentType = "Shipment", Count = shipments.Count, Route = "/sales/shipments", Documents = shipments });

        if (refGroup.Items.Any()) result.Groups.Add(refGroup);
        if (billingGroup.Items.Any()) result.Groups.Add(billingGroup);
        if (otherGroup.Items.Any()) result.Groups.Add(otherGroup);

        return result;
    }

    private async Task<DocumentConnectionsDto> GetPurchaseReceiptConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();

        var prRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseReceipt, Guid>>();
        var pr = await prRepo.GetAsync(id);
        var poConnections = new List<ConnectionDocumentDto>();
        if (pr.PurchaseOrderId.HasValue)
        {
            var poRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseOrder, Guid>>();
            var po = await poRepo.FindAsync(pr.PurchaseOrderId.Value);
            if (po != null)
                poConnections.Add(new ConnectionDocumentDto
                {
                    Id = po.Id, DocumentNumber = po.OrderNumber, Status = po.Status.ToString(),
                    Amount = ToBaseAmount(po.GrandTotal, po.ExchangeRate), Date = po.OrderDate, Route = "/purchasing/orders/" + po.Id
                });
        }

        // Linked Purchase Invoices: the ones billing this receipt, and the ones it was made from —
        // reverse of the lookup GetPurchaseInvoiceConnectionsAsync does the other way around.
        var prItemIds = pr.Items.Select(i => i.Id).ToList();
        var receivedPiItemIds = pr.Items.Where(i => i.PurchaseInvoiceItemId.HasValue)
            .Select(i => i.PurchaseInvoiceItemId!.Value).Distinct().ToList();
        var piRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseInvoice, Guid>>();
        var piQuery = await piRepo.GetQueryableAsync();
        var invoices = piQuery
            .Where(pi => pi.Items.Any(i => receivedPiItemIds.Contains(i.Id)
                || (i.PurchaseReceiptItemId.HasValue && prItemIds.Contains(i.PurchaseReceiptItemId.Value))))
            .Select(pi => new { pi.Id, pi.InvoiceNumber, pi.Status, pi.GrandTotal, pi.ExchangeRate, pi.IssueDate })
            .ToList()
            .Select(pi => new ConnectionDocumentDto
            {
                Id = pi.Id, DocumentNumber = pi.InvoiceNumber, Status = pi.Status.ToString(),
                Amount = ToBaseAmount(pi.GrandTotal, pi.ExchangeRate), Date = pi.IssueDate, Route = "/purchasing/invoices/" + pi.Id
            }).ToList();

        // Quality Inspections against this PR
        var qiRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<QualityInspection, Guid>>();
        var qiQuery = await qiRepo.GetQueryableAsync();
        var inspections = qiQuery.Where(qi => qi.ReferenceType == "PurchaseReceipt" && qi.ReferenceId == id)
            .Select(qi => new ConnectionDocumentDto
            {
                Id = qi.Id, DocumentNumber = qi.InspectionNumber, Status = qi.DocStatus.ToString(),
                Date = qi.InspectionDate, Route = "/inventory/quality-inspections/" + qi.Id
            }).ToList();

        // Landed Cost Vouchers that allocated charges to this PR
        var lciRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<LandedCostItem, Guid>>();
        var lciQuery = await lciRepo.GetQueryableAsync();
        var lcvIds = lciQuery.Where(lci => lci.ReceiptType == "PurchaseReceipt" && lci.ReceiptId == id)
            .Select(lci => lci.LandedCostVoucherId).Distinct().ToList();

        var lcvConnections = new List<ConnectionDocumentDto>();
        if (lcvIds.Any())
        {
            var lcvRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<LandedCostVoucher, Guid>>();
            var lcvQuery = await lcvRepo.GetQueryableAsync();
            lcvConnections = lcvQuery.Where(lcv => lcvIds.Contains(lcv.Id))
                .Select(lcv => new ConnectionDocumentDto
                {
                    Id = lcv.Id, DocumentNumber = lcv.VoucherNumber, Status = lcv.Status.ToString(),
                    Date = lcv.PostingDate, Route = "/inventory/landed-costs/" + lcv.Id
                }).ToList();
        }

        var refGroup = new ConnectionGroupDto { Label = "Reference", Items = new() };
        if (poConnections.Any())
            refGroup.Items.Add(new ConnectionItemDto { DocumentType = "Purchase Order", Count = poConnections.Count, Route = "/purchasing/orders", Documents = poConnections });

        var billingGroup = new ConnectionGroupDto { Label = "Billing", Items = new() };
        if (invoices.Any())
            billingGroup.Items.Add(new ConnectionItemDto { DocumentType = "Purchase Invoice", Count = invoices.Count, Route = "/purchasing/invoices", Documents = invoices });

        var otherGroup = new ConnectionGroupDto { Label = "Other", Items = new() };
        if (inspections.Any())
            otherGroup.Items.Add(new ConnectionItemDto { DocumentType = "Quality Inspection", Count = inspections.Count, Route = "/inventory/quality-inspections", Documents = inspections });
        if (lcvConnections.Any())
            otherGroup.Items.Add(new ConnectionItemDto { DocumentType = "Landed Cost Voucher", Count = lcvConnections.Count, Route = "/inventory/landed-costs", Documents = lcvConnections });

        if (refGroup.Items.Any()) result.Groups.Add(refGroup);
        if (billingGroup.Items.Any()) result.Groups.Add(billingGroup);
        if (otherGroup.Items.Any()) result.Groups.Add(otherGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetPaymentEntryConnectionsAsync(Guid id)
    {
        // Per ERPNext PR #62486 / commit d21ffbde86 (payment_entry_dashboard.py):
        // Expose Journal Entries (including Exchange Gain/Loss JEs and GL postings) referencing this Payment Entry.
        var result = new DocumentConnectionsDto();
        var jeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JournalEntry, Guid>>();
        var jeQuery = await jeRepo.WithDetailsAsync(j => j.Lines);

        var journals = jeQuery
            .Where(j => (j.ReferenceType == "PaymentEntry" && j.ReferenceId == id)
                     || j.Lines.Any(l => l.AgainstVoucherType == "PaymentEntry" && l.AgainstVoucherId == id))
            .OrderByDescending(j => j.PostingDate)
            .Select(j => new ConnectionDocumentDto
            {
                Id = j.Id,
                DocumentNumber = j.EntryNumber ?? string.Empty,
                Status = j.Status.ToString(),
                Amount = j.TotalDebit,
                Date = j.PostingDate,
                Route = "/accounting/journal-entries/" + j.Id
            })
            .ToList();

        if (journals.Any())
        {
            result.Groups.Add(new ConnectionGroupDto
            {
                Label = "Accounting",
                Items = new()
                {
                    new ConnectionItemDto
                    {
                        DocumentType = "Journal Entry",
                        Count = journals.Count,
                        Route = "/accounting/journal-entries",
                        Documents = journals
                    }
                }
            });
        }

        return result;
    }

    private async Task<DocumentConnectionsDto> GetStockEntryConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();

        var seRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockEntry, Guid>>();
        var se = await seRepo.GetAsync(id);

        if (se.WorkOrderId.HasValue)
        {
            var woRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<WorkOrder, Guid>>();
            var wo = await woRepo.FindAsync(se.WorkOrderId.Value);
            if (wo != null)
            {
                var refGroup = new ConnectionGroupDto
                {
                    Label = "Reference",
                    Items = new()
                    {
                        new ConnectionItemDto
                        {
                            DocumentType = "Work Order", Count = 1, Route = "/manufacturing/work-orders",
                            Documents = new()
                            {
                                new ConnectionDocumentDto
                                {
                                    Id = wo.Id, DocumentNumber = wo.WorkOrderNumber, Status = wo.Status.ToString(),
                                    Date = wo.PlannedStartDate, Route = "/manufacturing/work-orders/" + wo.Id
                                }
                            }
                        }
                    }
                };
                result.Groups.Add(refGroup);
            }
        }

        return result;
    }

    private async Task<DocumentConnectionsDto> GetWorkOrderConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();

        // Stock Entries linked to this WO
        var seRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockEntry, Guid>>();
        var seQuery = await seRepo.GetQueryableAsync();
        var ses = seQuery.Where(se => se.WorkOrderId == id)
            .Select(se => new ConnectionDocumentDto
            {
                Id = se.Id, DocumentNumber = se.EntryNumber, Status = se.Status.ToString(),
                Date = se.PostingDate, Route = "/inventory/stock-entries/" + se.Id
            }).ToList();

        // Job Cards
        var jcRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JobCard, Guid>>();
        var jcQuery = await jcRepo.GetQueryableAsync();
        var jcs = jcQuery.Where(jc => jc.WorkOrderId == id)
            .Select(jc => new ConnectionDocumentDto
            {
                Id = jc.Id, DocumentNumber = jc.SequenceId.ToString(), Status = jc.Status.ToString(),
                Route = "/manufacturing/job-cards/" + jc.Id
            }).ToList();

        var prodGroup = new ConnectionGroupDto { Label = "Production", Items = new() };
        if (ses.Any())
            prodGroup.Items.Add(new ConnectionItemDto { DocumentType = "Stock Entry", Count = ses.Count, Route = "/inventory/stock-entries", Documents = ses });
        if (jcs.Any())
            prodGroup.Items.Add(new ConnectionItemDto { DocumentType = "Job Card", Count = jcs.Count, Route = "/manufacturing/job-cards", Documents = jcs });

        if (prodGroup.Items.Any()) result.Groups.Add(prodGroup);

        // Source SO
        var woRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<WorkOrder, Guid>>();
        var wo = await woRepo.GetAsync(id);
        if (wo.SalesOrderId.HasValue)
        {
            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrder, Guid>>();
            var so = await soRepo.FindAsync(wo.SalesOrderId.Value);
            if (so != null)
            {
                var refGroup = new ConnectionGroupDto
                {
                    Label = "Reference",
                    Items = new()
                    {
                        new ConnectionItemDto
                        {
                            DocumentType = "Sales Order", Count = 1, Route = "/sales/orders",
                            Documents = new()
                            {
                                new ConnectionDocumentDto
                                {
                                    Id = so.Id, DocumentNumber = so.OrderNumber, Status = so.Status.ToString(),
                                    Amount = ToBaseAmount(so.GrandTotal, so.ExchangeRate), Date = so.OrderDate, Route = "/sales/orders/" + so.Id
                                }
                            }
                        }
                    }
                };
                result.Groups.Add(refGroup);
            }
        }

        return result;
    }

    private async Task<DocumentConnectionsDto> GetQuotationConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();

        var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrder, Guid>>();
        var soQuery = await soRepo.GetQueryableAsync();
        var orders = soQuery.Where(so => so.QuotationId == id)
            .Select(so => new { so.Id, so.OrderNumber, so.Status, so.GrandTotal, so.ExchangeRate, so.OrderDate })
            .ToList()
            .Select(so => new ConnectionDocumentDto
            {
                Id = so.Id, DocumentNumber = so.OrderNumber, Status = so.Status.ToString(),
                Amount = ToBaseAmount(so.GrandTotal, so.ExchangeRate), Date = so.OrderDate, Route = "/sales/orders/" + so.Id
            }).ToList();

        var conversionGroup = new ConnectionGroupDto { Label = "Conversion", Items = new() };
        if (orders.Any())
            conversionGroup.Items.Add(new ConnectionItemDto { DocumentType = "Sales Order", Count = orders.Count, Route = "/sales/orders", Documents = orders });

        if (conversionGroup.Items.Any()) result.Groups.Add(conversionGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetCustomerConnectionsAsync(Guid customerId)
    {
        var result = new DocumentConnectionsDto();

        // Pre Sales
        var preSalesGroup = new ConnectionGroupDto { Label = "Pre Sales", Items = new() };
        var oppRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<CRM.Entities.Opportunity, Guid>>();
        var oppQuery = await oppRepo.GetQueryableAsync();
        var opps = oppQuery.Where(o => o.CustomerId == customerId)
            .Select(o => new { o.Id, o.OpportunityNumber, o.Status, o.OpportunityAmount, o.ConversionRate, o.CreationTime })
            .ToList()
            .Select(o => new ConnectionDocumentDto
            {
                Id = o.Id,
                DocumentNumber = o.OpportunityNumber,
                Status = o.Status.ToString(),
                Amount = ToBaseAmount(o.OpportunityAmount, o.ConversionRate),
                Date = o.CreationTime,
                Route = "/crm/opportunities/" + o.Id
            }).ToList();
        if (opps.Any()) preSalesGroup.Items.Add(new ConnectionItemDto { DocumentType = "Opportunity", Count = opps.Count, Route = "/crm/opportunities", Documents = opps });

        var qRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Quotation, Guid>>();
        var qQuery = await qRepo.GetQueryableAsync();
        var quotes = qQuery.Where(q => q.CustomerId == customerId)
            .Select(q => new ConnectionDocumentDto
            {
                Id = q.Id,
                DocumentNumber = q.QuotationNumber,
                Status = q.Status.ToString(),
                Amount = q.GrandTotal,
                Date = q.IssueDate,
                Route = "/sales/quotations/" + q.Id
            }).ToList();
        if (quotes.Any()) preSalesGroup.Items.Add(new ConnectionItemDto { DocumentType = "Quotation", Count = quotes.Count, Route = "/sales/quotations", Documents = quotes });
        if (preSalesGroup.Items.Any()) result.Groups.Add(preSalesGroup);

        // Orders
        var ordersGroup = new ConnectionGroupDto { Label = "Orders", Items = new() };
        var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrder, Guid>>();
        var soQuery = await soRepo.GetQueryableAsync();
        var sos = soQuery.Where(s => s.CustomerId == customerId)
            .Select(s => new { s.Id, s.OrderNumber, s.Status, s.GrandTotal, s.ExchangeRate, s.OrderDate })
            .ToList()
            .Select(s => new ConnectionDocumentDto
            {
                Id = s.Id,
                DocumentNumber = s.OrderNumber,
                Status = s.Status.ToString(),
                Amount = ToBaseAmount(s.GrandTotal, s.ExchangeRate),
                Date = s.OrderDate,
                Route = "/sales/orders/" + s.Id
            }).ToList();
        if (sos.Any()) ordersGroup.Items.Add(new ConnectionItemDto { DocumentType = "SalesOrder", Count = sos.Count, Route = "/sales/orders", Documents = sos });

        var dnRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<DeliveryNote, Guid>>();
        var dnQuery = await dnRepo.GetQueryableAsync();
        var dns = dnQuery.Where(d => d.CustomerId == customerId)
            .Select(d => new ConnectionDocumentDto
            {
                Id = d.Id,
                DocumentNumber = d.DeliveryNumber,
                Status = d.Status.ToString(),
                Date = d.PostingDate,
                Route = "/sales/deliveries/" + d.Id
            }).ToList();
        if (dns.Any()) ordersGroup.Items.Add(new ConnectionItemDto { DocumentType = "DeliveryNote", Count = dns.Count, Route = "/sales/deliveries", Documents = dns });

        var siRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesInvoice, Guid>>();
        var siQuery = await siRepo.GetQueryableAsync();
        var sis = siQuery.Where(s => s.CustomerId == customerId)
            .Select(s => new { s.Id, s.InvoiceNumber, s.Status, s.GrandTotal, s.ExchangeRate, s.IssueDate })
            .ToList()
            .Select(s => new ConnectionDocumentDto
            {
                Id = s.Id,
                DocumentNumber = s.InvoiceNumber,
                Status = s.Status.ToString(),
                Amount = ToBaseAmount(s.GrandTotal, s.ExchangeRate),
                Date = s.IssueDate,
                Route = "/sales/invoices/" + s.Id
            }).ToList();
        if (sis.Any()) ordersGroup.Items.Add(new ConnectionItemDto { DocumentType = "SalesInvoice", Count = sis.Count, Route = "/sales/invoices", Documents = sis });
        if (ordersGroup.Items.Any()) result.Groups.Add(ordersGroup);

        // Payments
        var paymentsGroup = new ConnectionGroupDto { Label = "Payments", Items = new() };
        var peRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PaymentEntry, Guid>>();
        var peQuery = await peRepo.GetQueryableAsync();
        var pes = peQuery.Where(p => p.PartyType == "Customer" && p.PartyId == customerId)
            .Select(p => new { p.Id, p.PaymentNumber, p.Status, p.PaidAmount, p.SourceExchangeRate, p.TargetExchangeRate, p.ExchangeRate, p.PostingDate })
            .ToList()
            .Select(p => new ConnectionDocumentDto
            {
                Id = p.Id,
                DocumentNumber = p.PaymentNumber,
                Status = p.Status.ToString(),
                Amount = ToBasePaymentAmount(p.PaidAmount, p.SourceExchangeRate, p.TargetExchangeRate, p.ExchangeRate),
                Date = p.PostingDate,
                Route = "/accounting/payments/" + p.Id
            }).ToList();
        if (pes.Any()) paymentsGroup.Items.Add(new ConnectionItemDto { DocumentType = "PaymentEntry", Count = pes.Count, Route = "/accounting/payments", Documents = pes });

        // Dunning (Per ERPNext PR #46716 / commit 638d825d8c: add Dunning to customer dashboard)
        var dunRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Dunning, Guid>>();
        var dunQuery = await dunRepo.GetQueryableAsync();
        var duns = dunQuery.Where(d => d.CustomerId == customerId)
            .Select(d => new { d.Id, d.Status, d.GrandTotal, d.ConversionRate, d.PostingDate })
            .ToList()
            .Select(d => new ConnectionDocumentDto
            {
                Id = d.Id,
                Status = d.Status.ToString(),
                Amount = ToBaseAmount(d.GrandTotal, d.ConversionRate),
                Date = d.PostingDate,
                Route = "/sales/dunnings/" + d.Id
            }).ToList();
        if (duns.Any()) paymentsGroup.Items.Add(new ConnectionItemDto { DocumentType = "Dunning", Count = duns.Count, Route = "/sales/dunnings", Documents = duns });
        if (paymentsGroup.Items.Any()) result.Groups.Add(paymentsGroup);

        return result;
    }

    private async Task<DocumentConnectionsDto> GetSupplierScorecardConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var periodRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ScorecardPeriod, Guid>>();
        var periodQuery = await periodRepo.GetQueryableAsync();
        var periods = periodQuery.Where(p => p.SupplierScorecardId == id)
            .OrderByDescending(p => p.StartDate)
            .Select(p => new ConnectionDocumentDto
            {
                Id = p.Id,
                DocumentNumber = p.StartDate.ToString("yyyy-MM-dd") + " - " + p.EndDate.ToString("yyyy-MM-dd"),
                Status = p.IsSubmitted ? "Submitted" : "Pending",
                Amount = p.TotalScore,
                Date = p.StartDate,
                Route = "/purchasing/supplier-scorecards/" + id
            }).ToList();

        if (periods.Any())
        {
            var scorecardsGroup = new ConnectionGroupDto { Label = "Scorecards", Items = new() };
            scorecardsGroup.Items.Add(new ConnectionItemDto
            {
                DocumentType = "Supplier Scorecard Period",
                Count = periods.Count,
                Route = "/purchasing/supplier-scorecards/" + id,
                Documents = periods
            });
            result.Groups.Add(scorecardsGroup);
        }

        return result;
    }

    private async Task<DocumentConnectionsDto> GetSupplierConnectionsAsync(Guid supplierId)
    {
        var result = new DocumentConnectionsDto();

        // Procurement: RFQ, Supplier Quotation
        var procGroup = new ConnectionGroupDto { Label = "Procurement", Items = new() };
        var rfqRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<RequestForQuotation, Guid>>();
        var rfqSupplierRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<RfqSupplier, Guid>>();
        var rfqSupplierQuery = await rfqSupplierRepo.GetQueryableAsync();
        var rfqIds = rfqSupplierQuery.Where(s => s.SupplierId == supplierId).Select(s => s.RequestForQuotationId).Distinct().ToList();

        if (rfqIds.Any())
        {
            var rfqQuery = await rfqRepo.GetQueryableAsync();
            var rfqs = rfqQuery.Where(r => rfqIds.Contains(r.Id))
                .Select(r => new ConnectionDocumentDto
                {
                    Id = r.Id,
                    DocumentNumber = r.RfqNumber,
                    Status = r.Status.ToString(),
                    Date = r.TransactionDate,
                    Route = "/purchasing/rfq/" + r.Id
                }).ToList();
            if (rfqs.Any()) procGroup.Items.Add(new ConnectionItemDto { DocumentType = "Request for Quotation", Count = rfqs.Count, Route = "/purchasing/rfq", Documents = rfqs });
        }

        var sqRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SupplierQuotation, Guid>>();
        var sqQuery = await sqRepo.GetQueryableAsync();
        var sqs = sqQuery.Where(s => s.SupplierId == supplierId)
            .Select(s => new { s.Id, s.QuotationNumber, s.Status, s.GrandTotal, s.ExchangeRate, s.TransactionDate })
            .ToList()
            .Select(s => new ConnectionDocumentDto
            {
                Id = s.Id,
                DocumentNumber = s.QuotationNumber,
                Status = s.Status.ToString(),
                Amount = ToBaseAmount(s.GrandTotal, s.ExchangeRate),
                Date = s.TransactionDate,
                Route = "/purchasing/supplier-quotations/" + s.Id
            }).ToList();
        if (sqs.Any()) procGroup.Items.Add(new ConnectionItemDto { DocumentType = "Supplier Quotation", Count = sqs.Count, Route = "/purchasing/supplier-quotations", Documents = sqs });
        if (procGroup.Items.Any()) result.Groups.Add(procGroup);

        // Orders: Purchase Order, Purchase Receipt, Purchase Invoice
        var ordersGroup = new ConnectionGroupDto { Label = "Orders", Items = new() };
        var poRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseOrder, Guid>>();
        var poQuery = await poRepo.GetQueryableAsync();
        var pos = poQuery.Where(p => p.SupplierId == supplierId)
            .Select(p => new { p.Id, p.OrderNumber, p.Status, p.GrandTotal, p.ExchangeRate, p.OrderDate })
            .ToList()
            .Select(p => new ConnectionDocumentDto
            {
                Id = p.Id,
                DocumentNumber = p.OrderNumber,
                Status = p.Status.ToString(),
                Amount = ToBaseAmount(p.GrandTotal, p.ExchangeRate),
                Date = p.OrderDate,
                Route = "/purchasing/orders/" + p.Id
            }).ToList();
        if (pos.Any()) ordersGroup.Items.Add(new ConnectionItemDto { DocumentType = "Purchase Order", Count = pos.Count, Route = "/purchasing/orders", Documents = pos });

        var prRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseReceipt, Guid>>();
        var prQuery = await prRepo.GetQueryableAsync();
        var prs = prQuery.Where(p => p.SupplierId == supplierId)
            .Select(p => new { p.Id, p.ReceiptNumber, p.Status, p.GrandTotal, p.ExchangeRate, p.PostingDate })
            .ToList()
            .Select(p => new ConnectionDocumentDto
            {
                Id = p.Id,
                DocumentNumber = p.ReceiptNumber,
                Status = p.Status.ToString(),
                Amount = ToBaseAmount(p.GrandTotal, p.ExchangeRate),
                Date = p.PostingDate,
                Route = "/purchasing/receipts/" + p.Id
            }).ToList();
        if (prs.Any()) ordersGroup.Items.Add(new ConnectionItemDto { DocumentType = "Purchase Receipt", Count = prs.Count, Route = "/purchasing/receipts", Documents = prs });

        var piRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseInvoice, Guid>>();
        var piQuery = await piRepo.GetQueryableAsync();
        var pis = piQuery.Where(p => p.SupplierId == supplierId)
            .Select(p => new { p.Id, p.InvoiceNumber, p.Status, p.GrandTotal, p.ExchangeRate, p.IssueDate })
            .ToList()
            .Select(p => new ConnectionDocumentDto
            {
                Id = p.Id,
                DocumentNumber = p.InvoiceNumber,
                Status = p.Status.ToString(),
                Amount = ToBaseAmount(p.GrandTotal, p.ExchangeRate),
                Date = p.IssueDate,
                Route = "/purchasing/invoices/" + p.Id
            }).ToList();
        if (pis.Any()) ordersGroup.Items.Add(new ConnectionItemDto { DocumentType = "Purchase Invoice", Count = pis.Count, Route = "/purchasing/invoices", Documents = pis });
        if (ordersGroup.Items.Any()) result.Groups.Add(ordersGroup);

        // Payments: Payment Entry
        var paymentsGroup = new ConnectionGroupDto { Label = "Payments", Items = new() };
        var peRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PaymentEntry, Guid>>();
        var peQuery = await peRepo.GetQueryableAsync();
        var pes = peQuery.Where(p => p.PartyType == "Supplier" && p.PartyId == supplierId)
            .Select(p => new { p.Id, p.PaymentNumber, p.Status, p.PaidAmount, p.SourceExchangeRate, p.TargetExchangeRate, p.ExchangeRate, p.PostingDate })
            .ToList()
            .Select(p => new ConnectionDocumentDto
            {
                Id = p.Id,
                DocumentNumber = p.PaymentNumber,
                Status = p.Status.ToString(),
                Amount = ToBasePaymentAmount(p.PaidAmount, p.SourceExchangeRate, p.TargetExchangeRate, p.ExchangeRate),
                Date = p.PostingDate,
                Route = "/accounting/payments/" + p.Id
            }).ToList();
        if (pes.Any()) paymentsGroup.Items.Add(new ConnectionItemDto { DocumentType = "Payment Entry", Count = pes.Count, Route = "/accounting/payments", Documents = pes });
        if (paymentsGroup.Items.Any()) result.Groups.Add(paymentsGroup);

        // Evaluation: Supplier Scorecard
        var evalGroup = new ConnectionGroupDto { Label = "Evaluation", Items = new() };
        var scRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SupplierScorecard, Guid>>();
        var scQuery = await scRepo.GetQueryableAsync();
        var scs = scQuery.Where(s => s.SupplierId == supplierId)
            .Select(s => new ConnectionDocumentDto
            {
                Id = s.Id,
                DocumentNumber = s.CurrentStanding ?? "Scorecard",
                Amount = s.Score,
                Route = "/purchasing/supplier-scorecards/" + s.Id
            }).ToList();
        if (scs.Any()) evalGroup.Items.Add(new ConnectionItemDto { DocumentType = "Supplier Scorecard", Count = scs.Count, Route = "/purchasing/supplier-scorecards", Documents = scs });
        if (evalGroup.Items.Any()) result.Groups.Add(evalGroup);

        return result;
    }

    private async Task<DocumentConnectionsDto> GetMaterialRequestConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var mrRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MaterialRequest, Guid>>();
        var mr = await mrRepo.GetAsync(id);
        var mrItemIds = mr.Items.Select(i => i.Id).ToList();

        // Procurement: RFQ, Supplier Quotation, Purchase Order
        var procGroup = new ConnectionGroupDto { Label = "Procurement", Items = new() };

        if (mrItemIds.Any())
        {
            var rfqItemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<RfqItem, Guid>>();
            var rfqItemQuery = await rfqItemRepo.GetQueryableAsync();
            var rfqIds = rfqItemQuery.Where(i => i.MaterialRequestItemId.HasValue && mrItemIds.Contains(i.MaterialRequestItemId.Value))
                .Select(i => i.RequestForQuotationId).Distinct().ToList();

            if (rfqIds.Any())
            {
                var rfqRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<RequestForQuotation, Guid>>();
                var rfqQuery = await rfqRepo.GetQueryableAsync();
                var rfqs = rfqQuery.Where(r => rfqIds.Contains(r.Id))
                    .Select(r => new ConnectionDocumentDto
                    {
                        Id = r.Id, DocumentNumber = r.RfqNumber, Status = r.Status.ToString(), Date = r.TransactionDate, Route = "/purchasing/rfq/" + r.Id
                    }).ToList();
                if (rfqs.Any()) procGroup.Items.Add(new ConnectionItemDto { DocumentType = "Request for Quotation", Count = rfqs.Count, Route = "/purchasing/rfq", Documents = rfqs });
            }

            var sqItemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SupplierQuotationItem, Guid>>();
            var sqItemQuery = await sqItemRepo.GetQueryableAsync();
            var sqIds = sqItemQuery.Where(i => i.MaterialRequestItemId.HasValue && mrItemIds.Contains(i.MaterialRequestItemId.Value))
                .Select(i => i.SupplierQuotationId).Distinct().ToList();

            if (sqIds.Any())
            {
                var sqRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SupplierQuotation, Guid>>();
                var sqQuery = await sqRepo.GetQueryableAsync();
                var sqs = sqQuery.Where(s => sqIds.Contains(s.Id))
                    .Select(s => new { s.Id, s.QuotationNumber, s.Status, s.GrandTotal, s.ExchangeRate, s.TransactionDate })
                    .ToList()
                    .Select(s => new ConnectionDocumentDto
                    {
                        Id = s.Id, DocumentNumber = s.QuotationNumber, Status = s.Status.ToString(), Amount = ToBaseAmount(s.GrandTotal, s.ExchangeRate), Date = s.TransactionDate, Route = "/purchasing/supplier-quotations/" + s.Id
                    }).ToList();
                if (sqs.Any()) procGroup.Items.Add(new ConnectionItemDto { DocumentType = "Supplier Quotation", Count = sqs.Count, Route = "/purchasing/supplier-quotations", Documents = sqs });
            }

            var poItemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseOrderItem, Guid>>();
            var poItemQuery = await poItemRepo.GetQueryableAsync();
            var poIds = poItemQuery.Where(i => i.MaterialRequestItemId.HasValue && mrItemIds.Contains(i.MaterialRequestItemId.Value))
                .Select(i => i.PurchaseOrderId).Distinct().ToList();

            if (poIds.Any())
            {
                var poRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseOrder, Guid>>();
                var poQuery = await poRepo.GetQueryableAsync();
                var pos = poQuery.Where(p => poIds.Contains(p.Id))
                    .Select(p => new { p.Id, p.OrderNumber, p.Status, p.GrandTotal, p.ExchangeRate, p.OrderDate })
                    .ToList()
                    .Select(p => new ConnectionDocumentDto
                    {
                        Id = p.Id, DocumentNumber = p.OrderNumber, Status = p.Status.ToString(), Amount = ToBaseAmount(p.GrandTotal, p.ExchangeRate), Date = p.OrderDate, Route = "/purchasing/orders/" + p.Id
                    }).ToList();
                if (pos.Any()) procGroup.Items.Add(new ConnectionItemDto { DocumentType = "Purchase Order", Count = pos.Count, Route = "/purchasing/orders", Documents = pos });
            }
        }
        if (procGroup.Items.Any()) result.Groups.Add(procGroup);

        // Manufacturing: Work Order
        if (mr.WorkOrderId.HasValue)
        {
            var woRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<WorkOrder, Guid>>();
            var wo = await woRepo.FindAsync(mr.WorkOrderId.Value);
            if (wo != null)
            {
                result.Groups.Add(new ConnectionGroupDto
                {
                    Label = "Manufacturing",
                    Items = new()
                    {
                        new ConnectionItemDto
                        {
                            DocumentType = "Work Order", Count = 1, Route = "/manufacturing/work-orders",
                            Documents = new()
                            {
                                new ConnectionDocumentDto
                                {
                                    Id = wo.Id, DocumentNumber = wo.WorkOrderNumber, Status = wo.Status.ToString(), Date = wo.PlannedStartDate, Route = "/manufacturing/work-orders/" + wo.Id
                                }
                            }
                        }
                    }
                });
            }
        }

        // Stock: Stock Entry
        if (mrItemIds.Any())
        {
            var seItemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockEntryItem, Guid>>();
            var seItemQuery = await seItemRepo.GetQueryableAsync();
            var seIds = seItemQuery.Where(i => i.MaterialRequestItemId.HasValue && mrItemIds.Contains(i.MaterialRequestItemId.Value))
                .Select(i => i.StockEntryId).Distinct().ToList();

            if (seIds.Any())
            {
                var seRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockEntry, Guid>>();
                var seQuery = await seRepo.GetQueryableAsync();
                var ses = seQuery.Where(s => seIds.Contains(s.Id))
                    .Select(s => new ConnectionDocumentDto
                    {
                        Id = s.Id, DocumentNumber = s.EntryNumber, Status = s.Status.ToString(), Date = s.PostingDate, Route = "/inventory/stock-entries/" + s.Id
                    }).ToList();
                if (ses.Any())
                {
                    result.Groups.Add(new ConnectionGroupDto
                    {
                        Label = "Stock",
                        Items = new() { new ConnectionItemDto { DocumentType = "Stock Entry", Count = ses.Count, Route = "/inventory/stock-entries", Documents = ses } }
                    });
                }
            }
        }

        return result;
    }

    private async Task<DocumentConnectionsDto> GetSupplierQuotationConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var sqRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SupplierQuotation, Guid>>();
        var sq = await sqRepo.GetAsync(id);
        var sqItemIds = sq.Items.Select(i => i.Id).ToList();

        // Orders: Purchase Order
        if (sqItemIds.Any())
        {
            var poItemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseOrderItem, Guid>>();
            var poItemQuery = await poItemRepo.GetQueryableAsync();
            var poIds = poItemQuery.Where(p => p.SupplierQuotationItemId.HasValue && sqItemIds.Contains(p.SupplierQuotationItemId.Value))
                .Select(p => p.PurchaseOrderId).Distinct().ToList();

            if (poIds.Any())
            {
                var poRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseOrder, Guid>>();
                var poQuery = await poRepo.GetQueryableAsync();
                var pos = poQuery.Where(p => poIds.Contains(p.Id))
                    .Select(p => new { p.Id, p.OrderNumber, p.Status, p.GrandTotal, p.ExchangeRate, p.OrderDate })
                    .ToList()
                    .Select(p => new ConnectionDocumentDto
                    {
                        Id = p.Id, DocumentNumber = p.OrderNumber, Status = p.Status.ToString(), Amount = ToBaseAmount(p.GrandTotal, p.ExchangeRate), Date = p.OrderDate, Route = "/purchasing/orders/" + p.Id
                    }).ToList();
                if (pos.Any())
                {
                    result.Groups.Add(new ConnectionGroupDto
                    {
                        Label = "Orders",
                        Items = new() { new ConnectionItemDto { DocumentType = "Purchase Order", Count = pos.Count, Route = "/purchasing/orders", Documents = pos } }
                    });
                }
            }
        }

        // Reference: RFQ
        if (sq.RequestForQuotationId.HasValue)
        {
            var rfqRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<RequestForQuotation, Guid>>();
            var rfq = await rfqRepo.FindAsync(sq.RequestForQuotationId.Value);
            if (rfq != null)
            {
                result.Groups.Add(new ConnectionGroupDto
                {
                    Label = "Reference",
                    Items = new()
                    {
                        new ConnectionItemDto
                        {
                            DocumentType = "Request for Quotation", Count = 1, Route = "/purchasing/rfq",
                            Documents = new()
                            {
                                new ConnectionDocumentDto
                                {
                                    Id = rfq.Id, DocumentNumber = rfq.RfqNumber, Status = rfq.Status.ToString(),
                                    Date = rfq.TransactionDate, Route = "/purchasing/rfq/" + rfq.Id
                                }
                            }
                        }
                    }
                });
            }
        }

        return result;
    }

    private async Task<DocumentConnectionsDto> GetProductionPlanConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var ppRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ProductionPlan, Guid>>();
        var plan = await ppRepo.GetAsync(id);

        // Manufacturing: Work Orders
        var woRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<WorkOrder, Guid>>();
        var woQuery = await woRepo.GetQueryableAsync();
        var planItemWoIds = plan.PlannedItems.Where(pi => pi.WorkOrderId.HasValue).Select(pi => pi.WorkOrderId!.Value).ToList();
        var wos = woQuery.Where(w => w.ProductionPlanId == id || planItemWoIds.Contains(w.Id))
            .Select(w => new ConnectionDocumentDto
            {
                Id = w.Id, DocumentNumber = w.WorkOrderNumber, Status = w.Status.ToString(), Date = w.PlannedStartDate, Route = "/manufacturing/work-orders/" + w.Id
            }).ToList();
        if (wos.Any())
        {
            result.Groups.Add(new ConnectionGroupDto
            {
                Label = "Manufacturing",
                Items = new() { new ConnectionItemDto { DocumentType = "Work Order", Count = wos.Count, Route = "/manufacturing/work-orders", Documents = wos } }
            });
        }

        // Stock: Material Requests
        var mrIds = plan.PlannedItems.Where(p => p.MaterialRequestId.HasValue).Select(p => p.MaterialRequestId!.Value).Distinct().ToList();
        if (mrIds.Any())
        {
            var mrRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MaterialRequest, Guid>>();
            var mrQuery = await mrRepo.GetQueryableAsync();
            var mrs = mrQuery.Where(m => mrIds.Contains(m.Id))
                .Select(m => new ConnectionDocumentDto
                {
                    Id = m.Id, DocumentNumber = m.RequestNumber, Status = m.Status.ToString(), Date = m.RequestDate, Route = "/purchasing/material-requests/" + m.Id
                }).ToList();
            if (mrs.Any())
            {
                result.Groups.Add(new ConnectionGroupDto
                {
                    Label = "Stock",
                    Items = new() { new ConnectionItemDto { DocumentType = "Material Request", Count = mrs.Count, Route = "/purchasing/material-requests", Documents = mrs } }
                });
            }
        }

        // Orders: Sales Orders
        var soIds = plan.PlannedItems.Where(p => p.SalesOrderId.HasValue).Select(p => p.SalesOrderId!.Value).Distinct().ToList();
        if (soIds.Any())
        {
            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrder, Guid>>();
            var soQuery = await soRepo.GetQueryableAsync();
            var sos = soQuery.Where(s => soIds.Contains(s.Id))
                .Select(s => new { s.Id, s.OrderNumber, s.Status, s.GrandTotal, s.ExchangeRate, s.OrderDate })
                .ToList()
                .Select(s => new ConnectionDocumentDto
                {
                    Id = s.Id, DocumentNumber = s.OrderNumber, Status = s.Status.ToString(), Amount = ToBaseAmount(s.GrandTotal, s.ExchangeRate), Date = s.OrderDate, Route = "/sales/orders/" + s.Id
                }).ToList();
            if (sos.Any())
            {
                result.Groups.Add(new ConnectionGroupDto
                {
                    Label = "Orders",
                    Items = new() { new ConnectionItemDto { DocumentType = "Sales Order", Count = sos.Count, Route = "/sales/orders", Documents = sos } }
                });
            }
        }

        return result;
    }

    private async Task<DocumentConnectionsDto> GetJobCardConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var jcRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JobCard, Guid>>();
        var jc = await jcRepo.GetAsync(id);

        // Manufacturing: Parent Work Order
        var woRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<WorkOrder, Guid>>();
        var wo = await woRepo.FindAsync(jc.WorkOrderId);
        if (wo != null)
        {
            result.Groups.Add(new ConnectionGroupDto
            {
                Label = "Manufacturing",
                Items = new()
                {
                    new ConnectionItemDto
                    {
                        DocumentType = "Work Order", Count = 1, Route = "/manufacturing/work-orders",
                        Documents = new()
                        {
                            new ConnectionDocumentDto
                            {
                                Id = wo.Id, DocumentNumber = wo.WorkOrderNumber, Status = wo.Status.ToString(), Date = wo.PlannedStartDate, Route = "/manufacturing/work-orders/" + wo.Id
                            }
                        }
                    }
                }
            });
        }

        // Stock: Stock Entries linked to this Job Card
        var seRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockEntry, Guid>>();
        var seQuery = await seRepo.GetQueryableAsync();
        var ses = seQuery.Where(s => s.JobCardId == id)
            .Select(s => new ConnectionDocumentDto
            {
                Id = s.Id, DocumentNumber = s.EntryNumber, Status = s.Status.ToString(), Date = s.PostingDate, Route = "/inventory/stock-entries/" + s.Id
            }).ToList();
        if (ses.Any())
        {
            result.Groups.Add(new ConnectionGroupDto
            {
                Label = "Stock",
                Items = new() { new ConnectionItemDto { DocumentType = "Stock Entry", Count = ses.Count, Route = "/inventory/stock-entries", Documents = ses } }
            });
        }

        return result;
    }

    private async Task<DocumentConnectionsDto> GetBillOfMaterialsConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();

        // Manufacturing: Work Orders, Job Cards, Production Plans
        var mfgGroup = new ConnectionGroupDto { Label = "Manufacturing", Items = new() };
        var woRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<WorkOrder, Guid>>();
        var woQuery = await woRepo.GetQueryableAsync();
        var wos = woQuery.Where(w => w.BomId == id)
            .Select(w => new ConnectionDocumentDto
            {
                Id = w.Id, DocumentNumber = w.WorkOrderNumber, Status = w.Status.ToString(), Date = w.PlannedStartDate, Route = "/manufacturing/work-orders/" + w.Id
            }).ToList();
        if (wos.Any()) mfgGroup.Items.Add(new ConnectionItemDto { DocumentType = "Work Order", Count = wos.Count, Route = "/manufacturing/work-orders", Documents = wos });

        var jcRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JobCard, Guid>>();
        var jcQuery = await jcRepo.GetQueryableAsync();
        var jcs = jcQuery.Where(j => j.SemiFgBomId == id)
            .Select(j => new ConnectionDocumentDto
            {
                Id = j.Id, DocumentNumber = j.SequenceId.ToString(), Status = j.Status.ToString(), Route = "/manufacturing/job-cards/" + j.Id
            }).ToList();
        if (jcs.Any()) mfgGroup.Items.Add(new ConnectionItemDto { DocumentType = "Job Card", Count = jcs.Count, Route = "/manufacturing/job-cards", Documents = jcs });

        var ppiRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ProductionPlanItem, Guid>>();
        var ppiQuery = await ppiRepo.GetQueryableAsync();
        var ppIds = ppiQuery.Where(pi => pi.BomId == id).Select(pi => pi.ProductionPlanId).Distinct().ToList();
        if (ppIds.Any())
        {
            var ppRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ProductionPlan, Guid>>();
            var ppQuery = await ppRepo.GetQueryableAsync();
            var pps = ppQuery.Where(p => ppIds.Contains(p.Id))
                .Select(p => new ConnectionDocumentDto
                {
                    Id = p.Id, DocumentNumber = p.PlanNumber, Status = p.Status.ToString(), Date = p.PostingDate, Route = "/manufacturing/production-plans/" + p.Id
                }).ToList();
            if (pps.Any()) mfgGroup.Items.Add(new ConnectionItemDto { DocumentType = "Production Plan", Count = pps.Count, Route = "/manufacturing/production-plans", Documents = pps });
        }
        if (mfgGroup.Items.Any()) result.Groups.Add(mfgGroup);

        return result;
    }

    private async Task<DocumentConnectionsDto> GetJournalEntryConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var jeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JournalEntry, Guid>>();
        var je = await jeRepo.GetAsync(id);

        // Payments: Payment Entries referencing this JE
        var peRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PaymentEntry, Guid>>();
        var peQuery = await peRepo.GetQueryableAsync();
        var pes = peQuery.Where(p => p.References.Any(r => r.ReferenceType == "JournalEntry" && r.ReferenceId == id))
            .Select(p => new { p.Id, p.PaymentNumber, p.Status, p.PaidAmount, p.SourceExchangeRate, p.TargetExchangeRate, p.ExchangeRate, p.PostingDate })
            .ToList()
            .Select(p => new ConnectionDocumentDto
            {
                Id = p.Id, DocumentNumber = p.PaymentNumber, Status = p.Status.ToString(), Amount = ToBasePaymentAmount(p.PaidAmount, p.SourceExchangeRate, p.TargetExchangeRate, p.ExchangeRate), Date = p.PostingDate, Route = "/accounting/payments/" + p.Id
            }).ToList();
        if (pes.Any())
        {
            result.Groups.Add(new ConnectionGroupDto
            {
                Label = "Payments",
                Items = new() { new ConnectionItemDto { DocumentType = "Payment Entry", Count = pes.Count, Route = "/accounting/payments", Documents = pes } }
            });
        }

        // Reversals: JEs reversing this one
        var jeQuery = await jeRepo.GetQueryableAsync();
        var reversals = jeQuery.Where(j => j.ReversalOfId == id)
            .Select(j => new ConnectionDocumentDto
            {
                Id = j.Id, DocumentNumber = j.EntryNumber, Status = j.Status.ToString(), Date = j.PostingDate, Route = "/accounting/journal-entries/" + j.Id
            }).ToList();
        if (reversals.Any())
        {
            result.Groups.Add(new ConnectionGroupDto
            {
                Label = "Reversals",
                Items = new() { new ConnectionItemDto { DocumentType = "Journal Entry", Count = reversals.Count, Route = "/accounting/journal-entries", Documents = reversals } }
            });
        }

        return result;
    }

    /// <summary>
    /// Finds draft documents of a target type created from/linking back to a source document.
    /// Warns the user when attempting to create duplicate downstream documents (PR #57299 / get_existing_drafts).
    /// </summary>
    public async Task<List<ExistingDraftDto>> GetExistingDraftsAsync(string sourceDocType, Guid sourceId, string targetDocType)
    {
        var drafts = new List<ExistingDraftDto>();

        switch ((sourceDocType, targetDocType))
        {
            case ("SalesOrder", "DeliveryNote"):
            {
                var dnRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<DeliveryNote, Guid>>();
                var query = await dnRepo.GetQueryableAsync();
                drafts.AddRange(query
                    .Where(dn => dn.Status == DocumentStatus.Draft && dn.SalesOrderId == sourceId)
                    .Select(dn => new { dn.Id, dn.DeliveryNumber, dn.GrandTotal, dn.ExchangeRate, dn.PostingDate })
                    .ToList()
                    .Select(dn => new ExistingDraftDto
                    {
                        Id = dn.Id,
                        DocumentNumber = dn.DeliveryNumber,
                        TargetDocType = "DeliveryNote",
                        Amount = ToBaseAmount(dn.GrandTotal, dn.ExchangeRate),
                        Date = dn.PostingDate
                    }));
                break;
            }
            case ("SalesOrder", "SalesInvoice"):
            {
                var soItemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrderItem, Guid>>();
                var soItemQuery = await soItemRepo.GetQueryableAsync();
                var soItemIds = soItemQuery.Where(i => i.SalesOrderId == sourceId).Select(i => (Guid?)i.Id).ToList();

                var siRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesInvoice, Guid>>();
                var query = await siRepo.GetQueryableAsync();
                drafts.AddRange(query
                    .Where(si => si.Status == DocumentStatus.Draft && si.Items.Any(i => i.SalesOrderItemId.HasValue && soItemIds.Contains(i.SalesOrderItemId)))
                    .Select(si => new { si.Id, si.InvoiceNumber, si.GrandTotal, si.ExchangeRate, si.IssueDate })
                    .ToList()
                    .Select(si => new ExistingDraftDto
                    {
                        Id = si.Id,
                        DocumentNumber = si.InvoiceNumber,
                        TargetDocType = "SalesInvoice",
                        Amount = ToBaseAmount(si.GrandTotal, si.ExchangeRate),
                        Date = si.IssueDate
                    }));
                break;
            }
            case ("SalesOrder", "PickList"):
            {
                var plRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PickList, Guid>>();
                var query = await plRepo.GetQueryableAsync();
                drafts.AddRange(query
                    .Where(pl => pl.Status == DocumentStatus.Draft && pl.SalesOrderId == sourceId)
                    .Select(pl => new ExistingDraftDto
                    {
                        Id = pl.Id,
                        DocumentNumber = pl.PickListNumber ?? string.Empty,
                        TargetDocType = "PickList",
                        Amount = null,
                        Date = pl.CreationTime
                    }));
                break;
            }
            case ("SalesOrder", "WorkOrder"):
            {
                var woRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<WorkOrder, Guid>>();
                var query = await woRepo.GetQueryableAsync();
                drafts.AddRange(query
                    .Where(wo => wo.Status == Manufacturing.WorkOrderStatus.Draft && wo.SalesOrderId == sourceId)
                    .Select(wo => new ExistingDraftDto
                    {
                        Id = wo.Id,
                        DocumentNumber = wo.WorkOrderNumber,
                        TargetDocType = "WorkOrder",
                        Amount = null,
                        Date = wo.CreationTime
                    }));
                break;
            }
            case ("PurchaseOrder", "PurchaseReceipt"):
            {
                var prRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseReceipt, Guid>>();
                var query = await prRepo.GetQueryableAsync();
                drafts.AddRange(query
                    .Where(pr => pr.Status == DocumentStatus.Draft && pr.PurchaseOrderId == sourceId)
                    .Select(pr => new { pr.Id, pr.ReceiptNumber, pr.GrandTotal, pr.ExchangeRate, pr.PostingDate })
                    .ToList()
                    .Select(pr => new ExistingDraftDto
                    {
                        Id = pr.Id,
                        DocumentNumber = pr.ReceiptNumber,
                        TargetDocType = "PurchaseReceipt",
                        Amount = ToBaseAmount(pr.GrandTotal, pr.ExchangeRate),
                        Date = pr.PostingDate
                    }));
                break;
            }
            case ("PurchaseOrder", "PurchaseInvoice"):
            {
                var poItemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseOrderItem, Guid>>();
                var poItemQuery = await poItemRepo.GetQueryableAsync();
                var poItemIds = poItemQuery.Where(i => i.PurchaseOrderId == sourceId).Select(i => (Guid?)i.Id).ToList();

                var piRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseInvoice, Guid>>();
                var query = await piRepo.GetQueryableAsync();
                drafts.AddRange(query
                    .Where(pi => pi.Status == DocumentStatus.Draft && pi.Items.Any(i => i.PurchaseOrderItemId.HasValue && poItemIds.Contains(i.PurchaseOrderItemId)))
                    .Select(pi => new { pi.Id, pi.InvoiceNumber, pi.GrandTotal, pi.ExchangeRate, pi.IssueDate })
                    .ToList()
                    .Select(pi => new ExistingDraftDto
                    {
                        Id = pi.Id,
                        DocumentNumber = pi.InvoiceNumber,
                        TargetDocType = "PurchaseInvoice",
                        Amount = ToBaseAmount(pi.GrandTotal, pi.ExchangeRate),
                        Date = pi.IssueDate
                    }));
                break;
            }
            case ("Quotation", "SalesOrder"):
            {
                var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrder, Guid>>();
                var query = await soRepo.GetQueryableAsync();
                drafts.AddRange(query
                    .Where(so => so.Status == DocumentStatus.Draft && so.QuotationId == sourceId)
                    .Select(so => new { so.Id, so.OrderNumber, so.GrandTotal, so.ExchangeRate, so.OrderDate })
                    .ToList()
                    .Select(so => new ExistingDraftDto
                    {
                        Id = so.Id,
                        DocumentNumber = so.OrderNumber,
                        TargetDocType = "SalesOrder",
                        Amount = ToBaseAmount(so.GrandTotal, so.ExchangeRate),
                        Date = so.OrderDate
                    }));
                break;
            }
            case ("Opportunity", "Quotation"):
            {
                var qRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Quotation, Guid>>();
                var query = await qRepo.GetQueryableAsync();
                drafts.AddRange(query
                    .Where(q => q.Status == DocumentStatus.Draft && q.OpportunityId == sourceId)
                    .Select(q => new ExistingDraftDto
                    {
                        Id = q.Id,
                        DocumentNumber = q.QuotationNumber,
                        TargetDocType = "Quotation",
                        Amount = q.GrandTotal,
                        Date = q.IssueDate
                    }));
                break;
            }
        }

        return drafts;
    }

    private async Task<DocumentConnectionsDto> GetPayrollEntryConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();

        var slipRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalarySlip, Guid>>();
        var slipQuery = await slipRepo.GetQueryableAsync();
        var slips = slipQuery
            .Where(s => s.PayrollEntryId == id)
            .Select(s => new ConnectionDocumentDto
            {
                Id = s.Id,
                DocumentNumber = s.EmployeeName ?? s.Id.ToString(),
                Status = s.Status.ToString(),
                Amount = s.NetAmount,
                Date = s.PostingDate,
                Route = "/hr/salary-slips/" + s.Id
            }).ToList();

        var jeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JournalEntry, Guid>>();
        var jeQuery = await jeRepo.GetQueryableAsync();
        var jes = jeQuery
            .Where(j => j.ReferenceType == "PayrollEntry" && j.ReferenceId == id)
            .Select(j => new ConnectionDocumentDto
            {
                Id = j.Id,
                DocumentNumber = j.EntryNumber ?? j.Id.ToString(),
                Status = j.Status.ToString(),
                Amount = j.TotalDebit,
                Date = j.PostingDate,
                Route = "/accounting/journal-entries/" + j.Id
            }).ToList();

        var payrollGroup = new ConnectionGroupDto { Label = "Payroll", Items = new() };
        if (slips.Any())
            payrollGroup.Items.Add(new ConnectionItemDto { DocumentType = "Salary Slip", Count = slips.Count, Route = "/hr/salary-slips", Documents = slips });

        var accountingGroup = new ConnectionGroupDto { Label = "Accounting", Items = new() };
        if (jes.Any())
            accountingGroup.Items.Add(new ConnectionItemDto { DocumentType = "Journal Entry", Count = jes.Count, Route = "/accounting/journal-entries", Documents = jes });

        if (payrollGroup.Items.Any()) result.Groups.Add(payrollGroup);
        if (accountingGroup.Items.Any()) result.Groups.Add(accountingGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetExpenseClaimConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();

        var claimRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ExpenseClaim, Guid>>();
        var claim = await claimRepo.FindAsync(id);

        var peRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PaymentEntry, Guid>>();
        var peQuery = await peRepo.GetQueryableAsync();
        var advanceId = claim?.AdvancePaymentEntryId;
        var payments = peQuery
            .Where(pe => pe.References.Any(r => r.ReferenceType == "ExpenseClaim" && r.ReferenceId == id)
                || (advanceId.HasValue && pe.Id == advanceId.Value))
            .Select(pe => new { pe.Id, pe.PaymentNumber, pe.Status, pe.PaidAmount, pe.SourceExchangeRate, pe.TargetExchangeRate, pe.ExchangeRate, pe.PostingDate })
            .ToList()
            .Select(pe => new ConnectionDocumentDto
            {
                Id = pe.Id,
                DocumentNumber = pe.PaymentNumber,
                Status = pe.Status.ToString(),
                Amount = ToBasePaymentAmount(pe.PaidAmount, pe.SourceExchangeRate, pe.TargetExchangeRate, pe.ExchangeRate),
                Date = pe.PostingDate,
                Route = "/accounting/payments/" + pe.Id
            }).ToList();

        if (payments.Any())
        {
            var paymentGroup = new ConnectionGroupDto { Label = "Payment", Items = new() };
            paymentGroup.Items.Add(new ConnectionItemDto { DocumentType = "Payment Entry", Count = payments.Count, Route = "/accounting/payments", Documents = payments });
            result.Groups.Add(paymentGroup);
        }

        return result;
    }

    private async Task<DocumentConnectionsDto> GetLoanConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();

        var jeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JournalEntry, Guid>>();
        var jeQuery = await jeRepo.GetQueryableAsync();
        var jes = jeQuery
            .Where(j => j.ReferenceType == "Loan" && j.ReferenceId == id)
            .Select(j => new ConnectionDocumentDto
            {
                Id = j.Id,
                DocumentNumber = j.EntryNumber ?? j.Id.ToString(),
                Status = j.Status.ToString(),
                Amount = j.TotalDebit,
                Date = j.PostingDate,
                Route = "/accounting/journal-entries/" + j.Id
            }).ToList();

        var payrollRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PayrollEntry, Guid>>();
        var payrollQuery = await payrollRepo.WithDetailsAsync(p => p.Lines);
        var payrolls = payrollQuery
            .Where(p => p.Lines.Any(l => l.LoanId == id))
            .Select(p => new ConnectionDocumentDto
            {
                Id = p.Id,
                DocumentNumber = p.PayrollNumber,
                Status = p.Status.ToString(),
                Amount = p.Lines.Where(l => l.LoanId == id).Sum(l => l.LoanDeduction),
                Date = p.PostingDate,
                Route = "/hr/payroll/" + p.Id
            }).ToList();

        var accountingGroup = new ConnectionGroupDto { Label = "Accounting", Items = new() };
        if (jes.Any())
            accountingGroup.Items.Add(new ConnectionItemDto { DocumentType = "Journal Entry", Count = jes.Count, Route = "/accounting/journal-entries", Documents = jes });

        var payrollGroup = new ConnectionGroupDto { Label = "Payroll", Items = new() };
        if (payrolls.Any())
            payrollGroup.Items.Add(new ConnectionItemDto { DocumentType = "Payroll Entry", Count = payrolls.Count, Route = "/hr/payroll", Documents = payrolls });

        if (accountingGroup.Items.Any()) result.Groups.Add(accountingGroup);
        if (payrollGroup.Items.Any()) result.Groups.Add(payrollGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetAssetConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();

        var assetRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Asset, Guid>>();
        var asset = await assetRepo.FindAsync(id);

        var refGroup = new ConnectionGroupDto { Label = "Reference", Items = new() };
        if (asset?.PurchaseInvoiceId.HasValue == true)
        {
            var piRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseInvoice, Guid>>();
            var pi = await piRepo.FindAsync(asset.PurchaseInvoiceId.Value);
            if (pi != null)
            {
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Purchase Invoice",
                    Count = 1,
                    Route = "/purchasing/invoices",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new()
                        {
                            Id = pi.Id,
                            DocumentNumber = pi.InvoiceNumber,
                            Status = pi.Status.ToString(),
                            Amount = ToBaseAmount(pi.GrandTotal, pi.ExchangeRate),
                            Date = pi.IssueDate,
                            Route = "/purchasing/invoices/" + pi.Id
                        }
                    }
                });
            }
        }

        var moveRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<AssetMovement, Guid>>();
        var moves = (await moveRepo.GetQueryableAsync())
            .Where(m => m.AssetId == id)
            .OrderByDescending(m => m.TransactionDate)
            .Select(m => new ConnectionDocumentDto
            {
                Id = m.Id,
                DocumentNumber = m.MovementNumber,
                Status = m.MovementType ?? "Transfer",
                Date = m.TransactionDate,
                Route = "/assets/movements"
            }).ToList();

        var repairRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<AssetRepair, Guid>>();
        var repairs = (await repairRepo.GetQueryableAsync())
            .Where(r => r.AssetId == id)
            .OrderByDescending(r => r.FailureDate)
            .Select(r => new ConnectionDocumentDto
            {
                Id = r.Id,
                DocumentNumber = r.RepairDescription ?? r.Id.ToString(),
                Status = r.Status.ToString(),
                Amount = r.RepairCost,
                Date = r.FailureDate,
                Route = "/assets/repairs/" + r.Id
            }).ToList();

        var adjRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<AssetValueAdjustment, Guid>>();
        var adjs = (await adjRepo.GetQueryableAsync())
            .Where(a => a.AssetId == id)
            .OrderByDescending(a => a.Date)
            .Select(a => new ConnectionDocumentDto
            {
                Id = a.Id,
                DocumentNumber = a.AdjustmentNumber,
                Status = a.Status.ToString(),
                Amount = a.DifferenceAmount,
                Date = a.Date,
                Route = "/assets/value-adjustments"
            }).ToList();

        var jeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JournalEntry, Guid>>();
        var jes = (await jeRepo.GetQueryableAsync())
            .Where(j => j.ReferenceType == "Asset" && j.ReferenceId == id)
            .OrderByDescending(j => j.PostingDate)
            .Select(j => new ConnectionDocumentDto
            {
                Id = j.Id,
                DocumentNumber = j.EntryNumber ?? j.Id.ToString(),
                Status = j.Status.ToString(),
                Amount = j.TotalDebit,
                Date = j.PostingDate,
                Route = "/accounting/journal-entries/" + j.Id
            }).ToList();

        var lifecycleGroup = new ConnectionGroupDto { Label = "Lifecycle", Items = new() };
        if (moves.Any())
            lifecycleGroup.Items.Add(new ConnectionItemDto { DocumentType = "Asset Movement", Count = moves.Count, Route = "/assets/movements", Documents = moves });
        if (repairs.Any())
            lifecycleGroup.Items.Add(new ConnectionItemDto { DocumentType = "Asset Repair", Count = repairs.Count, Route = "/assets/repairs", Documents = repairs });
        if (adjs.Any())
            lifecycleGroup.Items.Add(new ConnectionItemDto { DocumentType = "Value Adjustment", Count = adjs.Count, Route = "/assets/value-adjustments", Documents = adjs });

        var accountingGroup = new ConnectionGroupDto { Label = "Accounting", Items = new() };
        if (jes.Any())
            accountingGroup.Items.Add(new ConnectionItemDto { DocumentType = "Journal Entry", Count = jes.Count, Route = "/accounting/journal-entries", Documents = jes });

        if (refGroup.Items.Any()) result.Groups.Add(refGroup);
        if (lifecycleGroup.Items.Any()) result.Groups.Add(lifecycleGroup);
        if (accountingGroup.Items.Any()) result.Groups.Add(accountingGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetWarrantyClaimConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();

        var wcRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<WarrantyClaim, Guid>>();
        var wc = await wcRepo.FindAsync(id);

        if (wc?.SalesInvoiceId.HasValue == true)
        {
            var siRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesInvoice, Guid>>();
            var si = await siRepo.FindAsync(wc.SalesInvoiceId.Value);
            if (si != null)
            {
                var refGroup = new ConnectionGroupDto { Label = "Reference", Items = new() };
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Sales Invoice",
                    Count = 1,
                    Route = "/sales/invoices",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new()
                        {
                            Id = si.Id,
                            DocumentNumber = si.InvoiceNumber,
                            Status = si.Status.ToString(),
                            Amount = ToBaseAmount(si.GrandTotal, si.ExchangeRate),
                            Date = si.IssueDate,
                            Route = "/sales/invoices/" + si.Id
                        }
                    }
                });
                result.Groups.Add(refGroup);
            }
        }

        var visitRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MaintenanceVisit, Guid>>();
        var visits = (await visitRepo.GetQueryableAsync())
            .Where(v => v.WarrantyClaimId == id)
            .OrderByDescending(v => v.VisitDate)
            .Select(v => new ConnectionDocumentDto
            {
                Id = v.Id,
                DocumentNumber = v.MaintenanceType + " Visit",
                Status = v.CompletionStatus.ToString(),
                Date = v.VisitDate,
                Route = "/maintenance/visits/" + v.Id
            }).ToList();

        if (visits.Any())
        {
            var maintGroup = new ConnectionGroupDto { Label = "Maintenance", Items = new() };
            maintGroup.Items.Add(new ConnectionItemDto { DocumentType = "Maintenance Visit", Count = visits.Count, Route = "/maintenance/visits", Documents = visits });
            result.Groups.Add(maintGroup);
        }

        return result;
    }

    private async Task<DocumentConnectionsDto> GetMaintenanceScheduleConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();

        var msRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MaintenanceSchedule, Guid>>();
        var ms = await msRepo.FindAsync(id);

        if (ms?.SalesOrderId.HasValue == true)
        {
            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrder, Guid>>();
            var so = await soRepo.FindAsync(ms.SalesOrderId.Value);
            if (so != null)
            {
                var refGroup = new ConnectionGroupDto { Label = "Reference", Items = new() };
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Sales Order",
                    Count = 1,
                    Route = "/sales/orders",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new()
                        {
                            Id = so.Id,
                            DocumentNumber = so.OrderNumber,
                            Status = so.Status.ToString(),
                            Amount = ToBaseAmount(so.GrandTotal, so.ExchangeRate),
                            Date = so.OrderDate,
                            Route = "/sales/orders/" + so.Id
                        }
                    }
                });
                result.Groups.Add(refGroup);
            }
        }

        var visitRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MaintenanceVisit, Guid>>();
        var visits = (await visitRepo.GetQueryableAsync())
            .Where(v => v.MaintenanceScheduleId == id)
            .OrderByDescending(v => v.VisitDate)
            .Select(v => new ConnectionDocumentDto
            {
                Id = v.Id,
                DocumentNumber = v.MaintenanceType + " Visit",
                Status = v.CompletionStatus.ToString(),
                Date = v.VisitDate,
                Route = "/maintenance/visits/" + v.Id
            }).ToList();

        if (visits.Any())
        {
            var maintGroup = new ConnectionGroupDto { Label = "Maintenance", Items = new() };
            maintGroup.Items.Add(new ConnectionItemDto { DocumentType = "Maintenance Visit", Count = visits.Count, Route = "/maintenance/visits", Documents = visits });
            result.Groups.Add(maintGroup);
        }

        return result;
    }

    private async Task<DocumentConnectionsDto> GetSubcontractingOrderConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();

        var scoRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SubcontractingOrder, Guid>>();
        var sco = await scoRepo.FindAsync(id);

        if (sco?.PurchaseOrderId.HasValue == true)
        {
            var poRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseOrder, Guid>>();
            var po = await poRepo.FindAsync(sco.PurchaseOrderId.Value);
            if (po != null)
            {
                var refGroup = new ConnectionGroupDto { Label = "Reference", Items = new() };
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Purchase Order",
                    Count = 1,
                    Route = "/purchasing/orders",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new()
                        {
                            Id = po.Id,
                            DocumentNumber = po.OrderNumber,
                            Status = po.Status.ToString(),
                            Amount = ToBaseAmount(po.GrandTotal, po.ExchangeRate),
                            Date = po.OrderDate,
                            Route = "/purchasing/orders/" + po.Id
                        }
                    }
                });
                result.Groups.Add(refGroup);
            }
        }

        var seRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockEntry, Guid>>();
        var transfers = (await seRepo.GetQueryableAsync())
            .Where(se => se.SubcontractingOrderId == id)
            .OrderByDescending(se => se.PostingDate)
            .Select(se => new ConnectionDocumentDto
            {
                Id = se.Id,
                DocumentNumber = se.EntryNumber ?? se.Id.ToString(),
                Status = se.Status.ToString(),
                Date = se.PostingDate,
                Route = "/inventory/stock-entries/" + se.Id
            }).ToList();

        var scrRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SubcontractingReceipt, Guid>>();
        var receipts = (await scrRepo.GetQueryableAsync())
            .Where(r => r.SubcontractingOrderId == id)
            .OrderByDescending(r => r.PostingDate)
            .Select(r => new ConnectionDocumentDto
            {
                Id = r.Id,
                DocumentNumber = r.ReceiptNumber,
                Status = r.Status.ToString(),
                Amount = r.NetTotal,
                Date = r.PostingDate,
                Route = "/purchasing/subcontracting/" + id
            }).ToList();

        var fulfillGroup = new ConnectionGroupDto { Label = "Fulfillment", Items = new() };
        if (transfers.Any())
            fulfillGroup.Items.Add(new ConnectionItemDto { DocumentType = "Stock Entry", Count = transfers.Count, Route = "/inventory/stock-entries", Documents = transfers });
        if (receipts.Any())
            fulfillGroup.Items.Add(new ConnectionItemDto { DocumentType = "Subcontracting Receipt", Count = receipts.Count, Route = "/purchasing/subcontracting", Documents = receipts });

        if (fulfillGroup.Items.Any()) result.Groups.Add(fulfillGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetQualityInspectionConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var qiRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<QualityInspection, Guid>>();
        var qi = await qiRepo.FindAsync(id);
        if (qi == null || !qi.ReferenceId.HasValue || string.IsNullOrWhiteSpace(qi.ReferenceType))
            return result;

        var refId = qi.ReferenceId.Value;
        ConnectionItemDto? item = null;

        switch (qi.ReferenceType)
        {
            case "PurchaseReceipt":
            {
                var repo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseReceipt, Guid>>();
                var doc = await repo.FindAsync(refId);
                if (doc != null)
                {
                    item = new ConnectionItemDto
                    {
                        DocumentType = "Purchase Receipt",
                        Count = 1,
                        Route = "/purchasing/receipts",
                        Documents = new List<ConnectionDocumentDto>
                        {
                            new() { Id = doc.Id, DocumentNumber = doc.ReceiptNumber, Status = doc.Status.ToString(), Date = doc.PostingDate, Route = "/purchasing/receipts/" + doc.Id }
                        }
                    };
                }
                break;
            }
            case "PurchaseInvoice":
            {
                var repo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseInvoice, Guid>>();
                var doc = await repo.FindAsync(refId);
                if (doc != null)
                {
                    item = new ConnectionItemDto
                    {
                        DocumentType = "Purchase Invoice",
                        Count = 1,
                        Route = "/purchasing/invoices",
                        Documents = new List<ConnectionDocumentDto>
                        {
                            new() { Id = doc.Id, DocumentNumber = doc.InvoiceNumber, Status = doc.Status.ToString(), Amount = ToBaseAmount(doc.GrandTotal, doc.ExchangeRate), Date = doc.IssueDate, Route = "/purchasing/invoices/" + doc.Id }
                        }
                    };
                }
                break;
            }
            case "DeliveryNote":
            {
                var repo = LazyServiceProvider.LazyGetRequiredService<IRepository<DeliveryNote, Guid>>();
                var doc = await repo.FindAsync(refId);
                if (doc != null)
                {
                    item = new ConnectionItemDto
                    {
                        DocumentType = "Delivery Note",
                        Count = 1,
                        Route = "/sales/deliveries",
                        Documents = new List<ConnectionDocumentDto>
                        {
                            new() { Id = doc.Id, DocumentNumber = doc.DeliveryNumber, Status = doc.Status.ToString(), Date = doc.PostingDate, Route = "/sales/deliveries/" + doc.Id }
                        }
                    };
                }
                break;
            }
            case "SalesInvoice":
            {
                var repo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesInvoice, Guid>>();
                var doc = await repo.FindAsync(refId);
                if (doc != null)
                {
                    item = new ConnectionItemDto
                    {
                        DocumentType = "Sales Invoice",
                        Count = 1,
                        Route = "/sales/invoices",
                        Documents = new List<ConnectionDocumentDto>
                        {
                            new() { Id = doc.Id, DocumentNumber = doc.InvoiceNumber, Status = doc.Status.ToString(), Amount = ToBaseAmount(doc.GrandTotal, doc.ExchangeRate), Date = doc.IssueDate, Route = "/sales/invoices/" + doc.Id }
                        }
                    };
                }
                break;
            }
            case "StockEntry":
            {
                var repo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockEntry, Guid>>();
                var doc = await repo.FindAsync(refId);
                if (doc != null)
                {
                    item = new ConnectionItemDto
                    {
                        DocumentType = "Stock Entry",
                        Count = 1,
                        Route = "/inventory/stock-entries",
                        Documents = new List<ConnectionDocumentDto>
                        {
                            new() { Id = doc.Id, DocumentNumber = doc.EntryNumber ?? doc.Id.ToString(), Status = doc.Status.ToString(), Date = doc.PostingDate, Route = "/inventory/stock-entries/" + doc.Id }
                        }
                    };
                }
                break;
            }
            case "SubcontractingReceipt":
            {
                var repo = LazyServiceProvider.LazyGetRequiredService<IRepository<SubcontractingReceipt, Guid>>();
                var doc = await repo.FindAsync(refId);
                if (doc != null)
                {
                    item = new ConnectionItemDto
                    {
                        DocumentType = "Subcontracting Receipt",
                        Count = 1,
                        Route = "/purchasing/subcontracting",
                        Documents = new List<ConnectionDocumentDto>
                        {
                            new() { Id = doc.Id, DocumentNumber = doc.ReceiptNumber, Status = doc.Status.ToString(), Amount = doc.NetTotal, Date = doc.PostingDate, Route = "/purchasing/subcontracting/" + doc.SubcontractingOrderId }
                        }
                    };
                }
                break;
            }
            case "WorkOrder":
            {
                var repo = LazyServiceProvider.LazyGetRequiredService<IRepository<WorkOrder, Guid>>();
                var doc = await repo.FindAsync(refId);
                if (doc != null)
                {
                    item = new ConnectionItemDto
                    {
                        DocumentType = "Work Order",
                        Count = 1,
                        Route = "/manufacturing/work-orders",
                        Documents = new List<ConnectionDocumentDto>
                        {
                            new() { Id = doc.Id, DocumentNumber = doc.WorkOrderNumber, Status = doc.Status.ToString(), Date = doc.PlannedStartDate, Route = "/manufacturing/work-orders/" + doc.Id }
                        }
                    };
                }
                break;
            }
            case "JobCard":
            {
                var repo = LazyServiceProvider.LazyGetRequiredService<IRepository<JobCard, Guid>>();
                var doc = await repo.FindAsync(refId);
                if (doc != null)
                {
                    item = new ConnectionItemDto
                    {
                        DocumentType = "Job Card",
                        Count = 1,
                        Route = "/manufacturing/job-cards",
                        Documents = new List<ConnectionDocumentDto>
                        {
                            new() { Id = doc.Id, DocumentNumber = doc.SequenceId.ToString(), Status = doc.Status.ToString(), Date = doc.CreationTime, Route = "/manufacturing/job-cards/" + doc.Id }
                        }
                    };
                }
                break;
            }
        }

        if (item != null)
        {
            result.Groups.Add(new ConnectionGroupDto { Label = "Reference", Items = new List<ConnectionItemDto> { item } });
        }

        return result;
    }

    private async Task<DocumentConnectionsDto> GetRequestForQuotationConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var rfqRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<RequestForQuotation, Guid>>();
        var rfq = (await rfqRepo.WithDetailsAsync(r => r.Items)).FirstOrDefault(r => r.Id == id)
            ?? await rfqRepo.FindAsync(id);
        if (rfq == null) return result;

        var mrItemIds = rfq.Items
            .Where(i => i.MaterialRequestItemId.HasValue)
            .Select(i => i.MaterialRequestItemId!.Value)
            .Distinct()
            .ToList();
        if (mrItemIds.Count > 0)
        {
            var mrRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MaterialRequest, Guid>>();
            var mrs = (await mrRepo.WithDetailsAsync(m => m.Items))
                .Where(m => m.Items.Any(i => mrItemIds.Contains(i.Id)))
                .Select(m => new ConnectionDocumentDto
                {
                    Id = m.Id,
                    DocumentNumber = m.RequestNumber,
                    Status = m.Status.ToString(),
                    Date = m.RequestDate,
                    Route = "/purchasing/material-requests/" + m.Id
                }).ToList();
            if (mrs.Count > 0)
            {
                result.Groups.Add(new ConnectionGroupDto
                {
                    Label = "Reference",
                    Items = new List<ConnectionItemDto>
                    {
                        new() { DocumentType = "Material Request", Count = mrs.Count, Route = "/purchasing/material-requests", Documents = mrs }
                    }
                });
            }
        }

        var sqRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SupplierQuotation, Guid>>();
        var sqs = (await sqRepo.GetQueryableAsync())
            .Where(sq => sq.RequestForQuotationId == id)
            .OrderByDescending(sq => sq.TransactionDate)
            .Select(sq => new ConnectionDocumentDto
            {
                Id = sq.Id,
                DocumentNumber = sq.QuotationNumber ?? sq.Id.ToString(),
                Status = sq.Status.ToString(),
                Amount = sq.GrandTotal,
                Date = sq.TransactionDate,
                Route = "/purchasing/supplier-quotations/" + sq.Id
            }).ToList();
        if (sqs.Count > 0)
        {
            result.Groups.Add(new ConnectionGroupDto
            {
                Label = "Transactions",
                Items = new List<ConnectionItemDto>
                {
                    new() { DocumentType = "Supplier Quotation", Count = sqs.Count, Route = "/purchasing/supplier-quotations", Documents = sqs }
                }
            });
        }

        return result;
    }

    private async Task<DocumentConnectionsDto> GetPickListConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var plRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PickList, Guid>>();
        var pl = await plRepo.FindAsync(id);
        if (pl == null) return result;

        var refGroup = new ConnectionGroupDto { Label = "Reference", Items = new() };

        if (pl.SalesOrderId.HasValue)
        {
            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrder, Guid>>();
            var so = await soRepo.FindAsync(pl.SalesOrderId.Value);
            if (so != null)
            {
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Sales Order",
                    Count = 1,
                    Route = "/sales/orders",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = so.Id, DocumentNumber = so.OrderNumber, Status = so.Status.ToString(), Amount = ToBaseAmount(so.GrandTotal, so.ExchangeRate), Date = so.OrderDate, Route = "/sales/orders/" + so.Id }
                    }
                });
            }
        }

        if (pl.MaterialRequestId.HasValue)
        {
            var mrRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MaterialRequest, Guid>>();
            var mr = await mrRepo.FindAsync(pl.MaterialRequestId.Value);
            if (mr != null)
            {
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Material Request",
                    Count = 1,
                    Route = "/purchasing/material-requests",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = mr.Id, DocumentNumber = mr.RequestNumber, Status = mr.Status.ToString(), Date = mr.RequestDate, Route = "/purchasing/material-requests/" + mr.Id }
                    }
                });
            }
        }

        if (pl.WorkOrderId.HasValue)
        {
            var woRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<WorkOrder, Guid>>();
            var wo = await woRepo.FindAsync(pl.WorkOrderId.Value);
            if (wo != null)
            {
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Work Order",
                    Count = 1,
                    Route = "/manufacturing/work-orders",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = wo.Id, DocumentNumber = wo.WorkOrderNumber, Status = wo.Status.ToString(), Date = wo.PlannedStartDate, Route = "/manufacturing/work-orders/" + wo.Id }
                    }
                });
            }
        }

        if (refGroup.Items.Count > 0) result.Groups.Add(refGroup);

        var fulfillmentGroup = new ConnectionGroupDto { Label = "Fulfillment", Items = new() };

        var dnRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<DeliveryNote, Guid>>();
        var dns = (await dnRepo.GetQueryableAsync())
            .Where(dn => dn.PickListId == id)
            .OrderByDescending(dn => dn.PostingDate)
            .Select(dn => new ConnectionDocumentDto
            {
                Id = dn.Id,
                DocumentNumber = dn.DeliveryNumber,
                Status = dn.Status.ToString(),
                Date = dn.PostingDate,
                Route = "/sales/deliveries/" + dn.Id
            }).ToList();
        if (dns.Count > 0)
        {
            fulfillmentGroup.Items.Add(new ConnectionItemDto { DocumentType = "Delivery Note", Count = dns.Count, Route = "/sales/deliveries", Documents = dns });
        }

        var sreRepo = LazyServiceProvider.LazyGetService<IRepository<StockReservationEntry, Guid>>();
        if (sreRepo != null)
        {
            var sres = (await sreRepo.GetQueryableAsync())
                .Where(s => s.FromVoucherType == "PickList" && s.FromVoucherId == id)
                .OrderByDescending(s => s.CreationTime)
                .Select(s => new ConnectionDocumentDto
                {
                    Id = s.Id,
                    DocumentNumber = s.Id.ToString(),
                    Status = s.Status.ToString(),
                    Amount = s.ReservedQty,
                    Date = s.CreationTime,
                    Route = "/inventory/stock-reservations"
                }).ToList();
            if (sres.Count > 0)
            {
                fulfillmentGroup.Items.Add(new ConnectionItemDto { DocumentType = "Stock Reservation", Count = sres.Count, Route = "/inventory/stock-reservations", Documents = sres });
            }
        }

        if (fulfillmentGroup.Items.Count > 0) result.Groups.Add(fulfillmentGroup);

        return result;
    }

    private async Task<DocumentConnectionsDto> GetAssetRepairConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var repairRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<AssetRepair, Guid>>();
        var repair = (await repairRepo.WithDetailsAsync(r => r.Invoices)).FirstOrDefault(r => r.Id == id)
            ?? await repairRepo.FindAsync(id);
        if (repair == null) return result;

        var assetRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Asset, Guid>>();
        var asset = await assetRepo.FindAsync(repair.AssetId);
        if (asset != null)
        {
            result.Groups.Add(new ConnectionGroupDto
            {
                Label = "Reference",
                Items = new List<ConnectionItemDto>
                {
                    new()
                    {
                        DocumentType = "Asset",
                        Count = 1,
                        Route = "/assets",
                        Documents = new List<ConnectionDocumentDto>
                        {
                            new() { Id = asset.Id, DocumentNumber = asset.AssetNumber, Status = asset.Status.ToString(), Amount = asset.PurchaseAmount, Date = asset.PurchaseDate, Route = "/assets/" + asset.Id }
                        }
                    }
                }
            });
        }

        var txGroup = new ConnectionGroupDto { Label = "Transactions", Items = new() };

        var piIds = repair.Invoices.Select(i => i.PurchaseInvoiceId).Distinct().ToList();
        if (piIds.Count > 0)
        {
            var piRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseInvoice, Guid>>();
            var pis = (await piRepo.GetQueryableAsync())
                .Where(pi => piIds.Contains(pi.Id))
                .Select(pi => new { pi.Id, pi.InvoiceNumber, pi.Status, pi.GrandTotal, pi.ExchangeRate, pi.IssueDate })
                .ToList()
                .Select(pi => new ConnectionDocumentDto
                {
                    Id = pi.Id,
                    DocumentNumber = pi.InvoiceNumber,
                    Status = pi.Status.ToString(),
                    Amount = ToBaseAmount(pi.GrandTotal, pi.ExchangeRate),
                    Date = pi.IssueDate,
                    Route = "/purchasing/invoices/" + pi.Id
                }).ToList();
            if (pis.Count > 0)
            {
                txGroup.Items.Add(new ConnectionItemDto { DocumentType = "Purchase Invoice", Count = pis.Count, Route = "/purchasing/invoices", Documents = pis });
            }
        }

        if (repair.StockEntryId.HasValue)
        {
            var seRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockEntry, Guid>>();
            var se = await seRepo.FindAsync(repair.StockEntryId.Value);
            if (se != null)
            {
                txGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Stock Entry",
                    Count = 1,
                    Route = "/inventory/stock-entries",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = se.Id, DocumentNumber = se.EntryNumber ?? se.Id.ToString(), Status = se.Status.ToString(), Date = se.PostingDate, Route = "/inventory/stock-entries/" + se.Id }
                    }
                });
            }
        }

        var jeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JournalEntry, Guid>>();
        var jes = (await jeRepo.GetQueryableAsync())
            .Where(j => j.ReferenceType == "AssetRepair" && j.ReferenceId == id)
            .OrderByDescending(j => j.PostingDate)
            .Select(j => new ConnectionDocumentDto
            {
                Id = j.Id,
                DocumentNumber = j.EntryNumber,
                Status = j.Status.ToString(),
                Amount = j.TotalDebit,
                Date = j.PostingDate,
                Route = "/accounting/journal-entries/" + j.Id
            }).ToList();
        if (jes.Count > 0)
        {
            txGroup.Items.Add(new ConnectionItemDto { DocumentType = "Journal Entry", Count = jes.Count, Route = "/accounting/journal-entries", Documents = jes });
        }

        if (txGroup.Items.Count > 0) result.Groups.Add(txGroup);

        return result;
    }

    private async Task<DocumentConnectionsDto> GetSalarySlipConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var slipRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalarySlip, Guid>>();
        var slip = await slipRepo.FindAsync(id);
        if (slip == null) return result;

        var refGroup = new ConnectionGroupDto { Label = "Reference", Items = new() };

        var empRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Employee, Guid>>();
        var emp = await empRepo.FindAsync(slip.EmployeeId);
        if (emp != null)
        {
            refGroup.Items.Add(new ConnectionItemDto
            {
                DocumentType = "Employee",
                Count = 1,
                Route = "/hr/employees",
                Documents = new List<ConnectionDocumentDto>
                {
                    new() { Id = emp.Id, DocumentNumber = emp.FullName, Status = emp.Status.ToString(), Date = emp.DateOfJoining, Route = "/hr/employees/" + emp.Id }
                }
            });
        }

        if (slip.PayrollEntryId.HasValue)
        {
            var peRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PayrollEntry, Guid>>();
            var payroll = await peRepo.FindAsync(slip.PayrollEntryId.Value);
            if (payroll != null)
            {
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Payroll Entry",
                    Count = 1,
                    Route = "/hr/payroll",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = payroll.Id, DocumentNumber = payroll.PayrollNumber, Status = payroll.Status.ToString(), Amount = payroll.TotalNetSalary, Date = payroll.PostingDate, Route = "/hr/payroll/" + payroll.Id }
                    }
                });
            }
        }

        if (refGroup.Items.Count > 0) result.Groups.Add(refGroup);

        var jeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JournalEntry, Guid>>();
        var jes = (await jeRepo.GetQueryableAsync())
            .Where(j => j.ReferenceType == "SalarySlip" && j.ReferenceId == id)
            .OrderByDescending(j => j.PostingDate)
            .Select(j => new ConnectionDocumentDto
            {
                Id = j.Id,
                DocumentNumber = j.EntryNumber,
                Status = j.Status.ToString(),
                Amount = j.TotalDebit,
                Date = j.PostingDate,
                Route = "/accounting/journal-entries/" + j.Id
            }).ToList();
        if (jes.Count > 0)
        {
            result.Groups.Add(new ConnectionGroupDto
            {
                Label = "Accounting",
                Items = new List<ConnectionItemDto>
                {
                    new() { DocumentType = "Journal Entry", Count = jes.Count, Route = "/accounting/journal-entries", Documents = jes }
                }
            });
        }

        return result;
    }

    private async Task<DocumentConnectionsDto> GetPaymentOrderConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var poRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PaymentOrder, Guid>>();
        var order = (await poRepo.WithDetailsAsync(p => p.References)).FirstOrDefault(p => p.Id == id)
            ?? await poRepo.FindAsync(id);
        if (order == null) return result;

        var refGroup = new ConnectionGroupDto { Label = "References", Items = new() };

        var prIds = order.References
            .Where(r => r.ReferenceType == "PaymentRequest")
            .Select(r => r.ReferenceId)
            .Distinct()
            .ToList();
        if (prIds.Count > 0)
        {
            var prRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PaymentRequest, Guid>>();
            var prs = (await prRepo.GetQueryableAsync())
                .Where(pr => prIds.Contains(pr.Id))
                .Select(pr => new ConnectionDocumentDto
                {
                    Id = pr.Id,
                    DocumentNumber = pr.ReferenceNumber ?? pr.Id.ToString(),
                    Status = pr.Status.ToString(),
                    Amount = pr.GrandTotal,
                    Date = pr.CreationTime,
                    Route = "/accounting/payment-requests/" + pr.Id
                }).ToList();
            if (prs.Count > 0)
            {
                refGroup.Items.Add(new ConnectionItemDto { DocumentType = "Payment Request", Count = prs.Count, Route = "/accounting/payment-requests", Documents = prs });
            }
        }

        var peIds = order.References
            .Where(r => r.ReferenceType == "PaymentEntry")
            .Select(r => r.ReferenceId)
            .Distinct()
            .ToList();
        if (peIds.Count > 0)
        {
            var peRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PaymentEntry, Guid>>();
            var pes = (await peRepo.GetQueryableAsync())
                .Where(pe => peIds.Contains(pe.Id))
                .Select(pe => new { pe.Id, pe.PaymentNumber, pe.Status, pe.PaidAmount, pe.SourceExchangeRate, pe.TargetExchangeRate, pe.ExchangeRate, pe.PostingDate })
                .ToList()
                .Select(pe => new ConnectionDocumentDto
                {
                    Id = pe.Id,
                    DocumentNumber = pe.PaymentNumber,
                    Status = pe.Status.ToString(),
                    Amount = ToBasePaymentAmount(pe.PaidAmount, pe.SourceExchangeRate, pe.TargetExchangeRate, pe.ExchangeRate),
                    Date = pe.PostingDate,
                    Route = "/accounting/payments/" + pe.Id
                }).ToList();
            if (pes.Count > 0)
            {
                refGroup.Items.Add(new ConnectionItemDto { DocumentType = "Payment Entry", Count = pes.Count, Route = "/accounting/payments", Documents = pes });
            }
        }

        if (refGroup.Items.Count > 0) result.Groups.Add(refGroup);

        var jeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JournalEntry, Guid>>();
        var jes = (await jeRepo.GetQueryableAsync())
            .Where(j => j.ReferenceType == "PaymentOrder" && j.ReferenceId == id)
            .OrderByDescending(j => j.PostingDate)
            .Select(j => new ConnectionDocumentDto
            {
                Id = j.Id,
                DocumentNumber = j.EntryNumber,
                Status = j.Status.ToString(),
                Amount = j.TotalDebit,
                Date = j.PostingDate,
                Route = "/accounting/journal-entries/" + j.Id
            }).ToList();
        if (jes.Count > 0)
        {
            result.Groups.Add(new ConnectionGroupDto
            {
                Label = "Accounting",
                Items = new List<ConnectionItemDto>
                {
                    new() { DocumentType = "Journal Entry", Count = jes.Count, Route = "/accounting/journal-entries", Documents = jes }
                }
            });
        }

        return result;
    }

    private async Task<DocumentConnectionsDto> GetTimesheetConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var tsRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Timesheet, Guid>>();
        var ts = (await tsRepo.WithDetailsAsync(t => t.Details)).FirstOrDefault(t => t.Id == id)
            ?? await tsRepo.FindAsync(id);
        if (ts == null) return result;

        var refGroup = new ConnectionGroupDto { Label = "Reference", Items = new() };

        var empRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Employee, Guid>>();
        var emp = await empRepo.FindAsync(ts.EmployeeId);
        if (emp != null)
        {
            refGroup.Items.Add(new ConnectionItemDto
            {
                DocumentType = "Employee",
                Count = 1,
                Route = "/hr/employees",
                Documents = new List<ConnectionDocumentDto>
                {
                    new() { Id = emp.Id, DocumentNumber = emp.FullName, Status = emp.Status.ToString(), Date = emp.DateOfJoining, Route = "/hr/employees/" + emp.Id }
                }
            });
        }

        var projectIds = ts.Details
            .Where(d => d.ProjectId.HasValue)
            .Select(d => d.ProjectId!.Value)
            .Distinct()
            .ToList();
        if (projectIds.Count > 0)
        {
            var projRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Project, Guid>>();
            var projects = (await projRepo.GetQueryableAsync())
                .Where(p => projectIds.Contains(p.Id))
                .Select(p => new ConnectionDocumentDto
                {
                    Id = p.Id,
                    DocumentNumber = p.ProjectName,
                    Status = p.Status.ToString(),
                    Date = p.ExpectedStartDate ?? p.CreationTime,
                    Route = "/projects/" + p.Id
                }).ToList();
            if (projects.Count > 0)
            {
                refGroup.Items.Add(new ConnectionItemDto { DocumentType = "Project", Count = projects.Count, Route = "/projects", Documents = projects });
            }
        }

        if (refGroup.Items.Count > 0) result.Groups.Add(refGroup);

        var siIds = ts.Details
            .Where(d => d.SalesInvoiceId.HasValue)
            .Select(d => d.SalesInvoiceId!.Value)
            .Distinct()
            .ToList();
        if (siIds.Count > 0)
        {
            var siRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesInvoice, Guid>>();
            var sis = (await siRepo.GetQueryableAsync())
                .Where(si => siIds.Contains(si.Id))
                .Select(si => new { si.Id, si.InvoiceNumber, si.Status, si.GrandTotal, si.ExchangeRate, si.IssueDate })
                .ToList()
                .Select(si => new ConnectionDocumentDto
                {
                    Id = si.Id,
                    DocumentNumber = si.InvoiceNumber,
                    Status = si.Status.ToString(),
                    Amount = ToBaseAmount(si.GrandTotal, si.ExchangeRate),
                    Date = si.IssueDate,
                    Route = "/sales/invoices/" + si.Id
                }).ToList();
            if (sis.Count > 0)
            {
                result.Groups.Add(new ConnectionGroupDto
                {
                    Label = "Billing",
                    Items = new List<ConnectionItemDto>
                    {
                        new() { DocumentType = "Sales Invoice", Count = sis.Count, Route = "/sales/invoices", Documents = sis }
                    }
                });
            }
        }

        return result;
    }

    private async Task<DocumentConnectionsDto> GetInstallationNoteConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var noteRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<InstallationNote, Guid>>();
        var note = await noteRepo.FindAsync(id);
        if (note == null) return result;

        var refGroup = new ConnectionGroupDto { Label = "Reference", Items = new() };

        var dnRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<DeliveryNote, Guid>>();
        var dn = await dnRepo.FindAsync(note.DeliveryNoteId);
        if (dn != null)
        {
            refGroup.Items.Add(new ConnectionItemDto
            {
                DocumentType = "Delivery Note",
                Count = 1,
                Route = "/sales/deliveries",
                Documents = new List<ConnectionDocumentDto>
                {
                    new() { Id = dn.Id, DocumentNumber = dn.DeliveryNumber, Status = dn.Status.ToString(), Date = dn.PostingDate, Route = "/sales/deliveries/" + dn.Id }
                }
            });
        }

        var custRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>();
        var cust = await custRepo.FindAsync(note.CustomerId);
        if (cust != null)
        {
            refGroup.Items.Add(new ConnectionItemDto
            {
                DocumentType = "Customer",
                Count = 1,
                Route = "/customers",
                Documents = new List<ConnectionDocumentDto>
                {
                    new() { Id = cust.Id, DocumentNumber = cust.Name, Status = cust.IsActive ? "Active" : "Inactive", Date = cust.CreationTime, Route = "/customers/" + cust.Id }
                }
            });
        }

        if (refGroup.Items.Count > 0) result.Groups.Add(refGroup);

        return result;
    }

    private async Task<DocumentConnectionsDto> GetAssetCapitalizationConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var capRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<AssetCapitalization, Guid>>();
        var cap = (await capRepo.WithDetailsAsync(c => c.ConsumedAssets)).FirstOrDefault(c => c.Id == id)
            ?? await capRepo.FindAsync(id);
        if (cap == null) return result;

        var assetRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Asset, Guid>>();
        var assetIds = new List<Guid> { cap.TargetAssetId };
        assetIds.AddRange(cap.ConsumedAssets.Select(a => a.AssetId));
        var distinctAssetIds = assetIds.Where(a => a != Guid.Empty).Distinct().ToList();
        var assets = (await assetRepo.GetQueryableAsync())
            .Where(a => distinctAssetIds.Contains(a.Id))
            .Select(a => new ConnectionDocumentDto
            {
                Id = a.Id,
                DocumentNumber = a.AssetNumber,
                Status = a.Status.ToString(),
                Amount = a.PurchaseAmount,
                Date = a.PurchaseDate,
                Route = "/assets/" + a.Id
            }).ToList();
        if (assets.Count > 0)
        {
            result.Groups.Add(new ConnectionGroupDto
            {
                Label = "Assets",
                Items = new List<ConnectionItemDto>
                {
                    new() { DocumentType = "Asset", Count = assets.Count, Route = "/assets", Documents = assets }
                }
            });
        }

        if (cap.JournalEntryId.HasValue)
        {
            var jeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JournalEntry, Guid>>();
            var je = await jeRepo.FindAsync(cap.JournalEntryId.Value);
            if (je != null)
            {
                result.Groups.Add(new ConnectionGroupDto
                {
                    Label = "Accounting",
                    Items = new List<ConnectionItemDto>
                    {
                        new()
                        {
                            DocumentType = "Journal Entry",
                            Count = 1,
                            Route = "/accounting/journal-entries",
                            Documents = new List<ConnectionDocumentDto>
                            {
                                new() { Id = je.Id, DocumentNumber = je.EntryNumber, Status = je.Status.ToString(), Amount = je.TotalDebit, Date = je.PostingDate, Route = "/accounting/journal-entries/" + je.Id }
                            }
                        }
                    }
                });
            }
        }

        return result;
    }

    private async Task<DocumentConnectionsDto> GetPackingSlipConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var psRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PackingSlip, Guid>>();
        var ps = await psRepo.FindAsync(id);
        if (ps == null) return result;

        var refGroup = new ConnectionGroupDto { Label = "Reference", Items = new() };

        var dnRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<DeliveryNote, Guid>>();
        var dn = await dnRepo.FindAsync(ps.DeliveryNoteId);
        if (dn != null)
        {
            refGroup.Items.Add(new ConnectionItemDto
            {
                DocumentType = "Delivery Note",
                Count = 1,
                Route = "/sales/deliveries",
                Documents = new List<ConnectionDocumentDto>
                {
                    new() { Id = dn.Id, DocumentNumber = dn.DeliveryNumber, Status = dn.Status.ToString(), Date = dn.PostingDate, Route = "/sales/deliveries/" + dn.Id }
                }
            });

            var custRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>();
            var cust = await custRepo.FindAsync(dn.CustomerId);
            if (cust != null)
            {
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Customer",
                    Count = 1,
                    Route = "/customers",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = cust.Id, DocumentNumber = cust.Name, Status = cust.IsActive ? "Active" : "Inactive", Date = cust.CreationTime, Route = "/customers/" + cust.Id }
                    }
                });
            }
        }

        if (refGroup.Items.Count > 0) result.Groups.Add(refGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetLandedCostVoucherConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var lcvRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<LandedCostVoucher, Guid>>();
        var lcv = (await lcvRepo.WithDetailsAsync(v => v.Items)).FirstOrDefault(v => v.Id == id)
            ?? await lcvRepo.FindAsync(id);
        if (lcv == null) return result;

        var refGroup = new ConnectionGroupDto { Label = "Reference", Items = new() };

        var prIds = lcv.Items
            .Where(i => string.Equals(i.ReceiptType, "PurchaseReceipt", StringComparison.OrdinalIgnoreCase))
            .Select(i => i.ReceiptId).Distinct().ToList();
        if (prIds.Count > 0)
        {
            var prRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseReceipt, Guid>>();
            var prs = (await prRepo.GetQueryableAsync())
                .Where(p => prIds.Contains(p.Id))
                .Select(p => new { p.Id, p.ReceiptNumber, p.Status, p.GrandTotal, p.ExchangeRate, p.PostingDate })
                .ToList()
                .Select(p => new ConnectionDocumentDto
                {
                    Id = p.Id,
                    DocumentNumber = p.ReceiptNumber,
                    Status = p.Status.ToString(),
                    Amount = ToBaseAmount(p.GrandTotal, p.ExchangeRate),
                    Date = p.PostingDate,
                    Route = "/purchasing/receipts/" + p.Id
                }).ToList();
            if (prs.Count > 0)
                refGroup.Items.Add(new ConnectionItemDto { DocumentType = "Purchase Receipt", Count = prs.Count, Route = "/purchasing/receipts", Documents = prs });
        }

        var piIds = lcv.Items
            .Where(i => string.Equals(i.ReceiptType, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase))
            .Select(i => i.ReceiptId).Distinct().ToList();
        if (piIds.Count > 0)
        {
            var piRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseInvoice, Guid>>();
            var pis = (await piRepo.GetQueryableAsync())
                .Where(p => piIds.Contains(p.Id))
                .Select(p => new { p.Id, p.InvoiceNumber, p.Status, p.GrandTotal, p.ExchangeRate, p.IssueDate })
                .ToList()
                .Select(p => new ConnectionDocumentDto
                {
                    Id = p.Id,
                    DocumentNumber = p.InvoiceNumber,
                    Status = p.Status.ToString(),
                    Amount = ToBaseAmount(p.GrandTotal, p.ExchangeRate),
                    Date = p.IssueDate,
                    Route = "/purchasing/invoices/" + p.Id
                }).ToList();
            if (pis.Count > 0)
                refGroup.Items.Add(new ConnectionItemDto { DocumentType = "Purchase Invoice", Count = pis.Count, Route = "/purchasing/invoices", Documents = pis });
        }

        var seIds = lcv.Items
            .Where(i => string.Equals(i.ReceiptType, "StockEntry", StringComparison.OrdinalIgnoreCase))
            .Select(i => i.ReceiptId).Distinct().ToList();
        if (seIds.Count > 0)
        {
            var seRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockEntry, Guid>>();
            var ses = (await seRepo.GetQueryableAsync())
                .Where(s => seIds.Contains(s.Id))
                .Select(s => new ConnectionDocumentDto
                {
                    Id = s.Id,
                    DocumentNumber = s.EntryNumber ?? s.Id.ToString(),
                    Status = s.Status.ToString(),
                    Date = s.PostingDate,
                    Route = "/inventory/stock-entries/" + s.Id
                }).ToList();
            if (ses.Count > 0)
                refGroup.Items.Add(new ConnectionItemDto { DocumentType = "Stock Entry", Count = ses.Count, Route = "/inventory/stock-entries", Documents = ses });
        }

        var scrIds = lcv.Items
            .Where(i => string.Equals(i.ReceiptType, "SubcontractingReceipt", StringComparison.OrdinalIgnoreCase))
            .Select(i => i.ReceiptId).Distinct().ToList();
        if (scrIds.Count > 0)
        {
            var scrRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SubcontractingReceipt, Guid>>();
            var scrs = (await scrRepo.GetQueryableAsync())
                .Where(s => scrIds.Contains(s.Id))
                .Select(s => new ConnectionDocumentDto
                {
                    Id = s.Id,
                    DocumentNumber = s.ReceiptNumber,
                    Status = s.Status.ToString(),
                    Date = s.PostingDate,
                    Route = "/purchasing/subcontracting"
                }).ToList();
            if (scrs.Count > 0)
                refGroup.Items.Add(new ConnectionItemDto { DocumentType = "Subcontracting Receipt", Count = scrs.Count, Route = "/purchasing/subcontracting", Documents = scrs });
        }

        if (refGroup.Items.Count > 0) result.Groups.Add(refGroup);

        var jeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JournalEntry, Guid>>();
        var jes = (await jeRepo.GetQueryableAsync())
            .Where(j => j.ReferenceType == "LandedCostVoucher" && j.ReferenceId == id)
            .Select(j => new ConnectionDocumentDto
            {
                Id = j.Id,
                DocumentNumber = j.EntryNumber,
                Status = j.Status.ToString(),
                Amount = j.TotalDebit,
                Date = j.PostingDate,
                Route = "/accounting/journal-entries/" + j.Id
            }).ToList();
        if (jes.Count > 0)
        {
            result.Groups.Add(new ConnectionGroupDto
            {
                Label = "Accounting",
                Items = new List<ConnectionItemDto>
                {
                    new() { DocumentType = "Journal Entry", Count = jes.Count, Route = "/accounting/journal-entries", Documents = jes }
                }
            });
        }

        return result;
    }

    private async Task<DocumentConnectionsDto> GetPaymentRequestConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var prRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PaymentRequest, Guid>>();
        var pr = await prRepo.FindAsync(id);
        if (pr == null) return result;

        var refGroup = new ConnectionGroupDto { Label = "Reference", Items = new() };

        if (string.Equals(pr.ReferenceDoctype, "SalesInvoice", StringComparison.OrdinalIgnoreCase))
        {
            var siRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesInvoice, Guid>>();
            var si = await siRepo.FindAsync(pr.ReferenceId);
            if (si != null)
            {
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Sales Invoice",
                    Count = 1,
                    Route = "/sales/invoices",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = si.Id, DocumentNumber = si.InvoiceNumber, Status = si.Status.ToString(), Amount = ToBaseAmount(si.GrandTotal, si.ExchangeRate), Date = si.IssueDate, Route = "/sales/invoices/" + si.Id }
                    }
                });
            }
        }
        else if (string.Equals(pr.ReferenceDoctype, "SalesOrder", StringComparison.OrdinalIgnoreCase))
        {
            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrder, Guid>>();
            var so = await soRepo.FindAsync(pr.ReferenceId);
            if (so != null)
            {
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Sales Order",
                    Count = 1,
                    Route = "/sales/orders",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = so.Id, DocumentNumber = so.OrderNumber, Status = so.Status.ToString(), Amount = ToBaseAmount(so.GrandTotal, so.ExchangeRate), Date = so.OrderDate, Route = "/sales/orders/" + so.Id }
                    }
                });
            }
        }
        else if (string.Equals(pr.ReferenceDoctype, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase))
        {
            var piRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseInvoice, Guid>>();
            var pi = await piRepo.FindAsync(pr.ReferenceId);
            if (pi != null)
            {
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Purchase Invoice",
                    Count = 1,
                    Route = "/purchasing/invoices",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = pi.Id, DocumentNumber = pi.InvoiceNumber, Status = pi.Status.ToString(), Amount = ToBaseAmount(pi.GrandTotal, pi.ExchangeRate), Date = pi.IssueDate, Route = "/purchasing/invoices/" + pi.Id }
                    }
                });
            }
        }
        else if (string.Equals(pr.ReferenceDoctype, "PurchaseOrder", StringComparison.OrdinalIgnoreCase))
        {
            var poRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseOrder, Guid>>();
            var po = await poRepo.FindAsync(pr.ReferenceId);
            if (po != null)
            {
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Purchase Order",
                    Count = 1,
                    Route = "/purchasing/orders",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = po.Id, DocumentNumber = po.OrderNumber, Status = po.Status.ToString(), Amount = ToBaseAmount(po.GrandTotal, po.ExchangeRate), Date = po.OrderDate, Route = "/purchasing/orders/" + po.Id }
                    }
                });
            }
        }

        if (pr.SubscriptionId.HasValue)
        {
            var subRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Subscription, Guid>>();
            var sub = await subRepo.FindAsync(pr.SubscriptionId.Value);
            if (sub != null)
            {
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Subscription",
                    Count = 1,
                    Route = "/sales/subscriptions",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = sub.Id, DocumentNumber = sub.SubscriptionNumber ?? sub.Id.ToString(), Status = sub.Status.ToString(), Date = sub.StartDate, Route = "/sales/subscriptions/" + sub.Id }
                    }
                });
            }
        }

        if (refGroup.Items.Count > 0) result.Groups.Add(refGroup);

        var payGroup = new ConnectionGroupDto { Label = "Payments", Items = new() };

        if (pr.PaymentEntryId.HasValue)
        {
            var peRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PaymentEntry, Guid>>();
            var pe = await peRepo.FindAsync(pr.PaymentEntryId.Value);
            if (pe != null)
            {
                payGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Payment Entry",
                    Count = 1,
                    Route = "/accounting/payments",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new()
                        {
                            Id = pe.Id,
                            DocumentNumber = pe.PaymentNumber,
                            Status = pe.Status.ToString(),
                            Amount = ToBasePaymentAmount(pe.PaidAmount, pe.SourceExchangeRate, pe.TargetExchangeRate, pe.ExchangeRate),
                            Date = pe.PostingDate,
                            Route = "/accounting/payments/" + pe.Id
                        }
                    }
                });
            }
        }

        var poOrderRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PaymentOrder, Guid>>();
        var poOrders = (await poOrderRepo.GetQueryableAsync())
            .Where(o => o.References.Any(r => r.ReferenceType == "PaymentRequest" && r.ReferenceId == id))
            .Select(o => new ConnectionDocumentDto
            {
                Id = o.Id,
                DocumentNumber = o.OrderNumber ?? o.Id.ToString(),
                Status = o.Status.ToString(),
                Date = o.PostingDate,
                Route = "/accounting/payment-orders/" + o.Id
            }).ToList();
        if (poOrders.Count > 0)
        {
            payGroup.Items.Add(new ConnectionItemDto { DocumentType = "Payment Order", Count = poOrders.Count, Route = "/accounting/payment-orders", Documents = poOrders });
        }

        if (payGroup.Items.Count > 0) result.Groups.Add(payGroup);

        return result;
    }

    private async Task<DocumentConnectionsDto> GetProformaInvoiceConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var pfRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ProformaInvoice, Guid>>();
        var pf = await pfRepo.FindAsync(id);
        if (pf == null) return result;

        var refGroup = new ConnectionGroupDto { Label = "Reference", Items = new() };

        var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrder, Guid>>();
        var so = await soRepo.FindAsync(pf.SalesOrderId);
        if (so != null)
        {
            refGroup.Items.Add(new ConnectionItemDto
            {
                DocumentType = "Sales Order",
                Count = 1,
                Route = "/sales/orders",
                Documents = new List<ConnectionDocumentDto>
                {
                    new() { Id = so.Id, DocumentNumber = so.OrderNumber, Status = so.Status.ToString(), Amount = ToBaseAmount(so.GrandTotal, so.ExchangeRate), Date = so.OrderDate, Route = "/sales/orders/" + so.Id }
                }
            });
        }

        var custRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>();
        var cust = await custRepo.FindAsync(pf.CustomerId);
        if (cust != null)
        {
            refGroup.Items.Add(new ConnectionItemDto
            {
                DocumentType = "Customer",
                Count = 1,
                Route = "/customers",
                Documents = new List<ConnectionDocumentDto>
                {
                    new() { Id = cust.Id, DocumentNumber = cust.Name, Status = cust.IsActive ? "Active" : "Inactive", Date = cust.CreationTime, Route = "/customers/" + cust.Id }
                }
            });
        }

        if (refGroup.Items.Count > 0) result.Groups.Add(refGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetDunningConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var dunRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Dunning, Guid>>();
        var dun = (await dunRepo.WithDetailsAsync(d => d.OverduePayments)).FirstOrDefault(d => d.Id == id)
            ?? await dunRepo.FindAsync(id);
        if (dun == null) return result;

        var refGroup = new ConnectionGroupDto { Label = "Reference", Items = new() };

        var custRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>();
        var cust = await custRepo.FindAsync(dun.CustomerId);
        if (cust != null)
        {
            refGroup.Items.Add(new ConnectionItemDto
            {
                DocumentType = "Customer",
                Count = 1,
                Route = "/customers",
                Documents = new List<ConnectionDocumentDto>
                {
                    new() { Id = cust.Id, DocumentNumber = cust.Name, Status = cust.IsActive ? "Active" : "Inactive", Date = cust.CreationTime, Route = "/customers/" + cust.Id }
                }
            });
        }

        var siIds = dun.OverduePayments.Select(op => op.SalesInvoiceId).Distinct().ToList();
        if (siIds.Count > 0)
        {
            var siRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesInvoice, Guid>>();
            var sis = (await siRepo.GetQueryableAsync())
                .Where(si => siIds.Contains(si.Id))
                .Select(si => new { si.Id, si.InvoiceNumber, si.Status, si.GrandTotal, si.ExchangeRate, si.IssueDate })
                .ToList()
                .Select(si => new ConnectionDocumentDto
                {
                    Id = si.Id,
                    DocumentNumber = si.InvoiceNumber,
                    Status = si.Status.ToString(),
                    Amount = ToBaseAmount(si.GrandTotal, si.ExchangeRate),
                    Date = si.IssueDate,
                    Route = "/sales/invoices/" + si.Id
                }).ToList();
            if (sis.Count > 0)
                refGroup.Items.Add(new ConnectionItemDto { DocumentType = "Sales Invoice", Count = sis.Count, Route = "/sales/invoices", Documents = sis });
        }

        if (refGroup.Items.Count > 0) result.Groups.Add(refGroup);

        var accGroup = new ConnectionGroupDto { Label = "Accounting", Items = new() };

        var jeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JournalEntry, Guid>>();
        var jes = (await jeRepo.GetQueryableAsync())
            .Where(j => j.ReferenceType == "Dunning" && j.ReferenceId == id)
            .Select(j => new ConnectionDocumentDto
            {
                Id = j.Id,
                DocumentNumber = j.EntryNumber,
                Status = j.Status.ToString(),
                Amount = j.TotalDebit,
                Date = j.PostingDate,
                Route = "/accounting/journal-entries/" + j.Id
            }).ToList();
        if (jes.Count > 0)
            accGroup.Items.Add(new ConnectionItemDto { DocumentType = "Journal Entry", Count = jes.Count, Route = "/accounting/journal-entries", Documents = jes });

        var peRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PaymentEntry, Guid>>();
        var pes = (await peRepo.GetQueryableAsync())
            .Where(pe => pe.References.Any(r => r.ReferenceType == "Dunning" && r.ReferenceId == id))
            .Select(pe => new { pe.Id, pe.PaymentNumber, pe.Status, pe.PaidAmount, pe.SourceExchangeRate, pe.TargetExchangeRate, pe.ExchangeRate, pe.PostingDate })
            .ToList()
            .Select(pe => new ConnectionDocumentDto
            {
                Id = pe.Id,
                DocumentNumber = pe.PaymentNumber,
                Status = pe.Status.ToString(),
                Amount = ToBasePaymentAmount(pe.PaidAmount, pe.SourceExchangeRate, pe.TargetExchangeRate, pe.ExchangeRate),
                Date = pe.PostingDate,
                Route = "/accounting/payments/" + pe.Id
            }).ToList();
        if (pes.Count > 0)
            accGroup.Items.Add(new ConnectionItemDto { DocumentType = "Payment Entry", Count = pes.Count, Route = "/accounting/payments", Documents = pes });

        if (accGroup.Items.Count > 0) result.Groups.Add(accGroup);

        return result;
    }

    private async Task<DocumentConnectionsDto> GetBlanketOrderConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var boRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<BlanketOrder, Guid>>();
        var bo = await boRepo.FindAsync(id);
        if (bo == null) return result;

        var partyGroup = new ConnectionGroupDto { Label = "Party", Items = new() };
        if (string.Equals(bo.OrderType, "Buying", StringComparison.OrdinalIgnoreCase))
        {
            var supRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Supplier, Guid>>();
            var sup = await supRepo.FindAsync(bo.PartyId);
            if (sup != null)
            {
                partyGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Supplier",
                    Count = 1,
                    Route = "/suppliers",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = sup.Id, DocumentNumber = sup.Name, Status = sup.IsActive ? "Active" : "Inactive", Date = sup.CreationTime, Route = "/suppliers/" + sup.Id }
                    }
                });
            }
        }
        else
        {
            var custRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>();
            var cust = await custRepo.FindAsync(bo.PartyId);
            if (cust != null)
            {
                partyGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Customer",
                    Count = 1,
                    Route = "/customers",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = cust.Id, DocumentNumber = cust.Name, Status = cust.IsActive ? "Active" : "Inactive", Date = cust.CreationTime, Route = "/customers/" + cust.Id }
                    }
                });
            }
        }
        if (partyGroup.Items.Count > 0) result.Groups.Add(partyGroup);

        var ordersGroup = new ConnectionGroupDto { Label = "Orders", Items = new() };

        var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrder, Guid>>();
        var sos = (await soRepo.GetQueryableAsync())
            .Where(so => so.Items.Any(i => i.BlanketOrderId == id))
            .Select(so => new { so.Id, so.OrderNumber, so.Status, so.GrandTotal, so.ExchangeRate, so.OrderDate })
            .ToList()
            .Select(so => new ConnectionDocumentDto
            {
                Id = so.Id,
                DocumentNumber = so.OrderNumber,
                Status = so.Status.ToString(),
                Amount = ToBaseAmount(so.GrandTotal, so.ExchangeRate),
                Date = so.OrderDate,
                Route = "/sales/orders/" + so.Id
            }).ToList();
        if (sos.Count > 0)
            ordersGroup.Items.Add(new ConnectionItemDto { DocumentType = "Sales Order", Count = sos.Count, Route = "/sales/orders", Documents = sos });

        var poRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseOrder, Guid>>();
        var pos = (await poRepo.GetQueryableAsync())
            .Where(po => po.Items.Any(i => i.BlanketOrderId == id))
            .Select(po => new { po.Id, po.OrderNumber, po.Status, po.GrandTotal, po.ExchangeRate, po.OrderDate })
            .ToList()
            .Select(po => new ConnectionDocumentDto
            {
                Id = po.Id,
                DocumentNumber = po.OrderNumber,
                Status = po.Status.ToString(),
                Amount = ToBaseAmount(po.GrandTotal, po.ExchangeRate),
                Date = po.OrderDate,
                Route = "/purchasing/orders/" + po.Id
            }).ToList();
        if (pos.Count > 0)
            ordersGroup.Items.Add(new ConnectionItemDto { DocumentType = "Purchase Order", Count = pos.Count, Route = "/purchasing/orders", Documents = pos });

        var qRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Quotation, Guid>>();
        var quotes = (await qRepo.GetQueryableAsync())
            .Where(q => q.Items.Any(i => i.BlanketOrderId == id))
            .Select(q => new ConnectionDocumentDto
            {
                Id = q.Id,
                DocumentNumber = q.QuotationNumber,
                Status = q.Status.ToString(),
                Amount = q.GrandTotal,
                Date = q.IssueDate,
                Route = "/sales/quotations/" + q.Id
            }).ToList();
        if (quotes.Count > 0)
            ordersGroup.Items.Add(new ConnectionItemDto { DocumentType = "Quotation", Count = quotes.Count, Route = "/sales/quotations", Documents = quotes });

        if (ordersGroup.Items.Count > 0) result.Groups.Add(ordersGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetEmployeeConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();

        var payrollGroup = new ConnectionGroupDto { Label = "Payroll", Items = new() };

        var slipRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalarySlip, Guid>>();
        var slips = (await slipRepo.GetQueryableAsync())
            .Where(s => s.EmployeeId == id)
            .Select(s => new ConnectionDocumentDto
            {
                Id = s.Id,
                DocumentNumber = s.EmployeeName ?? s.Id.ToString(),
                Status = s.Status.ToString(),
                Amount = s.NetAmount,
                Date = s.PostingDate,
                Route = "/hr/salary-slips/" + s.Id
            }).ToList();
        if (slips.Count > 0)
            payrollGroup.Items.Add(new ConnectionItemDto { DocumentType = "Salary Slip", Count = slips.Count, Route = "/hr/salary-slips", Documents = slips });

        var loanRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Loan, Guid>>();
        var loans = (await loanRepo.GetQueryableAsync())
            .Where(l => l.EmployeeId == id)
            .Select(l => new ConnectionDocumentDto
            {
                Id = l.Id,
                DocumentNumber = l.LoanNumber,
                Status = l.Status.ToString(),
                Amount = l.LoanAmount,
                Date = l.CreationTime,
                Route = "/hr/loans/" + l.Id
            }).ToList();
        if (loans.Count > 0)
            payrollGroup.Items.Add(new ConnectionItemDto { DocumentType = "Loan", Count = loans.Count, Route = "/hr/loans", Documents = loans });

        if (payrollGroup.Items.Count > 0) result.Groups.Add(payrollGroup);

        var hrGroup = new ConnectionGroupDto { Label = "Leave & Expenses", Items = new() };

        var leaveRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<LeaveApplication, Guid>>();
        var leaves = (await leaveRepo.GetQueryableAsync())
            .Where(l => l.EmployeeId == id)
            .Select(l => new ConnectionDocumentDto
            {
                Id = l.Id,
                DocumentNumber = l.FromDate.ToString("yyyy-MM-dd"),
                Status = l.Status.ToString(),
                Date = l.FromDate,
                Route = "/hr/leave/" + l.Id
            }).ToList();
        if (leaves.Count > 0)
            hrGroup.Items.Add(new ConnectionItemDto { DocumentType = "Leave Application", Count = leaves.Count, Route = "/hr/leave", Documents = leaves });

        var claimRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ExpenseClaim, Guid>>();
        var claims = (await claimRepo.GetQueryableAsync())
            .Where(c => c.EmployeeId == id)
            .Select(c => new ConnectionDocumentDto
            {
                Id = c.Id,
                DocumentNumber = c.ExpenseType ?? c.Id.ToString(),
                Status = c.Status.ToString(),
                Amount = c.TotalClaimedAmount,
                Date = c.PostingDate,
                Route = "/hr/expense-claims/" + c.Id
            }).ToList();
        if (claims.Count > 0)
            hrGroup.Items.Add(new ConnectionItemDto { DocumentType = "Expense Claim", Count = claims.Count, Route = "/hr/expense-claims", Documents = claims });

        var tsRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Timesheet, Guid>>();
        var timesheets = (await tsRepo.GetQueryableAsync())
            .Where(t => t.EmployeeId == id)
            .Select(t => new ConnectionDocumentDto
            {
                Id = t.Id,
                DocumentNumber = t.StartDate.ToString("yyyy-MM-dd") + " - " + t.EndDate.ToString("yyyy-MM-dd"),
                Status = t.Status.ToString(),
                Date = t.StartDate,
                Route = "/projects/timesheets/" + t.Id
            }).ToList();
        if (timesheets.Count > 0)
            hrGroup.Items.Add(new ConnectionItemDto { DocumentType = "Timesheet", Count = timesheets.Count, Route = "/projects/timesheets", Documents = timesheets });

        if (hrGroup.Items.Count > 0) result.Groups.Add(hrGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetProjectConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var projRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Project, Guid>>();
        var proj = await projRepo.FindAsync(id);
        if (proj == null) return result;

        var refGroup = new ConnectionGroupDto { Label = "Reference", Items = new() };
        if (proj.CustomerId.HasValue)
        {
            var custRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>();
            var cust = await custRepo.FindAsync(proj.CustomerId.Value);
            if (cust != null)
            {
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Customer",
                    Count = 1,
                    Route = "/customers",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = cust.Id, DocumentNumber = cust.Name, Status = cust.IsActive ? "Active" : "Inactive", Date = cust.CreationTime, Route = "/customers/" + cust.Id }
                    }
                });
            }
        }

        var tsRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Timesheet, Guid>>();
        var timesheets = (await tsRepo.GetQueryableAsync())
            .Where(t => t.Details.Any(d => d.ProjectId == id))
            .Select(t => new ConnectionDocumentDto
            {
                Id = t.Id,
                DocumentNumber = t.StartDate.ToString("yyyy-MM-dd") + " - " + t.EndDate.ToString("yyyy-MM-dd"),
                Status = t.Status.ToString(),
                Date = t.StartDate,
                Route = "/projects/timesheets/" + t.Id
            }).ToList();
        if (timesheets.Count > 0)
            refGroup.Items.Add(new ConnectionItemDto { DocumentType = "Timesheet", Count = timesheets.Count, Route = "/projects/timesheets", Documents = timesheets });

        if (refGroup.Items.Count > 0) result.Groups.Add(refGroup);

        var txnGroup = new ConnectionGroupDto { Label = "Transactions", Items = new() };

        var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrder, Guid>>();
        var sos = (await soRepo.GetQueryableAsync())
            .Where(so => so.ProjectId == id || so.Items.Any(i => i.ProjectId == id))
            .Select(so => new { so.Id, so.OrderNumber, so.Status, so.GrandTotal, so.ExchangeRate, so.OrderDate })
            .ToList()
            .Select(so => new ConnectionDocumentDto
            {
                Id = so.Id,
                DocumentNumber = so.OrderNumber,
                Status = so.Status.ToString(),
                Amount = ToBaseAmount(so.GrandTotal, so.ExchangeRate),
                Date = so.OrderDate,
                Route = "/sales/orders/" + so.Id
            }).ToList();
        if (sos.Count > 0)
            txnGroup.Items.Add(new ConnectionItemDto { DocumentType = "Sales Order", Count = sos.Count, Route = "/sales/orders", Documents = sos });

        var siRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesInvoice, Guid>>();
        var sis = (await siRepo.GetQueryableAsync())
            .Where(si => si.ProjectId == id)
            .Select(si => new { si.Id, si.InvoiceNumber, si.Status, si.GrandTotal, si.ExchangeRate, si.IssueDate })
            .ToList()
            .Select(si => new ConnectionDocumentDto
            {
                Id = si.Id,
                DocumentNumber = si.InvoiceNumber,
                Status = si.Status.ToString(),
                Amount = ToBaseAmount(si.GrandTotal, si.ExchangeRate),
                Date = si.IssueDate,
                Route = "/sales/invoices/" + si.Id
            }).ToList();
        if (sis.Count > 0)
            txnGroup.Items.Add(new ConnectionItemDto { DocumentType = "Sales Invoice", Count = sis.Count, Route = "/sales/invoices", Documents = sis });

        var poRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseOrder, Guid>>();
        var pos = (await poRepo.GetQueryableAsync())
            .Where(po => po.ProjectId == id || po.Items.Any(i => i.ProjectId == id))
            .Select(po => new { po.Id, po.OrderNumber, po.Status, po.GrandTotal, po.ExchangeRate, po.OrderDate })
            .ToList()
            .Select(po => new ConnectionDocumentDto
            {
                Id = po.Id,
                DocumentNumber = po.OrderNumber,
                Status = po.Status.ToString(),
                Amount = ToBaseAmount(po.GrandTotal, po.ExchangeRate),
                Date = po.OrderDate,
                Route = "/purchasing/orders/" + po.Id
            }).ToList();
        if (pos.Count > 0)
            txnGroup.Items.Add(new ConnectionItemDto { DocumentType = "Purchase Order", Count = pos.Count, Route = "/purchasing/orders", Documents = pos });

        var seRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockEntry, Guid>>();
        var ses = (await seRepo.GetQueryableAsync())
            .Where(se => se.ProjectId == id)
            .Select(se => new ConnectionDocumentDto
            {
                Id = se.Id,
                DocumentNumber = se.EntryNumber ?? se.Id.ToString(),
                Status = se.Status.ToString(),
                Date = se.PostingDate,
                Route = "/inventory/stock-entries/" + se.Id
            }).ToList();
        if (ses.Count > 0)
            txnGroup.Items.Add(new ConnectionItemDto { DocumentType = "Stock Entry", Count = ses.Count, Route = "/inventory/stock-entries", Documents = ses });

        if (txnGroup.Items.Count > 0) result.Groups.Add(txnGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetLeadConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var leadRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<CRM.Entities.Lead, Guid>>();
        var lead = await leadRepo.FindAsync(id);
        if (lead == null) return result;

        var crmGroup = new ConnectionGroupDto { Label = "Conversion", Items = new() };

        var oppRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<CRM.Entities.Opportunity, Guid>>();
        var opps = (await oppRepo.GetQueryableAsync())
            .Where(o => o.LeadId == id || (lead.ConvertedOpportunityId.HasValue && o.Id == lead.ConvertedOpportunityId.Value))
            .Select(o => new ConnectionDocumentDto
            {
                Id = o.Id,
                DocumentNumber = o.OpportunityNumber,
                Status = o.Status.ToString(),
                Date = o.CreationTime,
                Route = "/crm/opportunities/" + o.Id
            }).ToList();
        if (opps.Count > 0)
            crmGroup.Items.Add(new ConnectionItemDto { DocumentType = "Opportunity", Count = opps.Count, Route = "/crm/opportunities", Documents = opps });

        if (lead.ConvertedCustomerId.HasValue)
        {
            var custRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>();
            var cust = await custRepo.FindAsync(lead.ConvertedCustomerId.Value);
            if (cust != null)
            {
                crmGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Customer",
                    Count = 1,
                    Route = "/customers",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = cust.Id, DocumentNumber = cust.Name, Status = cust.IsActive ? "Active" : "Inactive", Date = cust.CreationTime, Route = "/customers/" + cust.Id }
                    }
                });
            }
        }

        if (crmGroup.Items.Count > 0) result.Groups.Add(crmGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetOpportunityConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var oppRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<CRM.Entities.Opportunity, Guid>>();
        var opp = await oppRepo.FindAsync(id);
        if (opp == null) return result;

        var refGroup = new ConnectionGroupDto { Label = "Reference", Items = new() };

        if (opp.LeadId.HasValue)
        {
            var leadRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<CRM.Entities.Lead, Guid>>();
            var lead = await leadRepo.FindAsync(opp.LeadId.Value);
            if (lead != null)
            {
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Lead",
                    Count = 1,
                    Route = "/crm/leads",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = lead.Id, DocumentNumber = lead.LeadNumber, Status = lead.Status.ToString(), Date = lead.CreationTime, Route = "/crm/leads/" + lead.Id }
                    }
                });
            }
        }

        if (opp.CustomerId.HasValue)
        {
            var custRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>();
            var cust = await custRepo.FindAsync(opp.CustomerId.Value);
            if (cust != null)
            {
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Customer",
                    Count = 1,
                    Route = "/customers",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = cust.Id, DocumentNumber = cust.Name, Status = cust.IsActive ? "Active" : "Inactive", Date = cust.CreationTime, Route = "/customers/" + cust.Id }
                    }
                });
            }
        }

        if (refGroup.Items.Count > 0) result.Groups.Add(refGroup);

        var qRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Quotation, Guid>>();
        var quotes = (await qRepo.GetQueryableAsync())
            .Where(q => q.OpportunityId == id)
            .Select(q => new ConnectionDocumentDto
            {
                Id = q.Id,
                DocumentNumber = q.QuotationNumber,
                Status = q.Status.ToString(),
                Amount = q.GrandTotal,
                Date = q.IssueDate,
                Route = "/sales/quotations/" + q.Id
            }).ToList();
        if (quotes.Count > 0)
        {
            result.Groups.Add(new ConnectionGroupDto
            {
                Label = "Pre-Sales",
                Items = new List<ConnectionItemDto>
                {
                    new() { DocumentType = "Quotation", Count = quotes.Count, Route = "/sales/quotations", Documents = quotes }
                }
            });
        }

        return result;
    }

    private async Task<DocumentConnectionsDto> GetSubscriptionConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var subRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Subscription, Guid>>();
        var sub = await subRepo.FindAsync(id);
        if (sub == null) return result;

        var partyGroup = new ConnectionGroupDto { Label = "Party", Items = new() };
        if (string.Equals(sub.PartyType, "Supplier", StringComparison.OrdinalIgnoreCase))
        {
            var supRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Supplier, Guid>>();
            var sup = await supRepo.FindAsync(sub.PartyId);
            if (sup != null)
            {
                partyGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Supplier",
                    Count = 1,
                    Route = "/suppliers",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = sup.Id, DocumentNumber = sup.Name, Status = sup.IsActive ? "Active" : "Inactive", Date = sup.CreationTime, Route = "/suppliers/" + sup.Id }
                    }
                });
            }
        }
        else
        {
            var custRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>();
            var cust = await custRepo.FindAsync(sub.PartyId);
            if (cust != null)
            {
                partyGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Customer",
                    Count = 1,
                    Route = "/customers",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = cust.Id, DocumentNumber = cust.Name, Status = cust.IsActive ? "Active" : "Inactive", Date = cust.CreationTime, Route = "/customers/" + cust.Id }
                    }
                });
            }
        }
        if (partyGroup.Items.Count > 0) result.Groups.Add(partyGroup);

        var billingGroup = new ConnectionGroupDto { Label = "Billing", Items = new() };

        var siRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesInvoice, Guid>>();
        var sis = (await siRepo.GetQueryableAsync())
            .Where(si => si.SubscriptionId == id)
            .Select(si => new { si.Id, si.InvoiceNumber, si.Status, si.GrandTotal, si.ExchangeRate, si.IssueDate })
            .ToList()
            .Select(si => new ConnectionDocumentDto
            {
                Id = si.Id,
                DocumentNumber = si.InvoiceNumber,
                Status = si.Status.ToString(),
                Amount = ToBaseAmount(si.GrandTotal, si.ExchangeRate),
                Date = si.IssueDate,
                Route = "/sales/invoices/" + si.Id
            }).ToList();
        if (sis.Count > 0)
            billingGroup.Items.Add(new ConnectionItemDto { DocumentType = "Sales Invoice", Count = sis.Count, Route = "/sales/invoices", Documents = sis });

        var prRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PaymentRequest, Guid>>();
        var prs = (await prRepo.GetQueryableAsync())
            .Where(pr => pr.SubscriptionId == id)
            .Select(pr => new ConnectionDocumentDto
            {
                Id = pr.Id,
                DocumentNumber = pr.ReferenceNumber ?? pr.Id.ToString(),
                Status = pr.Status.ToString(),
                Amount = pr.GrandTotal,
                Date = pr.CreationTime,
                Route = "/accounting/payment-requests/" + pr.Id
            }).ToList();
        if (prs.Count > 0)
            billingGroup.Items.Add(new ConnectionItemDto { DocumentType = "Payment Request", Count = prs.Count, Route = "/accounting/payment-requests", Documents = prs });

        if (billingGroup.Items.Count > 0) result.Groups.Add(billingGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetContractConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var conRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<CRM.Entities.Contract, Guid>>();
        var con = await conRepo.FindAsync(id);
        if (con == null) return result;

        var partyGroup = new ConnectionGroupDto { Label = "Party", Items = new() };
        if (string.Equals(con.PartyType, "Supplier", StringComparison.OrdinalIgnoreCase))
        {
            var supRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Supplier, Guid>>();
            var sup = await supRepo.FindAsync(con.PartyId);
            if (sup != null)
            {
                partyGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Supplier",
                    Count = 1,
                    Route = "/suppliers",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = sup.Id, DocumentNumber = sup.Name, Status = sup.IsActive ? "Active" : "Inactive", Date = sup.CreationTime, Route = "/suppliers/" + sup.Id }
                    }
                });
            }
        }
        else if (string.Equals(con.PartyType, "Employee", StringComparison.OrdinalIgnoreCase))
        {
            var empRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Employee, Guid>>();
            var emp = await empRepo.FindAsync(con.PartyId);
            if (emp != null)
            {
                partyGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Employee",
                    Count = 1,
                    Route = "/hr/employees",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = emp.Id, DocumentNumber = emp.FullName, Status = emp.Status.ToString(), Date = emp.DateOfJoining, Route = "/hr/employees/" + emp.Id }
                    }
                });
            }
        }
        else
        {
            var custRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>();
            var cust = await custRepo.FindAsync(con.PartyId);
            if (cust != null)
            {
                partyGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Customer",
                    Count = 1,
                    Route = "/customers",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = cust.Id, DocumentNumber = cust.Name, Status = cust.IsActive ? "Active" : "Inactive", Date = cust.CreationTime, Route = "/customers/" + cust.Id }
                    }
                });
            }
        }

        if (partyGroup.Items.Count > 0) result.Groups.Add(partyGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetExchangeRateRevaluationConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var jeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JournalEntry, Guid>>();
        var jes = (await jeRepo.GetQueryableAsync())
            .Where(j => j.ReferenceType == "ExchangeRateRevaluation" && j.ReferenceId == id)
            .Select(j => new ConnectionDocumentDto
            {
                Id = j.Id,
                DocumentNumber = j.EntryNumber,
                Status = j.Status.ToString(),
                Amount = j.TotalDebit,
                Date = j.PostingDate,
                Route = "/accounting/journal-entries/" + j.Id
            }).ToList();
        if (jes.Count > 0)
        {
            result.Groups.Add(new ConnectionGroupDto
            {
                Label = "Accounting",
                Items = new List<ConnectionItemDto>
                {
                    new() { DocumentType = "Journal Entry", Count = jes.Count, Route = "/accounting/journal-entries", Documents = jes }
                }
            });
        }
        return result;
    }

    private async Task<DocumentConnectionsDto> GetProcessDeferredAccountingConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var jeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JournalEntry, Guid>>();
        var jes = (await jeRepo.GetQueryableAsync())
            .Where(j => j.ReferenceType == "ProcessDeferredAccounting" && j.ReferenceId == id)
            .Select(j => new ConnectionDocumentDto
            {
                Id = j.Id,
                DocumentNumber = j.EntryNumber,
                Status = j.Status.ToString(),
                Amount = j.TotalDebit,
                Date = j.PostingDate,
                Route = "/accounting/journal-entries/" + j.Id
            }).ToList();
        if (jes.Count > 0)
        {
            result.Groups.Add(new ConnectionGroupDto
            {
                Label = "Accounting",
                Items = new List<ConnectionItemDto>
                {
                    new() { DocumentType = "Journal Entry", Count = jes.Count, Route = "/accounting/journal-entries", Documents = jes }
                }
            });
        }
        return result;
    }

    private async Task<DocumentConnectionsDto> GetUnreconcilePaymentConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var unrecRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<UnreconcilePayment, Guid>>();
        var doc = (await unrecRepo.WithDetailsAsync(u => u.Allocations)).FirstOrDefault(u => u.Id == id)
            ?? await unrecRepo.FindAsync(id);
        if (doc == null) return result;

        var srcGroup = new ConnectionGroupDto { Label = "Source Voucher", Items = new() };
        if (doc.VoucherType == Accounting.UnreconcileVoucherType.PaymentEntry)
        {
            var peRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PaymentEntry, Guid>>();
            var pe = await peRepo.FindAsync(doc.VoucherId);
            if (pe != null)
            {
                srcGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Payment Entry",
                    Count = 1,
                    Route = "/accounting/payments",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new()
                        {
                            Id = pe.Id,
                            DocumentNumber = pe.PaymentNumber,
                            Status = pe.Status.ToString(),
                            Amount = ToBasePaymentAmount(pe.PaidAmount, pe.SourceExchangeRate, pe.TargetExchangeRate, pe.ExchangeRate),
                            Date = pe.PostingDate,
                            Route = "/accounting/payments/" + pe.Id
                        }
                    }
                });
            }
        }
        else
        {
            var jeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JournalEntry, Guid>>();
            var je = await jeRepo.FindAsync(doc.VoucherId);
            if (je != null)
            {
                srcGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Journal Entry",
                    Count = 1,
                    Route = "/accounting/journal-entries",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = je.Id, DocumentNumber = je.EntryNumber, Status = je.Status.ToString(), Amount = je.TotalDebit, Date = je.PostingDate, Route = "/accounting/journal-entries/" + je.Id }
                    }
                });
            }
        }
        if (srcGroup.Items.Count > 0) result.Groups.Add(srcGroup);

        var againstGroup = new ConnectionGroupDto { Label = "Against Vouchers", Items = new() };
        var siIds = doc.Allocations
            .Where(a => string.Equals(a.AgainstVoucherType, "SalesInvoice", StringComparison.OrdinalIgnoreCase))
            .Select(a => a.AgainstVoucherId).Distinct().ToList();
        if (siIds.Count > 0)
        {
            var siRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesInvoice, Guid>>();
            var sis = (await siRepo.GetQueryableAsync())
                .Where(si => siIds.Contains(si.Id))
                .Select(si => new { si.Id, si.InvoiceNumber, si.Status, si.GrandTotal, si.ExchangeRate, si.IssueDate })
                .ToList()
                .Select(si => new ConnectionDocumentDto
                {
                    Id = si.Id,
                    DocumentNumber = si.InvoiceNumber,
                    Status = si.Status.ToString(),
                    Amount = ToBaseAmount(si.GrandTotal, si.ExchangeRate),
                    Date = si.IssueDate,
                    Route = "/sales/invoices/" + si.Id
                }).ToList();
            if (sis.Count > 0)
                againstGroup.Items.Add(new ConnectionItemDto { DocumentType = "Sales Invoice", Count = sis.Count, Route = "/sales/invoices", Documents = sis });
        }

        var piIds = doc.Allocations
            .Where(a => string.Equals(a.AgainstVoucherType, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase))
            .Select(a => a.AgainstVoucherId).Distinct().ToList();
        if (piIds.Count > 0)
        {
            var piRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseInvoice, Guid>>();
            var pis = (await piRepo.GetQueryableAsync())
                .Where(pi => piIds.Contains(pi.Id))
                .Select(pi => new { pi.Id, pi.InvoiceNumber, pi.Status, pi.GrandTotal, pi.ExchangeRate, pi.IssueDate })
                .ToList()
                .Select(pi => new ConnectionDocumentDto
                {
                    Id = pi.Id,
                    DocumentNumber = pi.InvoiceNumber,
                    Status = pi.Status.ToString(),
                    Amount = ToBaseAmount(pi.GrandTotal, pi.ExchangeRate),
                    Date = pi.IssueDate,
                    Route = "/purchasing/invoices/" + pi.Id
                }).ToList();
            if (pis.Count > 0)
                againstGroup.Items.Add(new ConnectionItemDto { DocumentType = "Purchase Invoice", Count = pis.Count, Route = "/purchasing/invoices", Documents = pis });
        }

        var soIds = doc.Allocations
            .Where(a => string.Equals(a.AgainstVoucherType, "SalesOrder", StringComparison.OrdinalIgnoreCase))
            .Select(a => a.AgainstVoucherId).Distinct().ToList();
        if (soIds.Count > 0)
        {
            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrder, Guid>>();
            var sos = (await soRepo.GetQueryableAsync())
                .Where(so => soIds.Contains(so.Id))
                .Select(so => new { so.Id, so.OrderNumber, so.Status, so.GrandTotal, so.ExchangeRate, so.OrderDate })
                .ToList()
                .Select(so => new ConnectionDocumentDto
                {
                    Id = so.Id,
                    DocumentNumber = so.OrderNumber,
                    Status = so.Status.ToString(),
                    Amount = ToBaseAmount(so.GrandTotal, so.ExchangeRate),
                    Date = so.OrderDate,
                    Route = "/sales/orders/" + so.Id
                }).ToList();
            if (sos.Count > 0)
                againstGroup.Items.Add(new ConnectionItemDto { DocumentType = "Sales Order", Count = sos.Count, Route = "/sales/orders", Documents = sos });
        }

        var poIds = doc.Allocations
            .Where(a => string.Equals(a.AgainstVoucherType, "PurchaseOrder", StringComparison.OrdinalIgnoreCase))
            .Select(a => a.AgainstVoucherId).Distinct().ToList();
        if (poIds.Count > 0)
        {
            var poRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseOrder, Guid>>();
            var pos = (await poRepo.GetQueryableAsync())
                .Where(po => poIds.Contains(po.Id))
                .Select(po => new { po.Id, po.OrderNumber, po.Status, po.GrandTotal, po.ExchangeRate, po.OrderDate })
                .ToList()
                .Select(po => new ConnectionDocumentDto
                {
                    Id = po.Id,
                    DocumentNumber = po.OrderNumber,
                    Status = po.Status.ToString(),
                    Amount = ToBaseAmount(po.GrandTotal, po.ExchangeRate),
                    Date = po.OrderDate,
                    Route = "/purchasing/orders/" + po.Id
                }).ToList();
            if (pos.Count > 0)
                againstGroup.Items.Add(new ConnectionItemDto { DocumentType = "Purchase Order", Count = pos.Count, Route = "/purchasing/orders", Documents = pos });
        }

        if (againstGroup.Items.Count > 0) result.Groups.Add(againstGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetStockReconciliationConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var jeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JournalEntry, Guid>>();
        var jes = (await jeRepo.GetQueryableAsync())
            .Where(j => j.ReferenceType == "StockReconciliation" && j.ReferenceId == id)
            .Select(j => new ConnectionDocumentDto
            {
                Id = j.Id,
                DocumentNumber = j.EntryNumber,
                Status = j.Status.ToString(),
                Amount = j.TotalDebit,
                Date = j.PostingDate,
                Route = "/accounting/journal-entries/" + j.Id
            }).ToList();
        if (jes.Count > 0)
        {
            result.Groups.Add(new ConnectionGroupDto
            {
                Label = "Accounting",
                Items = new List<ConnectionItemDto>
                {
                    new() { DocumentType = "Journal Entry", Count = jes.Count, Route = "/accounting/journal-entries", Documents = jes }
                }
            });
        }
        return result;
    }

    private async Task<DocumentConnectionsDto> GetPosOpeningEntryConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var openRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PosOpeningEntry, Guid>>();
        var opening = await openRepo.FindAsync(id);
        if (opening == null) return result;

        var closeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PosClosingEntry, Guid>>();
        var closings = (await closeRepo.GetQueryableAsync())
            .Where(c => c.PosOpeningEntryId == id || (opening.PosClosingEntryId.HasValue && c.Id == opening.PosClosingEntryId.Value))
            .Select(c => new ConnectionDocumentDto
            {
                Id = c.Id,
                DocumentNumber = c.PostingDate.ToString("yyyy-MM-dd"),
                Status = c.Status.ToString(),
                Amount = c.GrandTotal,
                Date = c.PostingDate,
                Route = "/sales/pos-closing/" + c.Id
            }).ToList();
        if (closings.Count > 0)
        {
            result.Groups.Add(new ConnectionGroupDto
            {
                Label = "Shift Closing",
                Items = new List<ConnectionItemDto>
                {
                    new() { DocumentType = "POS Closing Entry", Count = closings.Count, Route = "/sales/pos-closing", Documents = closings }
                }
            });
        }
        return result;
    }

    private async Task<DocumentConnectionsDto> GetPosClosingEntryConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var closeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PosClosingEntry, Guid>>();
        var closing = (await closeRepo.WithDetailsAsync(c => c.Invoices)).FirstOrDefault(c => c.Id == id)
            ?? await closeRepo.FindAsync(id);
        if (closing == null) return result;

        var refGroup = new ConnectionGroupDto { Label = "Shift", Items = new() };
        var openRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PosOpeningEntry, Guid>>();
        var opening = await openRepo.FindAsync(closing.PosOpeningEntryId);
        if (opening != null)
        {
            refGroup.Items.Add(new ConnectionItemDto
            {
                DocumentType = "POS Opening Entry",
                Count = 1,
                Route = "/sales/pos-opening",
                Documents = new List<ConnectionDocumentDto>
                {
                    new() { Id = opening.Id, DocumentNumber = opening.OpeningDate.ToString("yyyy-MM-dd"), Status = opening.Status.ToString(), Date = opening.OpeningDate, Route = "/sales/pos-opening/" + opening.Id }
                }
            });
        }
        if (refGroup.Items.Count > 0) result.Groups.Add(refGroup);

        var invIds = closing.Invoices.Select(i => i.PosInvoiceId).Distinct().ToList();
        if (invIds.Count > 0)
        {
            var siRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesInvoice, Guid>>();
            var sis = (await siRepo.GetQueryableAsync())
                .Where(si => invIds.Contains(si.Id))
                .Select(si => new { si.Id, si.InvoiceNumber, si.Status, si.GrandTotal, si.ExchangeRate, si.IssueDate })
                .ToList()
                .Select(si => new ConnectionDocumentDto
                {
                    Id = si.Id,
                    DocumentNumber = si.InvoiceNumber,
                    Status = si.Status.ToString(),
                    Amount = ToBaseAmount(si.GrandTotal, si.ExchangeRate),
                    Date = si.IssueDate,
                    Route = "/sales/invoices/" + si.Id
                }).ToList();
            if (sis.Count > 0)
            {
                result.Groups.Add(new ConnectionGroupDto
                {
                    Label = "Invoices",
                    Items = new List<ConnectionItemDto>
                    {
                        new() { DocumentType = "Sales Invoice", Count = sis.Count, Route = "/sales/invoices", Documents = sis }
                    }
                });
            }
        }

        var jeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JournalEntry, Guid>>();
        var jes = (await jeRepo.GetQueryableAsync())
            .Where(j => j.ReferenceType == "PosClosingEntry" && j.ReferenceId == id)
            .Select(j => new ConnectionDocumentDto
            {
                Id = j.Id,
                DocumentNumber = j.EntryNumber,
                Status = j.Status.ToString(),
                Amount = j.TotalDebit,
                Date = j.PostingDate,
                Route = "/accounting/journal-entries/" + j.Id
            }).ToList();
        if (jes.Count > 0)
        {
            result.Groups.Add(new ConnectionGroupDto
            {
                Label = "Accounting",
                Items = new List<ConnectionItemDto>
                {
                    new() { DocumentType = "Journal Entry", Count = jes.Count, Route = "/accounting/journal-entries", Documents = jes }
                }
            });
        }

        return result;
    }

    private async Task<DocumentConnectionsDto> GetBankAccountConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var baRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<BankAccount, Guid>>();
        var ba = await baRepo.FindAsync(id);
        if (ba == null) return result;

        var payGroup = new ConnectionGroupDto { Label = "Payments", Items = new() };

        if (ba.AccountId != Guid.Empty)
        {
            var peRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PaymentEntry, Guid>>();
            var pes = (await peRepo.GetQueryableAsync())
                .Where(p => p.PaidFromAccountId == ba.AccountId || p.PaidToAccountId == ba.AccountId)
                .OrderByDescending(p => p.PostingDate)
                .Take(20)
                .Select(p => new { p.Id, p.PaymentNumber, p.Status, p.PaidAmount, p.SourceExchangeRate, p.TargetExchangeRate, p.ExchangeRate, p.PostingDate })
                .ToList()
                .Select(p => new ConnectionDocumentDto
                {
                    Id = p.Id,
                    DocumentNumber = p.PaymentNumber,
                    Status = p.Status.ToString(),
                    Amount = ToBasePaymentAmount(p.PaidAmount, p.SourceExchangeRate, p.TargetExchangeRate, p.ExchangeRate),
                    Date = p.PostingDate,
                    Route = "/accounting/payments/" + p.Id
                }).ToList();
            if (pes.Count > 0)
                payGroup.Items.Add(new ConnectionItemDto { DocumentType = "Payment Entry", Count = pes.Count, Route = "/accounting/payments", Documents = pes });
        }

        var poOrderRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PaymentOrder, Guid>>();
        var poOrders = (await poOrderRepo.GetQueryableAsync())
            .Where(o => o.CompanyBankAccountId == id)
            .OrderByDescending(o => o.PostingDate)
            .Take(20)
            .Select(o => new ConnectionDocumentDto
            {
                Id = o.Id,
                DocumentNumber = o.OrderNumber ?? o.Id.ToString(),
                Status = o.Status.ToString(),
                Date = o.PostingDate,
                Route = "/accounting/payment-orders/" + o.Id
            }).ToList();
        if (poOrders.Count > 0)
            payGroup.Items.Add(new ConnectionItemDto { DocumentType = "Payment Order", Count = poOrders.Count, Route = "/accounting/payment-orders", Documents = poOrders });

        var prRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PaymentRequest, Guid>>();
        var prs = (await prRepo.GetQueryableAsync())
            .Where(r => r.BankAccountId == id)
            .OrderByDescending(r => r.CreationTime)
            .Take(20)
            .Select(r => new ConnectionDocumentDto
            {
                Id = r.Id,
                DocumentNumber = r.ReferenceNumber ?? r.Id.ToString(),
                Status = r.Status.ToString(),
                Amount = r.GrandTotal,
                Date = r.CreationTime,
                Route = "/accounting/payment-requests/" + r.Id
            }).ToList();
        if (prs.Count > 0)
            payGroup.Items.Add(new ConnectionItemDto { DocumentType = "Payment Request", Count = prs.Count, Route = "/accounting/payment-requests", Documents = prs });

        if (payGroup.Items.Count > 0) result.Groups.Add(payGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetStockReservationEntryConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var sreRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockReservationEntry, Guid>>();
        var sre = await sreRepo.FindAsync(id);
        if (sre == null) return result;

        var refGroup = new ConnectionGroupDto { Label = "Reference", Items = new() };

        if (string.Equals(sre.VoucherType, "SalesOrder", StringComparison.OrdinalIgnoreCase))
        {
            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrder, Guid>>();
            var so = await soRepo.FindAsync(sre.VoucherId);
            if (so != null)
            {
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Sales Order",
                    Count = 1,
                    Route = "/sales/orders",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = so.Id, DocumentNumber = so.OrderNumber, Status = so.Status.ToString(), Amount = ToBaseAmount(so.GrandTotal, so.ExchangeRate), Date = so.OrderDate, Route = "/sales/orders/" + so.Id }
                    }
                });
            }
        }

        var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Item, Guid>>();
        var item = await itemRepo.FindAsync(sre.ItemId);
        if (item != null)
        {
            refGroup.Items.Add(new ConnectionItemDto
            {
                DocumentType = "Item",
                Count = 1,
                Route = "/inventory/items",
                Documents = new List<ConnectionDocumentDto>
                {
                    new() { Id = item.Id, DocumentNumber = item.ItemCode, Status = item.IsActive ? "Active" : "Inactive", Date = item.CreationTime, Route = "/inventory/items/" + item.Id }
                }
            });
        }

        var whRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Warehouse, Guid>>();
        var wh = await whRepo.FindAsync(sre.WarehouseId);
        if (wh != null)
        {
            refGroup.Items.Add(new ConnectionItemDto
            {
                DocumentType = "Warehouse",
                Count = 1,
                Route = "/inventory/warehouses",
                Documents = new List<ConnectionDocumentDto>
                {
                    new() { Id = wh.Id, DocumentNumber = wh.Name, Status = wh.IsActive ? "Active" : "Inactive", Date = wh.CreationTime, Route = "/inventory/warehouses" }
                }
            });
        }

        if (refGroup.Items.Count > 0) result.Groups.Add(refGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetMaintenanceVisitConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var visitRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MaintenanceVisit, Guid>>();
        var visit = await visitRepo.FindAsync(id);
        if (visit == null) return result;

        var refGroup = new ConnectionGroupDto { Label = "Reference", Items = new() };

        if (visit.CustomerId.HasValue)
        {
            var custRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>();
            var cust = await custRepo.FindAsync(visit.CustomerId.Value);
            if (cust != null)
            {
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Customer",
                    Count = 1,
                    Route = "/customers",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = cust.Id, DocumentNumber = cust.Name, Status = cust.IsActive ? "Active" : "Inactive", Date = cust.CreationTime, Route = "/customers/" + cust.Id }
                    }
                });
            }
        }

        if (visit.MaintenanceScheduleId.HasValue)
        {
            var schedRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MaintenanceSchedule, Guid>>();
            var sched = await schedRepo.FindAsync(visit.MaintenanceScheduleId.Value);
            if (sched != null)
            {
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Maintenance Schedule",
                    Count = 1,
                    Route = "/maintenance/schedules",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = sched.Id, DocumentNumber = sched.StartDate.ToString("yyyy-MM-dd") + " - " + sched.EndDate.ToString("yyyy-MM-dd"), Status = sched.Status.ToString(), Date = sched.StartDate, Route = "/maintenance/schedules/" + sched.Id }
                    }
                });
            }
        }

        if (visit.WarrantyClaimId.HasValue)
        {
            var wcRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<WarrantyClaim, Guid>>();
            var wc = await wcRepo.FindAsync(visit.WarrantyClaimId.Value);
            if (wc != null)
            {
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Warranty Claim",
                    Count = 1,
                    Route = "/maintenance/warranty-claims",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = wc.Id, DocumentNumber = wc.ClaimNumber, Status = wc.Status.ToString(), Date = wc.ComplaintDate, Route = "/maintenance/warranty-claims/" + wc.Id }
                    }
                });
            }
        }

        if (refGroup.Items.Count > 0) result.Groups.Add(refGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetIssueConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var issueRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Support.Entities.Issue, Guid>>();
        var issue = await issueRepo.FindAsync(id);
        if (issue == null) return result;

        var refGroup = new ConnectionGroupDto { Label = "Reference", Items = new() };
        if (issue.CustomerId.HasValue)
        {
            var custRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>();
            var cust = await custRepo.FindAsync(issue.CustomerId.Value);
            if (cust != null)
            {
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Customer",
                    Count = 1,
                    Route = "/customers",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = cust.Id, DocumentNumber = cust.Name, Status = cust.IsActive ? "Active" : "Inactive", Date = cust.CreationTime, Route = "/customers/" + cust.Id }
                    }
                });
            }

            var wcRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<WarrantyClaim, Guid>>();
            var wcs = (await wcRepo.GetQueryableAsync())
                .Where(w => w.CustomerId == issue.CustomerId.Value)
                .OrderByDescending(w => w.ComplaintDate)
                .Take(10)
                .Select(w => new ConnectionDocumentDto
                {
                    Id = w.Id,
                    DocumentNumber = w.ClaimNumber,
                    Status = w.Status.ToString(),
                    Date = w.ComplaintDate,
                    Route = "/maintenance/warranty-claims/" + w.Id
                }).ToList();
            if (wcs.Count > 0)
                refGroup.Items.Add(new ConnectionItemDto { DocumentType = "Warranty Claim", Count = wcs.Count, Route = "/maintenance/warranty-claims", Documents = wcs });
        }

        if (refGroup.Items.Count > 0) result.Groups.Add(refGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetShipmentConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var shipRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Shipment, Guid>>();
        var ship = (await shipRepo.WithDetailsAsync(s => s.DeliveryNotes)).FirstOrDefault(s => s.Id == id)
            ?? await shipRepo.FindAsync(id);
        if (ship == null) return result;

        var refGroup = new ConnectionGroupDto { Label = "Deliveries", Items = new() };

        var dnIds = ship.DeliveryNotes.Select(d => d.DeliveryNoteId).Distinct().ToList();
        if (dnIds.Count > 0)
        {
            var dnRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<DeliveryNote, Guid>>();
            var dns = (await dnRepo.GetQueryableAsync())
                .Where(d => dnIds.Contains(d.Id))
                .Select(d => new ConnectionDocumentDto
                {
                    Id = d.Id,
                    DocumentNumber = d.DeliveryNumber,
                    Status = d.Status.ToString(),
                    Date = d.PostingDate,
                    Route = "/sales/deliveries/" + d.Id
                }).ToList();
            if (dns.Count > 0)
                refGroup.Items.Add(new ConnectionItemDto { DocumentType = "Delivery Note", Count = dns.Count, Route = "/sales/deliveries", Documents = dns });
        }

        if (ship.DeliveryToId.HasValue && string.Equals(ship.DeliveryToType, "Customer", StringComparison.OrdinalIgnoreCase))
        {
            var custRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>();
            var cust = await custRepo.FindAsync(ship.DeliveryToId.Value);
            if (cust != null)
            {
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Customer",
                    Count = 1,
                    Route = "/customers",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = cust.Id, DocumentNumber = cust.Name, Status = cust.IsActive ? "Active" : "Inactive", Date = cust.CreationTime, Route = "/customers/" + cust.Id }
                    }
                });
            }
        }

        if (refGroup.Items.Count > 0) result.Groups.Add(refGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetBatchConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var batchRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Batch, Guid>>();
        var batch = await batchRepo.FindAsync(id);
        if (batch == null) return result;

        var refGroup = new ConnectionGroupDto { Label = "Reference", Items = new() };

        var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Item, Guid>>();
        var item = await itemRepo.FindAsync(batch.ItemId);
        if (item != null)
        {
            refGroup.Items.Add(new ConnectionItemDto
            {
                DocumentType = "Item",
                Count = 1,
                Route = "/inventory/items",
                Documents = new List<ConnectionDocumentDto>
                {
                    new() { Id = item.Id, DocumentNumber = item.ItemCode, Status = item.IsActive ? "Active" : "Inactive", Date = item.CreationTime, Route = "/inventory/items/" + item.Id }
                }
            });
        }

        if (refGroup.Items.Count > 0) result.Groups.Add(refGroup);

        var sleRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockLedgerEntry, Guid>>();
        var batchSles = (await sleRepo.GetQueryableAsync())
            .Where(s => s.BatchId == id && !s.IsCancelled)
            .Select(s => new { s.VoucherType, s.VoucherId })
            .Distinct()
            .ToList();

        var stockGroup = new ConnectionGroupDto { Label = "Stock Transactions", Items = new() };

        var prIds = batchSles.Where(s => s.VoucherType == "PurchaseReceipt").Select(s => s.VoucherId).Distinct().ToList();
        if (prIds.Count > 0)
        {
            var prRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseReceipt, Guid>>();
            var prs = (await prRepo.GetQueryableAsync())
                .Where(p => prIds.Contains(p.Id))
                .Select(p => new ConnectionDocumentDto
                {
                    Id = p.Id,
                    DocumentNumber = p.ReceiptNumber,
                    Status = p.Status.ToString(),
                    Date = p.PostingDate,
                    Route = "/purchasing/receipts/" + p.Id
                }).ToList();
            if (prs.Count > 0)
                stockGroup.Items.Add(new ConnectionItemDto { DocumentType = "Purchase Receipt", Count = prs.Count, Route = "/purchasing/receipts", Documents = prs });
        }

        var dnIds = batchSles.Where(s => s.VoucherType == "DeliveryNote").Select(s => s.VoucherId).Distinct().ToList();
        if (dnIds.Count > 0)
        {
            var dnRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<DeliveryNote, Guid>>();
            var dns = (await dnRepo.GetQueryableAsync())
                .Where(d => dnIds.Contains(d.Id))
                .Select(d => new ConnectionDocumentDto
                {
                    Id = d.Id,
                    DocumentNumber = d.DeliveryNumber,
                    Status = d.Status.ToString(),
                    Date = d.PostingDate,
                    Route = "/sales/deliveries/" + d.Id
                }).ToList();
            if (dns.Count > 0)
                stockGroup.Items.Add(new ConnectionItemDto { DocumentType = "Delivery Note", Count = dns.Count, Route = "/sales/deliveries", Documents = dns });
        }

        var seIds = batchSles.Where(s => s.VoucherType == "StockEntry").Select(s => s.VoucherId).Distinct().ToList();
        if (seIds.Count > 0)
        {
            var seRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockEntry, Guid>>();
            var ses = (await seRepo.GetQueryableAsync())
                .Where(s => seIds.Contains(s.Id))
                .Select(s => new ConnectionDocumentDto
                {
                    Id = s.Id,
                    DocumentNumber = s.EntryNumber ?? s.Id.ToString(),
                    Status = s.Status.ToString(),
                    Date = s.PostingDate,
                    Route = "/inventory/stock-entries/" + s.Id
                }).ToList();
            if (ses.Count > 0)
                stockGroup.Items.Add(new ConnectionItemDto { DocumentType = "Stock Entry", Count = ses.Count, Route = "/inventory/stock-entries", Documents = ses });
        }

        if (stockGroup.Items.Count > 0) result.Groups.Add(stockGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetItemConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();

        var mfgGroup = new ConnectionGroupDto { Label = "Manufacturing", Items = new() };

        var bomRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<BillOfMaterials, Guid>>();
        var boms = (await bomRepo.GetQueryableAsync())
            .Where(b => b.ItemId == id)
            .OrderByDescending(b => b.CreationTime)
            .Take(20)
            .Select(b => new ConnectionDocumentDto
            {
                Id = b.Id,
                DocumentNumber = b.BomNumber,
                Status = b.IsActive ? "Active" : "Inactive",
                Date = b.CreationTime,
                Route = "/manufacturing/bom/" + b.Id
            }).ToList();
        if (boms.Count > 0)
            mfgGroup.Items.Add(new ConnectionItemDto { DocumentType = "BOM", Count = boms.Count, Route = "/manufacturing/bom", Documents = boms });

        var woRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<WorkOrder, Guid>>();
        var wos = (await woRepo.GetQueryableAsync())
            .Where(w => w.ItemId == id)
            .OrderByDescending(w => w.PlannedStartDate)
            .Take(20)
            .Select(w => new ConnectionDocumentDto
            {
                Id = w.Id,
                DocumentNumber = w.WorkOrderNumber,
                Status = w.Status.ToString(),
                Date = w.PlannedStartDate,
                Route = "/manufacturing/work-orders/" + w.Id
            }).ToList();
        if (wos.Count > 0)
            mfgGroup.Items.Add(new ConnectionItemDto { DocumentType = "Work Order", Count = wos.Count, Route = "/manufacturing/work-orders", Documents = wos });

        if (mfgGroup.Items.Count > 0) result.Groups.Add(mfgGroup);

        var stockGroup = new ConnectionGroupDto { Label = "Inventory & Quality", Items = new() };

        var batchRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Batch, Guid>>();
        var batches = (await batchRepo.GetQueryableAsync())
            .Where(b => b.ItemId == id)
            .OrderByDescending(b => b.CreationTime)
            .Take(20)
            .Select(b => new ConnectionDocumentDto
            {
                Id = b.Id,
                DocumentNumber = b.BatchNo,
                Status = b.IsDisabled ? "Disabled" : "Active",
                Date = b.CreationTime,
                Route = "/inventory/batches/" + b.Id
            }).ToList();
        if (batches.Count > 0)
            stockGroup.Items.Add(new ConnectionItemDto { DocumentType = "Batch", Count = batches.Count, Route = "/inventory/batches", Documents = batches });

        var snRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SerialNo, Guid>>();
        var serials = (await snRepo.GetQueryableAsync())
            .Where(s => s.ItemId == id)
            .OrderByDescending(s => s.CreationTime)
            .Take(20)
            .Select(s => new ConnectionDocumentDto
            {
                Id = s.Id,
                DocumentNumber = s.SerialNumber,
                Status = s.Status.ToString(),
                Date = s.CreationTime,
                Route = "/inventory/serial-numbers/" + s.Id
            }).ToList();
        if (serials.Count > 0)
            stockGroup.Items.Add(new ConnectionItemDto { DocumentType = "Serial No", Count = serials.Count, Route = "/inventory/serial-numbers", Documents = serials });

        var qiRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<QualityInspection, Guid>>();
        var qis = (await qiRepo.GetQueryableAsync())
            .Where(q => q.ItemId == id)
            .OrderByDescending(q => q.InspectionDate)
            .Take(20)
            .Select(q => new ConnectionDocumentDto
            {
                Id = q.Id,
                DocumentNumber = q.InspectionNumber ?? q.Id.ToString(),
                Status = q.Status.ToString(),
                Date = q.InspectionDate,
                Route = "/inventory/quality-inspections/" + q.Id
            }).ToList();
        if (qis.Count > 0)
            stockGroup.Items.Add(new ConnectionItemDto { DocumentType = "Quality Inspection", Count = qis.Count, Route = "/inventory/quality-inspections", Documents = qis });

        var sreRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockReservationEntry, Guid>>();
        var sres = (await sreRepo.GetQueryableAsync())
            .Where(s => s.ItemId == id)
            .OrderByDescending(s => s.CreationTime)
            .Take(20)
            .Select(s => new ConnectionDocumentDto
            {
                Id = s.Id,
                DocumentNumber = s.VoucherType + " (" + s.ReservedQty + ")",
                Status = s.Status.ToString(),
                Date = s.CreationTime,
                Route = "/inventory/stock-reservations/" + s.Id
            }).ToList();
        if (sres.Count > 0)
            stockGroup.Items.Add(new ConnectionItemDto { DocumentType = "Stock Reservation", Count = sres.Count, Route = "/inventory/stock-reservations", Documents = sres });

        if (stockGroup.Items.Count > 0) result.Groups.Add(stockGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetSerialNoConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var snRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SerialNo, Guid>>();
        var sn = await snRepo.FindAsync(id);
        if (sn == null) return result;

        var refGroup = new ConnectionGroupDto { Label = "Reference", Items = new() };

        var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Item, Guid>>();
        var item = await itemRepo.FindAsync(sn.ItemId);
        if (item != null)
        {
            refGroup.Items.Add(new ConnectionItemDto
            {
                DocumentType = "Item",
                Count = 1,
                Route = "/inventory/items",
                Documents = new List<ConnectionDocumentDto>
                {
                    new() { Id = item.Id, DocumentNumber = item.ItemCode, Status = item.IsActive ? "Active" : "Inactive", Date = item.CreationTime, Route = "/inventory/items/" + item.Id }
                }
            });
        }

        if (sn.WarehouseId.HasValue)
        {
            var whRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Warehouse, Guid>>();
            var wh = await whRepo.FindAsync(sn.WarehouseId.Value);
            if (wh != null)
            {
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Warehouse",
                    Count = 1,
                    Route = "/inventory/warehouses",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = wh.Id, DocumentNumber = wh.Name, Status = wh.IsActive ? "Active" : "Inactive", Date = wh.CreationTime, Route = "/inventory/warehouses" }
                    }
                });
            }
        }

        if (sn.CustomerId.HasValue)
        {
            var custRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>();
            var cust = await custRepo.FindAsync(sn.CustomerId.Value);
            if (cust != null)
            {
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Customer",
                    Count = 1,
                    Route = "/customers",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = cust.Id, DocumentNumber = cust.Name, Status = cust.IsActive ? "Active" : "Inactive", Date = cust.CreationTime, Route = "/customers/" + cust.Id }
                    }
                });
            }
        }

        if (sn.SupplierId.HasValue)
        {
            var supRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Supplier, Guid>>();
            var sup = await supRepo.FindAsync(sn.SupplierId.Value);
            if (sup != null)
            {
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Supplier",
                    Count = 1,
                    Route = "/suppliers",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = sup.Id, DocumentNumber = sup.Name, Status = sup.IsActive ? "Active" : "Inactive", Date = sup.CreationTime, Route = "/suppliers/" + sup.Id }
                    }
                });
            }
        }

        if (refGroup.Items.Count > 0) result.Groups.Add(refGroup);

        var maintGroup = new ConnectionGroupDto { Label = "Maintenance", Items = new() };

        var wcRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<WarrantyClaim, Guid>>();
        var wcs = (await wcRepo.GetQueryableAsync())
            .Where(w => w.SerialNoId == id)
            .Select(w => new ConnectionDocumentDto
            {
                Id = w.Id,
                DocumentNumber = w.ClaimNumber,
                Status = w.Status.ToString(),
                Date = w.ComplaintDate,
                Route = "/maintenance/warranty-claims/" + w.Id
            }).ToList();
        if (wcs.Count > 0)
            maintGroup.Items.Add(new ConnectionItemDto { DocumentType = "Warranty Claim", Count = wcs.Count, Route = "/maintenance/warranty-claims", Documents = wcs });

        var msRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MaintenanceSchedule, Guid>>();
        var schedules = (await msRepo.GetQueryableAsync())
            .Where(m => m.SerialNoId == id)
            .Select(m => new ConnectionDocumentDto
            {
                Id = m.Id,
                DocumentNumber = m.StartDate.ToString("yyyy-MM-dd") + " - " + m.EndDate.ToString("yyyy-MM-dd"),
                Status = m.Status.ToString(),
                Date = m.StartDate,
                Route = "/maintenance/schedules/" + m.Id
            }).ToList();
        if (schedules.Count > 0)
            maintGroup.Items.Add(new ConnectionItemDto { DocumentType = "Maintenance Schedule", Count = schedules.Count, Route = "/maintenance/schedules", Documents = schedules });

        if (maintGroup.Items.Count > 0) result.Groups.Add(maintGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetBankGuaranteeConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var bgRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<BankGuarantee, Guid>>();
        var bg = await bgRepo.FindAsync(id);
        if (bg == null) return result;

        var refGroup = new ConnectionGroupDto { Label = "Reference", Items = new() };

        if (bg.CustomerId.HasValue)
        {
            var custRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>();
            var cust = await custRepo.FindAsync(bg.CustomerId.Value);
            if (cust != null)
            {
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Customer",
                    Count = 1,
                    Route = "/customers",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = cust.Id, DocumentNumber = cust.Name, Status = cust.IsActive ? "Active" : "Inactive", Date = cust.CreationTime, Route = "/customers/" + cust.Id }
                    }
                });
            }
        }

        if (bg.SupplierId.HasValue)
        {
            var supRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Supplier, Guid>>();
            var sup = await supRepo.FindAsync(bg.SupplierId.Value);
            if (sup != null)
            {
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Supplier",
                    Count = 1,
                    Route = "/suppliers",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = sup.Id, DocumentNumber = sup.Name, Status = sup.IsActive ? "Active" : "Inactive", Date = sup.CreationTime, Route = "/suppliers/" + sup.Id }
                    }
                });
            }
        }

        if (bg.BankAccountId.HasValue)
        {
            var baRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<BankAccount, Guid>>();
            var ba = await baRepo.FindAsync(bg.BankAccountId.Value);
            if (ba != null)
            {
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Bank Account",
                    Count = 1,
                    Route = "/accounting/bank-accounts",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = ba.Id, DocumentNumber = ba.AccountName, Status = ba.IsDisabled ? "Disabled" : "Active", Date = ba.CreationTime, Route = "/accounting/bank-accounts/" + ba.Id }
                    }
                });
            }
        }

        if (bg.ProjectId.HasValue)
        {
            var projRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Project, Guid>>();
            var proj = await projRepo.FindAsync(bg.ProjectId.Value);
            if (proj != null)
            {
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Project",
                    Count = 1,
                    Route = "/projects",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = proj.Id, DocumentNumber = proj.ProjectName, Status = proj.Status.ToString(), Date = proj.ExpectedStartDate ?? proj.CreationTime, Route = "/projects/" + proj.Id }
                    }
                });
            }
        }

        if (refGroup.Items.Count > 0) result.Groups.Add(refGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetBudgetConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var budgetRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Budget, Guid>>();
        var budget = await budgetRepo.FindAsync(id);
        if (budget == null) return result;

        if (string.Equals(budget.BudgetAgainst, "Project", StringComparison.OrdinalIgnoreCase))
        {
            var projRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Project, Guid>>();
            var proj = await projRepo.FindAsync(budget.BudgetAgainstId);
            if (proj != null)
            {
                result.Groups.Add(new ConnectionGroupDto
                {
                    Label = "Dimension",
                    Items = new List<ConnectionItemDto>
                    {
                        new()
                        {
                            DocumentType = "Project",
                            Count = 1,
                            Route = "/projects",
                            Documents = new List<ConnectionDocumentDto>
                            {
                                new() { Id = proj.Id, DocumentNumber = proj.ProjectName, Status = proj.Status.ToString(), Date = proj.ExpectedStartDate ?? proj.CreationTime, Route = "/projects/" + proj.Id }
                            }
                        }
                    }
                });
            }
        }
        return result;
    }

    private async Task<DocumentConnectionsDto> GetCashierClosingConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var ccRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<CashierClosing, Guid>>();
        var cc = await ccRepo.FindAsync(id);
        if (cc == null) return result;

        var dayStart = cc.Date.Date;
        var dayEnd = dayStart.AddDays(1);
        var closeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PosClosingEntry, Guid>>();
        var closings = (await closeRepo.GetQueryableAsync())
            .Where(c => c.UserId == cc.UserId && c.PostingDate >= dayStart && c.PostingDate < dayEnd)
            .Select(c => new ConnectionDocumentDto
            {
                Id = c.Id,
                DocumentNumber = c.PostingDate.ToString("yyyy-MM-dd"),
                Status = c.Status.ToString(),
                Amount = c.GrandTotal,
                Date = c.PostingDate,
                Route = "/sales/pos-closing/" + c.Id
            }).ToList();
        if (closings.Count > 0)
        {
            result.Groups.Add(new ConnectionGroupDto
            {
                Label = "POS Shifts",
                Items = new List<ConnectionItemDto>
                {
                    new() { DocumentType = "POS Closing Entry", Count = closings.Count, Route = "/sales/pos-closing", Documents = closings }
                }
            });
        }
        return result;
    }

    private async Task<DocumentConnectionsDto> GetSubcontractingInwardOrderConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var scioRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SubcontractingInwardOrder, Guid>>();
        var scio = await scioRepo.FindAsync(id);
        if (scio == null) return result;

        var refGroup = new ConnectionGroupDto { Label = "Reference", Items = new() };

        var supRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Supplier, Guid>>();
        var sup = await supRepo.FindAsync(scio.SupplierId);
        if (sup != null)
        {
            refGroup.Items.Add(new ConnectionItemDto
            {
                DocumentType = "Supplier",
                Count = 1,
                Route = "/suppliers",
                Documents = new List<ConnectionDocumentDto>
                {
                    new() { Id = sup.Id, DocumentNumber = sup.Name, Status = sup.IsActive ? "Active" : "Inactive", Date = sup.CreationTime, Route = "/suppliers/" + sup.Id }
                }
            });
        }

        if (scio.SalesOrderId.HasValue)
        {
            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrder, Guid>>();
            var so = await soRepo.FindAsync(scio.SalesOrderId.Value);
            if (so != null)
            {
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Sales Order",
                    Count = 1,
                    Route = "/sales/orders",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = so.Id, DocumentNumber = so.OrderNumber, Status = so.Status.ToString(), Amount = ToBaseAmount(so.GrandTotal, so.ExchangeRate), Date = so.OrderDate, Route = "/sales/orders/" + so.Id }
                    }
                });
            }
        }

        if (scio.SubcontractingOrderId.HasValue)
        {
            var scoRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SubcontractingOrder, Guid>>();
            var sco = await scoRepo.FindAsync(scio.SubcontractingOrderId.Value);
            if (sco != null)
            {
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Subcontracting Order",
                    Count = 1,
                    Route = "/purchasing/subcontracting",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = sco.Id, DocumentNumber = sco.OrderNumber, Status = sco.Status.ToString(), Date = sco.OrderDate, Route = "/purchasing/subcontracting/" + sco.Id }
                    }
                });
            }
        }

        if (refGroup.Items.Count > 0) result.Groups.Add(refGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetWorkstationConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var mfgGroup = new ConnectionGroupDto { Label = "Manufacturing", Items = new() };

        var jcRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JobCard, Guid>>();
        var jcs = (await jcRepo.GetQueryableAsync())
            .Where(j => j.WorkstationId == id)
            .OrderByDescending(j => j.CreationTime)
            .Take(20)
            .Select(j => new ConnectionDocumentDto
            {
                Id = j.Id,
                DocumentNumber = "JC #" + j.SequenceId,
                Status = j.Status.ToString(),
                Date = j.CreationTime,
                Route = "/manufacturing/job-cards/" + j.Id
            }).ToList();
        if (jcs.Count > 0)
            mfgGroup.Items.Add(new ConnectionItemDto { DocumentType = "Job Card", Count = jcs.Count, Route = "/manufacturing/job-cards", Documents = jcs });

        var bomRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<BillOfMaterials, Guid>>();
        var boms = (await bomRepo.GetQueryableAsync())
            .Where(b => b.Operations.Any(o => o.WorkstationId == id))
            .OrderByDescending(b => b.CreationTime)
            .Take(20)
            .Select(b => new ConnectionDocumentDto
            {
                Id = b.Id,
                DocumentNumber = b.BomNumber,
                Status = b.IsActive ? "Active" : "Inactive",
                Date = b.CreationTime,
                Route = "/manufacturing/bom/" + b.Id
            }).ToList();
        if (boms.Count > 0)
            mfgGroup.Items.Add(new ConnectionItemDto { DocumentType = "BOM", Count = boms.Count, Route = "/manufacturing/bom", Documents = boms });

        if (mfgGroup.Items.Count > 0) result.Groups.Add(mfgGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetProspectConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var pRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<CRM.Entities.Prospect, Guid>>();
        var prospect = (await pRepo.WithDetailsAsync(p => p.Leads, p => p.Opportunities)).FirstOrDefault(p => p.Id == id)
            ?? await pRepo.FindAsync(id);
        if (prospect == null) return result;

        var crmGroup = new ConnectionGroupDto { Label = "CRM", Items = new() };

        var leadIds = prospect.Leads.Select(l => l.LeadId).Distinct().ToList();
        if (leadIds.Count > 0)
        {
            var leadRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<CRM.Entities.Lead, Guid>>();
            var leads = (await leadRepo.GetQueryableAsync())
                .Where(l => leadIds.Contains(l.Id))
                .Select(l => new ConnectionDocumentDto
                {
                    Id = l.Id,
                    DocumentNumber = l.LeadNumber,
                    Status = l.Status.ToString(),
                    Date = l.CreationTime,
                    Route = "/crm/leads/" + l.Id
                }).ToList();
            if (leads.Count > 0)
                crmGroup.Items.Add(new ConnectionItemDto { DocumentType = "Lead", Count = leads.Count, Route = "/crm/leads", Documents = leads });
        }

        var oppIds = prospect.Opportunities.Select(o => o.OpportunityId).Distinct().ToList();
        if (oppIds.Count > 0)
        {
            var oppRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<CRM.Entities.Opportunity, Guid>>();
            var opps = (await oppRepo.GetQueryableAsync())
                .Where(o => oppIds.Contains(o.Id))
                .Select(o => new ConnectionDocumentDto
                {
                    Id = o.Id,
                    DocumentNumber = o.OpportunityNumber,
                    Status = o.Status.ToString(),
                    Date = o.CreationTime,
                    Route = "/crm/opportunities/" + o.Id
                }).ToList();
            if (opps.Count > 0)
                crmGroup.Items.Add(new ConnectionItemDto { DocumentType = "Opportunity", Count = opps.Count, Route = "/crm/opportunities", Documents = opps });
        }

        if (crmGroup.Items.Count > 0) result.Groups.Add(crmGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetLeaveApplicationConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var leaveRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<LeaveApplication, Guid>>();
        var leave = await leaveRepo.FindAsync(id);
        if (leave == null) return result;

        var empRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Employee, Guid>>();
        var emp = await empRepo.FindAsync(leave.EmployeeId);
        if (emp != null)
        {
            result.Groups.Add(new ConnectionGroupDto
            {
                Label = "Employee",
                Items = new List<ConnectionItemDto>
                {
                    new()
                    {
                        DocumentType = "Employee",
                        Count = 1,
                        Route = "/hr/employees",
                        Documents = new List<ConnectionDocumentDto>
                        {
                            new() { Id = emp.Id, DocumentNumber = emp.FullName, Status = emp.Status.ToString(), Date = emp.DateOfJoining, Route = "/hr/employees/" + emp.Id }
                        }
                    }
                }
            });
        }
        return result;
    }

    private async Task<DocumentConnectionsDto> GetCostCenterAllocationConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var allocRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<CostCenterAllocation, Guid>>();
        var alloc = (await allocRepo.WithDetailsAsync(a => a.Entries)).FirstOrDefault(a => a.Id == id)
            ?? await allocRepo.FindAsync(id);
        if (alloc == null) return result;

        var ccRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<CostCenter, Guid>>();
        var ccIds = alloc.Entries.Select(e => e.ChildCostCenterId).Append(alloc.MainCostCenterId).Distinct().ToList();
        var ccMap = (await ccRepo.GetQueryableAsync())
            .Where(c => ccIds.Contains(c.Id))
            .ToDictionary(c => c.Id);

        var accGroup = new ConnectionGroupDto { Label = "Accounting", Items = new() };

        if (ccMap.TryGetValue(alloc.MainCostCenterId, out var mainCc))
        {
            accGroup.Items.Add(new ConnectionItemDto
            {
                DocumentType = "Main Cost Center",
                Count = 1,
                Route = "/accounting/cost-centers",
                Documents = new List<ConnectionDocumentDto>
                {
                    new()
                    {
                        Id = mainCc.Id,
                        DocumentNumber = mainCc.Name,
                        Status = mainCc.IsActive ? "Active" : "Inactive",
                        Date = mainCc.CreationTime,
                        Route = "/accounting/cost-centers"
                    }
                }
            });
        }

        var childDocs = alloc.Entries
            .Where(e => ccMap.ContainsKey(e.ChildCostCenterId))
            .Select(e =>
            {
                var child = ccMap[e.ChildCostCenterId];
                return new ConnectionDocumentDto
                {
                    Id = child.Id,
                    DocumentNumber = $"{child.Name} ({e.Percentage:0.##}%)",
                    Status = child.IsActive ? "Active" : "Inactive",
                    Date = child.CreationTime,
                    Route = "/accounting/cost-centers"
                };
            }).ToList();
        if (childDocs.Count > 0)
        {
            accGroup.Items.Add(new ConnectionItemDto
            {
                DocumentType = "Child Cost Center",
                Count = childDocs.Count,
                Route = "/accounting/cost-centers",
                Documents = childDocs
            });
        }

        if (accGroup.Items.Count > 0) result.Groups.Add(accGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetStockClosingEntryConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var closingRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockClosingEntry, Guid>>();
        var entry = await closingRepo.FindAsync(id);
        if (entry == null) return result;

        var stockGroup = new ConnectionGroupDto { Label = "Stock", Items = new() };

        if (entry.PreviousClosingEntryId.HasValue)
        {
            var prev = await closingRepo.FindAsync(entry.PreviousClosingEntryId.Value);
            if (prev != null)
            {
                stockGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Previous Stock Closing",
                    Count = 1,
                    Route = "/inventory/stock-closing",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new()
                        {
                            Id = prev.Id,
                            DocumentNumber = $"SC-{prev.ToDate:yyyyMMdd}",
                            Status = prev.Status.ToString(),
                            Amount = prev.TotalStockValue,
                            Date = prev.ToDate,
                            Route = "/inventory/stock-closing/" + prev.Id
                        }
                    }
                });
            }
        }

        var nextEntries = (await closingRepo.GetQueryableAsync())
            .Where(c => c.PreviousClosingEntryId == id)
            .OrderBy(c => c.ToDate)
            .Take(20)
            .Select(c => new ConnectionDocumentDto
            {
                Id = c.Id,
                DocumentNumber = $"SC-{c.ToDate:yyyyMMdd}",
                Status = c.Status.ToString(),
                Amount = c.TotalStockValue,
                Date = c.ToDate,
                Route = "/inventory/stock-closing/" + c.Id
            }).ToList();
        if (nextEntries.Count > 0)
        {
            stockGroup.Items.Add(new ConnectionItemDto
            {
                DocumentType = "Subsequent Stock Closing",
                Count = nextEntries.Count,
                Route = "/inventory/stock-closing",
                Documents = nextEntries
            });
        }

        if (stockGroup.Items.Count > 0) result.Groups.Add(stockGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetHolidayListConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var refGroup = new ConnectionGroupDto { Label = "References", Items = new() };

        var shiftRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ShiftType, Guid>>();
        var shifts = (await shiftRepo.GetQueryableAsync())
            .Where(s => s.HolidayListId == id)
            .OrderBy(s => s.Name)
            .Take(20)
            .Select(s => new ConnectionDocumentDto
            {
                Id = s.Id,
                DocumentNumber = s.Name,
                Status = "Active",
                Date = s.CreationTime,
                Route = "/hr/shift-types"
            }).ToList();
        if (shifts.Count > 0)
            refGroup.Items.Add(new ConnectionItemDto { DocumentType = "Shift Type", Count = shifts.Count, Route = "/hr/shift-types", Documents = shifts });

        var wsRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Workstation, Guid>>();
        var workstations = (await wsRepo.GetQueryableAsync())
            .Where(w => w.HolidayListId == id)
            .OrderBy(w => w.Name)
            .Take(20)
            .Select(w => new ConnectionDocumentDto
            {
                Id = w.Id,
                DocumentNumber = w.Name,
                Status = w.IsActive ? "Active" : "Inactive",
                Date = w.CreationTime,
                Route = "/manufacturing/workstations/" + w.Id
            }).ToList();
        if (workstations.Count > 0)
            refGroup.Items.Add(new ConnectionItemDto { DocumentType = "Workstation", Count = workstations.Count, Route = "/manufacturing/workstations", Documents = workstations });

        var slaRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Support.Entities.ServiceLevelAgreement, Guid>>();
        var slas = (await slaRepo.GetQueryableAsync())
            .Where(s => s.HolidayListId == id)
            .OrderBy(s => s.Name)
            .Take(20)
            .Select(s => new ConnectionDocumentDto
            {
                Id = s.Id,
                DocumentNumber = s.Name,
                Status = s.IsActive ? "Active" : "Inactive",
                Date = s.CreationTime,
                Route = "/support/service-level-agreements/" + s.Id
            }).ToList();
        if (slas.Count > 0)
            refGroup.Items.Add(new ConnectionItemDto { DocumentType = "Service Level Agreement", Count = slas.Count, Route = "/support/service-level-agreements", Documents = slas });

        if (refGroup.Items.Count > 0) result.Groups.Add(refGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetAppointmentConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var aptRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<CRM.Entities.Appointment, Guid>>();
        var apt = await aptRepo.FindAsync(id);
        if (apt == null || !apt.PartyId.HasValue || string.IsNullOrWhiteSpace(apt.PartyType)) return result;

        var crmGroup = new ConnectionGroupDto { Label = "CRM", Items = new() };
        var partyType = apt.PartyType.Trim();

        if (string.Equals(partyType, "Lead", StringComparison.OrdinalIgnoreCase))
        {
            var leadRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<CRM.Entities.Lead, Guid>>();
            var lead = await leadRepo.FindAsync(apt.PartyId.Value);
            if (lead != null)
            {
                crmGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Lead",
                    Count = 1,
                    Route = "/crm/leads",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = lead.Id, DocumentNumber = lead.LeadNumber, Status = lead.Status.ToString(), Date = lead.CreationTime, Route = "/crm/leads/" + lead.Id }
                    }
                });
            }
        }
        else if (string.Equals(partyType, "Customer", StringComparison.OrdinalIgnoreCase))
        {
            var custRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>();
            var cust = await custRepo.FindAsync(apt.PartyId.Value);
            if (cust != null)
            {
                crmGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Customer",
                    Count = 1,
                    Route = "/sales/customers",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = cust.Id, DocumentNumber = cust.Name, Status = cust.IsActive ? "Active" : "Disabled", Date = cust.CreationTime, Route = "/sales/customers/" + cust.Id }
                    }
                });
            }
        }
        else if (string.Equals(partyType, "Opportunity", StringComparison.OrdinalIgnoreCase))
        {
            var oppRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<CRM.Entities.Opportunity, Guid>>();
            var opp = await oppRepo.FindAsync(apt.PartyId.Value);
            if (opp != null)
            {
                crmGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Opportunity",
                    Count = 1,
                    Route = "/crm/opportunities",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = opp.Id, DocumentNumber = opp.OpportunityNumber, Status = opp.Status.ToString(), Date = opp.CreationTime, Route = "/crm/opportunities/" + opp.Id }
                    }
                });
            }
        }

        if (crmGroup.Items.Count > 0) result.Groups.Add(crmGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetLoyaltyProgramConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var salesGroup = new ConnectionGroupDto { Label = "Sales", Items = new() };

        var custRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>();
        var customers = (await custRepo.GetQueryableAsync())
            .Where(c => c.LoyaltyProgramId == id)
            .OrderBy(c => c.Name)
            .Take(20)
            .Select(c => new ConnectionDocumentDto
            {
                Id = c.Id,
                DocumentNumber = c.Name,
                Status = c.IsActive ? "Active" : "Disabled",
                Date = c.CreationTime,
                Route = "/sales/customers/" + c.Id
            }).ToList();
        if (customers.Count > 0)
            salesGroup.Items.Add(new ConnectionItemDto { DocumentType = "Customer", Count = customers.Count, Route = "/sales/customers", Documents = customers });

        var siRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesInvoice, Guid>>();
        var invoices = (await siRepo.GetQueryableAsync())
            .Where(s => s.LoyaltyProgramId == id)
            .OrderByDescending(s => s.IssueDate)
            .Take(20)
            .ToList()
            .Select(s => new ConnectionDocumentDto
            {
                Id = s.Id,
                DocumentNumber = s.InvoiceNumber,
                Status = s.Status.ToString(),
                Amount = ToBaseAmount(s.GrandTotal, s.ExchangeRate),
                Date = s.IssueDate,
                Route = "/sales/invoices/" + s.Id
            }).ToList();
        if (invoices.Count > 0)
            salesGroup.Items.Add(new ConnectionItemDto { DocumentType = "Sales Invoice", Count = invoices.Count, Route = "/sales/invoices", Documents = invoices });

        if (salesGroup.Items.Count > 0) result.Groups.Add(salesGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetPricingRuleConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var prRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PricingRule, Guid>>();
        var rule = await prRepo.FindAsync(id);
        if (rule == null) return result;

        var salesGroup = new ConnectionGroupDto { Label = "Sales & Pricing", Items = new() };

        if (rule.PromotionalSchemeId.HasValue)
        {
            var schemeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PromotionalScheme, Guid>>();
            var scheme = await schemeRepo.FindAsync(rule.PromotionalSchemeId.Value);
            if (scheme != null)
            {
                salesGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Promotional Scheme",
                    Count = 1,
                    Route = "/sales/promotional-schemes",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = scheme.Id, DocumentNumber = scheme.Title, Status = scheme.IsDisabled ? "Disabled" : "Active", Date = scheme.CreationTime, Route = "/sales/promotional-schemes/" + scheme.Id }
                    }
                });
            }
        }

        var couponRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<CouponCode, Guid>>();
        var coupons = (await couponRepo.GetQueryableAsync())
            .Where(c => c.PricingRuleId == id)
            .OrderByDescending(c => c.CreationTime)
            .Take(20)
            .Select(c => new ConnectionDocumentDto
            {
                Id = c.Id,
                DocumentNumber = c.Code,
                Status = c.IsEnabled ? "Active" : "Disabled",
                Date = c.CreationTime,
                Route = "/sales/coupon-codes"
            }).ToList();
        if (coupons.Count > 0)
            salesGroup.Items.Add(new ConnectionItemDto { DocumentType = "Coupon Code", Count = coupons.Count, Route = "/sales/coupon-codes", Documents = coupons });

        var linkedItemIds = new List<Guid>();
        if (rule.ApplyOn == Sales.PricingRuleApplyOn.ItemCode && rule.ApplyOnId.HasValue) linkedItemIds.Add(rule.ApplyOnId.Value);
        if (rule.OtherItemId.HasValue) linkedItemIds.Add(rule.OtherItemId.Value);
        if (rule.FreeItemId.HasValue) linkedItemIds.Add(rule.FreeItemId.Value);
        var distinctItemIds = linkedItemIds.Distinct().ToList();
        if (distinctItemIds.Count > 0)
        {
            var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Item, Guid>>();
            var items = (await itemRepo.GetQueryableAsync())
                .Where(i => distinctItemIds.Contains(i.Id))
                .Select(i => new ConnectionDocumentDto
                {
                    Id = i.Id,
                    DocumentNumber = i.ItemCode,
                    Status = i.IsActive ? "Active" : "Disabled",
                    Date = i.CreationTime,
                    Route = "/inventory/items/" + i.Id
                }).ToList();
            if (items.Count > 0)
                salesGroup.Items.Add(new ConnectionItemDto { DocumentType = "Item", Count = items.Count, Route = "/inventory/items", Documents = items });
        }

        if (salesGroup.Items.Count > 0) result.Groups.Add(salesGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetSalesPersonConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var spRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesPerson, Guid>>();
        var sp = await spRepo.FindAsync(id);
        if (sp == null) return result;

        var orgGroup = new ConnectionGroupDto { Label = "Organization", Items = new() };

        if (sp.EmployeeId.HasValue)
        {
            var empRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Employee, Guid>>();
            var emp = await empRepo.FindAsync(sp.EmployeeId.Value);
            if (emp != null)
            {
                orgGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Employee",
                    Count = 1,
                    Route = "/hr/employees",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = emp.Id, DocumentNumber = emp.FullName, Status = emp.Status.ToString(), Date = emp.DateOfJoining, Route = "/hr/employees/" + emp.Id }
                    }
                });
            }
        }

        if (sp.ParentSalesPersonId.HasValue)
        {
            var parent = await spRepo.FindAsync(sp.ParentSalesPersonId.Value);
            if (parent != null)
            {
                orgGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Parent Sales Person",
                    Count = 1,
                    Route = "/sales/sales-persons",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = parent.Id, DocumentNumber = parent.Name, Status = parent.IsEnabled ? "Active" : "Disabled", Date = parent.CreationTime, Route = "/sales/sales-persons/" + parent.Id }
                    }
                });
            }
        }

        var children = (await spRepo.GetQueryableAsync())
            .Where(c => c.ParentSalesPersonId == id)
            .OrderBy(c => c.Name)
            .Take(20)
            .Select(c => new ConnectionDocumentDto
            {
                Id = c.Id,
                DocumentNumber = c.Name,
                Status = c.IsEnabled ? "Active" : "Disabled",
                Date = c.CreationTime,
                Route = "/sales/sales-persons/" + c.Id
            }).ToList();
        if (children.Count > 0)
            orgGroup.Items.Add(new ConnectionItemDto { DocumentType = "Subordinate Sales Person", Count = children.Count, Route = "/sales/sales-persons", Documents = children });

        if (orgGroup.Items.Count > 0) result.Groups.Add(orgGroup);

        var teamRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesTeamEntry, Guid>>();
        var teamEntries = (await teamRepo.GetQueryableAsync())
            .Where(t => t.SalesPersonId == id)
            .ToList();
        if (teamEntries.Count > 0)
        {
            var txGroup = new ConnectionGroupDto { Label = "Transactions", Items = new() };

            var soIds = teamEntries
                .Where(t => string.Equals(t.ParentType, "SalesOrder", StringComparison.OrdinalIgnoreCase))
                .Select(t => t.ParentId).Distinct().ToList();
            if (soIds.Count > 0)
            {
                var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrder, Guid>>();
                var orders = (await soRepo.GetQueryableAsync())
                    .Where(o => soIds.Contains(o.Id))
                    .OrderByDescending(o => o.OrderDate)
                    .Take(20)
                    .ToList()
                    .Select(o => new ConnectionDocumentDto
                    {
                        Id = o.Id,
                        DocumentNumber = o.OrderNumber,
                        Status = o.Status.ToString(),
                        Amount = ToBaseAmount(o.GrandTotal, o.ExchangeRate),
                        Date = o.OrderDate,
                        Route = "/sales/orders/" + o.Id
                    }).ToList();
                if (orders.Count > 0)
                    txGroup.Items.Add(new ConnectionItemDto { DocumentType = "Sales Order", Count = orders.Count, Route = "/sales/orders", Documents = orders });
            }

            var siIds = teamEntries
                .Where(t => string.Equals(t.ParentType, "SalesInvoice", StringComparison.OrdinalIgnoreCase))
                .Select(t => t.ParentId).Distinct().ToList();
            if (siIds.Count > 0)
            {
                var siRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesInvoice, Guid>>();
                var invoices = (await siRepo.GetQueryableAsync())
                    .Where(s => siIds.Contains(s.Id))
                    .OrderByDescending(s => s.IssueDate)
                    .Take(20)
                    .ToList()
                    .Select(s => new ConnectionDocumentDto
                    {
                        Id = s.Id,
                        DocumentNumber = s.InvoiceNumber,
                        Status = s.Status.ToString(),
                        Amount = ToBaseAmount(s.GrandTotal, s.ExchangeRate),
                        Date = s.IssueDate,
                        Route = "/sales/invoices/" + s.Id
                    }).ToList();
                if (invoices.Count > 0)
                    txGroup.Items.Add(new ConnectionItemDto { DocumentType = "Sales Invoice", Count = invoices.Count, Route = "/sales/invoices", Documents = invoices });
            }

            if (txGroup.Items.Count > 0) result.Groups.Add(txGroup);
        }

        return result;
    }

    private async Task<DocumentConnectionsDto> GetShippingRuleConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var srRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ShippingRule, Guid>>();
        var rule = await srRepo.FindAsync(id);
        if (rule == null) return result;

        var refGroup = new ConnectionGroupDto { Label = "Accounting & References", Items = new() };

        var acctRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Account, Guid>>();
        var acct = await acctRepo.FindAsync(rule.AccountId);
        if (acct != null)
        {
            refGroup.Items.Add(new ConnectionItemDto
            {
                DocumentType = "Account",
                Count = 1,
                Route = "/accounting/accounts",
                Documents = new List<ConnectionDocumentDto>
                {
                    new() { Id = acct.Id, DocumentNumber = $"{acct.AccountCode} - {acct.AccountName}", Status = acct.IsActive ? "Active" : "Inactive", Date = acct.CreationTime, Route = "/accounting/accounts" }
                }
            });
        }

        if (rule.CostCenterId.HasValue)
        {
            var ccRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<CostCenter, Guid>>();
            var cc = await ccRepo.FindAsync(rule.CostCenterId.Value);
            if (cc != null)
            {
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Cost Center",
                    Count = 1,
                    Route = "/accounting/cost-centers",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = cc.Id, DocumentNumber = cc.Name, Status = cc.IsActive ? "Active" : "Inactive", Date = cc.CreationTime, Route = "/accounting/cost-centers" }
                    }
                });
            }
        }

        if (rule.ProjectId.HasValue)
        {
            var projRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Project, Guid>>();
            var proj = await projRepo.FindAsync(rule.ProjectId.Value);
            if (proj != null)
            {
                refGroup.Items.Add(new ConnectionItemDto
                {
                    DocumentType = "Project",
                    Count = 1,
                    Route = "/projects",
                    Documents = new List<ConnectionDocumentDto>
                    {
                        new() { Id = proj.Id, DocumentNumber = proj.ProjectName, Status = proj.Status.ToString(), Date = proj.ExpectedStartDate ?? proj.CreationTime, Route = "/projects/" + proj.Id }
                    }
                });
            }
        }

        if (refGroup.Items.Count > 0) result.Groups.Add(refGroup);
        return result;
    }

    private async Task<DocumentConnectionsDto> GetBulkTransactionLogConnectionsAsync(Guid id)
    {
        var result = new DocumentConnectionsDto();
        var logRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Automation.Entities.BulkTransactionLog, Guid>>();
        var log = (await logRepo.WithDetailsAsync(l => l.Details)).FirstOrDefault(l => l.Id == id)
            ?? await logRepo.FindAsync(id);
        if (log == null || log.Details.Count == 0) return result;

        var batchGroup = new ConnectionGroupDto { Label = "Processed Documents", Items = new() };
        foreach (var grp in log.Details.GroupBy(d => d.ToDocType))
        {
            var route = ResolveBulkDocTypeRoute(grp.Key);
            var docs = grp.Take(20).Select(d => new ConnectionDocumentDto
            {
                Id = d.Id,
                DocumentNumber = d.TransactionName,
                Status = d.Status.ToString(),
                Date = d.ExecutedTime ?? log.BatchDate,
                Route = route
            }).ToList();

            batchGroup.Items.Add(new ConnectionItemDto
            {
                DocumentType = grp.Key,
                Count = grp.Count(),
                Route = route,
                Documents = docs
            });
        }

        if (batchGroup.Items.Count > 0) result.Groups.Add(batchGroup);
        return result;
    }

    private static string ResolveBulkDocTypeRoute(string docType) => docType switch
    {
        "SalesInvoice" or "Sales Invoice" => "/sales/invoices",
        "SalesOrder" or "Sales Order" => "/sales/orders",
        "DeliveryNote" or "Delivery Note" => "/sales/delivery-notes",
        "PurchaseInvoice" or "Purchase Invoice" => "/purchasing/invoices",
        "PurchaseOrder" or "Purchase Order" => "/purchasing/orders",
        "PurchaseReceipt" or "Purchase Receipt" => "/purchasing/receipts",
        "PaymentEntry" or "Payment Entry" => "/accounting/payments",
        "JournalEntry" or "Journal Entry" => "/accounting/journal-entries",
        "StockEntry" or "Stock Entry" => "/inventory/stock-entries",
        _ => "/automation/bulk-transactions"
    };
}
