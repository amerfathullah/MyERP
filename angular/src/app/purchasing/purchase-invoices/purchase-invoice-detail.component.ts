import { isAwaitingLhdnValidation, notifyLhdnSubmission } from '../../shared/utils/lhdn-submission.util';
import { Component, inject, OnDestroy, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe, LocalizationService, PermissionService } from '@abp/ng.core';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { MasterDataService } from '../../proxy/core/master-data.service';
import { PaymentEntryService } from '../../proxy/accounting/payment-entry.service';
import { FormsModule } from '@angular/forms';
import { CompanyService } from '../../proxy/core/company.service';
import { DocumentPrintService } from '../../proxy/core/document-print.service';
import { downloadPdfFromResult } from '../../shared/utils/pdf-download.util';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { DocumentWorkflowComponent, WorkflowAction } from '../../shared/components/document-workflow/document-workflow.component';
import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { LhdnStatusBadgeComponent } from '../../shared/components/lhdn-status-badge/lhdn-status-badge.component';
import { LoadingOverlayComponent } from '../../shared/components/loading-overlay/loading-overlay.component';
import { PurchaseInvoiceService } from '../../proxy/purchasing/purchase-invoice.service';
import { PurchaseConversionService } from '../../proxy/purchasing/purchase-conversion.service';
import { EInvoiceService } from '../../proxy/einvoice/einvoice.service';
import type { LhdnValidationStepDto } from '../../proxy/einvoice/models';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { VoucherLedgerComponent } from '../../shared/components/voucher-ledger/voucher-ledger.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';
import { PurchaseInvoicePrintLayoutComponent } from '../../shared/components/purchase-invoice-print-layout/purchase-invoice-print-layout.component';
import { CompanyCurrencyPipe } from '../../shared/pipes/company-currency.pipe';
import type { PurchaseInvoiceDto } from '../../proxy/purchasing/models';
import { extractAbpErrorMessage, extractAbpErrorOrNull } from '../../shared/utils/abp-error.util';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';
import { buildQuickPayment } from '../../shared/utils/quick-payment.util';
import type { CreatePaymentEntryDto } from '../../proxy/accounting/models';
import type { ModeOfPaymentLookupDto } from '../../proxy/core/models';
import { switchMap, type Observable, type Subscription } from 'rxjs';

@Component({
  selector: 'app-purchase-invoice-detail',
  standalone: true,
  imports: [
    CommonModule, PageModule, LocalizationPipe, FormsModule, RouterLink,
    DocumentWorkflowComponent, LhdnStatusBadgeComponent, LoadingOverlayComponent, BreadcrumbComponent, ActivityLogComponent, VoucherLedgerComponent, PurchaseInvoicePrintLayoutComponent, DocumentConnectionsComponent, CompanyCurrencyPipe],
  templateUrl: './purchase-invoice-detail.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./purchase-invoice-detail.component.scss'],
})
export class PurchaseInvoiceDetailComponent implements OnInit, OnDestroy {
  private loadSub?: Subscription;
  private routeSub?: Subscription;
  private route = inject(ActivatedRoute);
  private router = inject(Router);
  private companyService = inject(CompanyService);
  private service = inject(PurchaseInvoiceService);
  private conversionService = inject(PurchaseConversionService);
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);
  private eInvoiceService = inject(EInvoiceService);
  private supplierProxyService = inject(SupplierService);
  private masterDataService = inject(MasterDataService);
  private paymentEntryService = inject(PaymentEntryService);
  private localization = inject(LocalizationService);
  private permissionService = inject(PermissionService);
  private documentPrintService = inject(DocumentPrintService, { optional: true });

  invoice: PurchaseInvoiceDto | null = null;
  itemColumns = ['description', 'quantity', 'unitPrice', 'taxAmount', 'lineTotal'];
  paymentSchedule = signal<any[]>([]);
  linkedPayments = signal<any[]>([]);
  companyData = signal<any>(null);
  supplierHoldType = signal<string | null>(null);

  // 3-Way Matching data
  matchingData = signal<any[]>([]);

  // Tax Withholding (TDS/WHT) data — Malaysia Section 107A compliance
  taxWithholdingEntries = signal<any[]>([]);

  // Quick Payment Dialog state
  showQuickPayment = signal(false);
  quickPaymentAmount = signal(0);
  quickPaymentDate = signal(todayLocalDate());
  quickPaymentReference = signal('');
  quickPaymentMode = signal('');
  isProcessingPayment = signal(false);
  modesOfPayment = signal<ModeOfPaymentLookupDto[]>([]);

  // Invoice-level hold dialog state
  showBlockDialog = signal(false);
  blockHoldComment = signal('');
  blockReleaseDate = signal('');

  // LHDN e-Invoice cancellation & buyer rejection modal state (matches EInvoiceListComponent)
  showCancelLhdnDialog = signal(false);
  cancelLhdnReason = signal('');
  isCancellingLhdn = signal(false);
  showRejectLhdnDialog = signal(false);
  rejectLhdnReason = signal('');
  isRejectingLhdn = signal(false);
  readonly lhdnCancelPresets = ['Wrong supplier details', 'Incorrect invoice amount', 'Duplicate submission', 'Order cancelled'];

  canEdit(): boolean {
    return this.permissionService.getGrantedPolicy('MyERP.PurchaseInvoices.Edit');
  }

  canDelete(): boolean {
    return this.permissionService.getGrantedPolicy('MyERP.PurchaseInvoices.Delete');
  }

  canCreate(): boolean {
    return this.permissionService.getGrantedPolicy('MyERP.PurchaseInvoices.Create');
  }

  get workflowActions(): WorkflowAction[] {
    if (!this.invoice) return [];
    const actions: WorkflowAction[] = [];
    const canCreatePurchaseInvoice = this.permissionService.getGrantedPolicy('MyERP.PurchaseInvoices.Create');
    const canEditPurchaseInvoice = this.permissionService.getGrantedPolicy('MyERP.PurchaseInvoices.Edit');
    const canSubmitPI = this.permissionService.getGrantedPolicy('MyERP.PurchaseInvoices.Submit');
    const canCancelPI = this.permissionService.getGrantedPolicy('MyERP.PurchaseInvoices.Cancel');
    const canCreateSalesInvoice = this.permissionService.getGrantedPolicy('MyERP.SalesInvoices.Create');
    const canCreatePurchaseReceipt = this.permissionService.getGrantedPolicy('MyERP.PurchaseReceipts.Create');
    const canCreateLCV = this.permissionService.getGrantedPolicy('MyERP.LandedCostVouchers.Create');
    const canCreatePaymentRequest = this.permissionService.getGrantedPolicy('MyERP.PaymentEntries.Create');

    if (this.invoice.status === 'Draft') {
      if (canSubmitPI) {
        actions.push({ name: 'submit', label: '::Submit', icon: 'paper-plane', color: 'primary' });
      }
    }
    if (this.invoice.status === 'Submitted') {
      actions.push({ name: 'post', label: '::Post', icon: 'check-double', color: 'success' });
      this.addLhdnActions(actions);
      if (canCancelPI) {
        actions.push({ name: 'cancel', label: '::Cancel', icon: 'ban', color: 'danger' });
      }
    }
    if (this.invoice.status === 'Posted') {
      const outstanding = (this.invoice as any).outstandingAmount ?? 0;
      const grandTotal = this.invoice.grandTotal ?? 0;
      if (!this.invoice.isReturn && outstanding > 0) {
        actions.push({ name: 'payment', label: '::MakePayment', icon: 'money-bill', color: 'success' });
      }
      // Per ERPNext #59367: Return / Debit Note respects Purchase Invoice create permission
      if (!this.invoice.isReturn && canCreatePurchaseInvoice && (outstanding >= 0 || Math.abs(outstanding) < grandTotal)) {
        actions.push({ name: 'return', label: '::CreateDebitNote', icon: 'rotate-left', color: 'warning' });
      }
      if (!this.invoice.isReturn && !(this.invoice as any).isDebitNote && canCreatePurchaseInvoice) {
        actions.push({ name: 'debitNote', label: '::MakeDebitNote', icon: 'file-circle-plus', color: 'info' });
      }
      if (outstanding > 0) {
        if (canCreatePaymentRequest && !this.invoice.isReturn) {
          actions.push({ name: 'paymentRequest', label: '::CreatePaymentRequest', icon: 'credit-card', color: 'primary' });
        }
        actions.push({ name: 'writeOff', label: '::WriteOff', icon: 'eraser', color: 'secondary' });
      }
      // Per ERPNext #59367: Hold / Release Date requires write/edit permission and outstanding != 0
      if (!this.invoice.isReturn && outstanding !== 0 && canEditPurchaseInvoice) {
        if (this.invoice.onHold) {
          actions.push({ name: 'unblock', label: '::UnblockInvoice', icon: 'lock-open', color: 'success' });
        } else {
          actions.push({ name: 'block', label: '::BlockInvoice', icon: 'lock', color: 'warning' });
        }
      }
      // Per ERPNext PR #66937: show Make Sales Invoice only while pending qty remains and not made from counterpart SI
      const canCreateIcSi = this.invoice.canCreateInterCompanySalesInvoice
        ?? (this.invoice.isInternalSupplier && !this.invoice.interCompanyInvoiceId && !this.invoice.isReturn);
      if (canCreateIcSi && canCreateSalesInvoice) {
        actions.push({ name: 'createSalesInvoice', label: '::MakeSalesInvoice', icon: 'file-invoice', color: 'info' });
      }
      // Per ERPNext #59367: Purchase Receipt while goods are still to arrive and the invoice moves no stock itself
      if ((this.invoice.perReceived ?? 100) < 100 && !this.invoice.updateStock && !this.invoice.isReturn
        && !this.invoice.isDebitNote && canCreatePurchaseReceipt) {
        actions.push({ name: 'createReceipt', label: '::CreatePurchaseReceipt', icon: 'truck-ramp-box', color: 'info' });
      }
      // Per ERPNext #59367: Landed Cost Voucher if updateStock
      if ((this.invoice as any).updateStock && canCreateLCV) {
        actions.push({ name: 'createLCV', label: '::CreateLandedCostVoucher', icon: 'receipt', color: 'info' });
      }
      this.addLhdnActions(actions);
      if (canCancelPI) {
        actions.push({ name: 'cancel', label: '::Cancel', icon: 'ban', color: 'danger' });
      }
    }
    if (this.invoice.status === 'Cancelled') {
      if (canCreatePurchaseInvoice) {
        actions.push({ name: 'amend', label: '::Amend', icon: 'file-circle-plus', color: 'success' });
      }
    }
    return actions;
  }

  private addLhdnActions(actions: WorkflowAction[]): void {
    if (!this.invoice) return;
    const canSubmitEInvoice = this.permissionService.getGrantedPolicy('MyERP.EInvoice.Submit');
    const canCancelEInvoice = this.permissionService.getGrantedPolicy('MyERP.EInvoice.Cancel');
    const canSubmitLhdn = canSubmitEInvoice && (!this.invoice.eInvoiceStatus
      || this.invoice.eInvoiceStatus === 'NotSubmitted'
      || this.invoice.eInvoiceStatus === 'Invalid'
      || this.invoice.eInvoiceStatus === 'Rejected'
      || this.invoice.eInvoiceStatus === 'Failed'
      || this.invoice.eInvoiceStatus === 'Cancelled');
    if (canSubmitLhdn) {
      const isResubmit = this.invoice.eInvoiceStatus === 'Invalid'
        || this.invoice.eInvoiceStatus === 'Rejected'
        || this.invoice.eInvoiceStatus === 'Failed'
        || this.invoice.eInvoiceStatus === 'Cancelled';
      actions.push({ name: 'submitLhdn', label: isResubmit ? '::ResubmitToLhdn' : '::SubmitToLhdn', icon: 'cloud-arrow-up', color: 'primary' });
    }
    // Per MyInvois public/js/puchase.js (custom_check_supplier_tin): allow on-demand LHDN Supplier TIN lookup
    if (this.invoice.supplierId) {
      actions.push({ name: 'checkSupplierTin', label: '::CheckSupplierTin', icon: 'id-card', color: 'info' });
    }
    if (this.invoice.eInvoiceStatus === 'Valid' || isAwaitingLhdnValidation(this.invoice.eInvoiceStatus)) {
      actions.push({ name: 'refreshLhdn', label: '::RefreshStatus', icon: 'rotate', color: 'info' });
    }
    if (canCancelEInvoice && (this.invoice.eInvoiceStatus === 'Valid' || isAwaitingLhdnValidation(this.invoice.eInvoiceStatus)) && this.isWithin72HourWindow()) {
      actions.push({ name: 'rejectLhdn', label: '::RejectEInvoice', icon: 'ban', color: 'warning' });
      actions.push({ name: 'cancelLhdn', label: '::CancelEInvoice', icon: 'cloud-xmark', color: 'warning' });
    }
  }

  ngOnInit(): void {
    if (this.route.paramMap) {
      this.routeSub = this.route.paramMap.subscribe(params => {
        const id = params.get('id');
        if (id) this.loadInvoice(id);
      });
    } else {
      const id = this.route.snapshot?.paramMap?.get('id');
      if (id) this.loadInvoice(id);
    }
  }

  ngOnDestroy(): void {
    this.routeSub?.unsubscribe();
    this.loadSub?.unsubscribe();
  }

  private loadInvoice(id: string): void {
    this.paymentSchedule.set([]);
    this.linkedPayments.set([]);
    this.matchingData.set([]);
    this.taxWithholdingEntries.set([]);
    this.supplierHoldType.set(null);
    // Never leave the previous document, or a late response for it, under the new URL
    this.loadSub?.unsubscribe();
    this.invoice = null;
    this.loadSub = this.service.get(id).subscribe((result) => {
      this.invoice = result;
      this.service.getPaymentSchedule(id)
        .subscribe(schedule => this.paymentSchedule.set(schedule ?? []));
      // Load supplier hold status for payment warning
      if (result.supplierId) {
        this.supplierProxyService.get(result.supplierId).subscribe({
          next: (s: any) => this.supplierHoldType.set(s?.holdType > 0 ? this.getHoldLabel(s.holdType) : null),
          error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
        });
      }
      // Load 3-way matching data for posted invoices with PO-linked items
      if (result.status === 'Posted' || result.status === 'Submitted') {
        this.loadThreeWayMatching(id);
        this.loadTaxWithholding(id);
        this.loadLinkedPayments(id);
      }
      // Load company data for print layout
      if (result.companyId) {
        this.companyService.get(result.companyId).subscribe({
          next: (company) => this.companyData.set(company),
          error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
        });
      }
    });
  }

  /** Loads 3-way matching data from backend (PO qty/rate vs PR qty vs PI qty/rate) */
  private loadThreeWayMatching(invoiceId: string): void {
    this.service.getThreeWayMatching(invoiceId).subscribe({
      next: (data: any) => this.matchingData.set(data ?? []),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  private loadTaxWithholding(invoiceId: string): void {
    this.service.getTaxWithholdingEntries(invoiceId).subscribe({
      next: (data: any) => this.taxWithholdingEntries.set(data ?? []),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  private loadLinkedPayments(invoiceId: string): void {
    this.service.getPayments(invoiceId).subscribe({
      next: (payments: any) => this.linkedPayments.set(payments ?? []),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  getTotalPaid(): number {
    return this.linkedPayments().reduce((sum, p) => sum + (p.paidAmount ?? 0), 0);
  }

  /** Returns true if any matching row has a discrepancy */
  hasMatchingDiscrepancy(): boolean {
    return this.matchingData().some(m => m.hasDiscrepancy);
  }

  /** Total tax withheld across all entries — displayed in TWE footer */
  getTotalWithheld(): number {
    return this.taxWithholdingEntries().reduce((sum: number, e: any) => sum + (e.withheldAmount ?? 0), 0);
  }

  onWorkflowAction(action: string): void {
    const id = this.invoice!.id!;
    switch (action) {
      case 'submit':
        this.runAction(this.service.submit(id), '::SuccessfullySubmitted', '::SubmitFailed');
        break;
      case 'post':
        this.runAction(this.service.post(id), '::SuccessfullyPosted', '::PostFailed');
        break;
      case 'cancel':
        this.confirmation.warn('::CancelConfirmation', '::AreYouSure').subscribe((status) => {
          if (status === Confirmation.Status.confirm) {
            this.runAction(this.service.cancel(id), '::SuccessfullyCancelled', '::CancelFailed');
          }
        });
        break;
      case 'payment':
        this.openQuickPayment();
        break;
      case 'paymentRequest':
        this.router.navigate(['/accounting/payment-requests/new'], {
          queryParams: { referenceDoctype: 'PurchaseInvoice', referenceId: id },
        });
        break;
      case 'return':
        this.confirmation.warn('::ReturnConfirmation', '::AreYouSure').subscribe((status) => {
          if (status === Confirmation.Status.confirm) {
            this.conversionService.makePurchaseInvoiceReturn(id).subscribe({
              next: (ret) => {
                this.toaster.success('::ReturnCreated');
                this.router.navigate(['/purchasing/invoices', ret.id]);
              },
              error: (err: any) => {
                const reason = extractAbpErrorOrNull(err);
                this.toaster.error(reason || '::OperationFailed');
              }
            });
          }
        });
        break;
      case 'debitNote':
        this.confirmation.warn('::DebitNoteConfirmation', '::AreYouSure').subscribe((status) => {
          if (status === Confirmation.Status.confirm) {
            this.service.createDebitNote(id).subscribe({
              next: (dn) => {
                this.toaster.success('::DebitNoteCreated');
                this.router.navigate(['/purchasing/invoices', dn.id]);
              },
              error: (err: any) => {
                const reason = extractAbpErrorOrNull(err);
                this.toaster.error(reason || '::OperationFailed');
              },
            });
          }
        });
        break;
      case 'createSalesInvoice':
        this.service.createInterCompanySalesInvoice(id).subscribe({
          next: (si) => {
            this.toaster.success('::SuccessfullyCreated');
            this.router.navigate(['/sales/invoices', si.id]);
          },
          error: (err: any) => {
            const reason = extractAbpErrorOrNull(err);
            this.toaster.error(reason || '::OperationFailed');
          },
        });
        break;
      case 'createReceipt':
        this.conversionService.convertPurchaseInvoiceToReceipt(id).subscribe({
          next: (pr) => {
            this.toaster.success('::SuccessfullyCreated');
            this.router.navigate(['/purchasing/receipts', pr.id]);
          },
          error: (err: any) => {
            const reason = extractAbpErrorOrNull(err);
            this.toaster.error(reason || '::OperationFailed');
          },
        });
        break;
      case 'createLCV':
        this.router.navigate(['/inventory/landed-costs/new'], {
          queryParams: { purchaseInvoiceId: id }
        });
        break;
      case 'writeOff':
        this.confirmation.warn('::WriteOffConfirmation', '::AreYouSure').subscribe((status) => {
          if (status === Confirmation.Status.confirm) {
            this.service.writeOff(id).subscribe({
              next: () => { this.toaster.success('::SuccessfullyWrittenOff'); this.reloadAfterAction(); },
              error: (err: any) => this.handleError(err),
            });
          }
        });
        break;
      case 'amend':
        this.service.amend(id).subscribe({
          next: (amended) => this.router.navigate(['/purchasing/invoices', amended.id]),
          error: (err: any) => this.handleError(err),
        });
        break;
      case 'block':
        this.openBlockDialog();
        break;
      case 'unblock':
        this.confirmation.warn('::AreYouSure', '::AreYouSure').subscribe((status) => {
          if (status === Confirmation.Status.confirm) {
            this.runAction(this.service.unblock(id), '::SuccessfullySaved', '::UnblockFailed');
          }
        });
        break;
      case 'submitLhdn':
        this.submitToLhdn();
        break;
      case 'refreshLhdn':
        this.refreshLhdnStatus();
        break;
      case 'cancelLhdn':
        this.cancelLhdn();
        break;
      case 'rejectLhdn':
        this.rejectLhdn();
        break;
      case 'checkSupplierTin':
        this.checkSupplierTin();
        break;
    }
  }

  private submitToLhdn(): void {
    this.eInvoiceService.submit({
      companyId: this.invoice!.companyId!,
      sourceDocumentType: 'PurchaseInvoice',
      sourceDocumentId: this.invoice!.id!,
      isExplicitManualSubmission: true,
    }).subscribe({
      next: (submission: any) => {
        notifyLhdnSubmission(this.toaster, submission);
        this.reloadAfterAction();
      },
      error: (err: any) => {
        this.toaster.error(extractAbpErrorMessage(err, '::LhdnSubmissionFailed'));
      },
    });
  }

  private refreshLhdnStatus(): void {
    const submissionId = (this.invoice as any).lhdnSubmissionId ?? this.invoice!.id!;
    this.eInvoiceService.getStatus(submissionId).subscribe({
      next: () => {
        this.toaster.success('::LhdnStatusRefreshed');
        this.reloadAfterAction();
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::LhdnRefreshFailed')),
    });
  }

  /** Per MyInvois public/js/puchase.js (custom_check_supplier_tin): fetches and persists Supplier TIN via LHDN API. */
  checkSupplierTin(): void {
    if (!this.invoice?.id) return;
    this.eInvoiceService.searchTaxpayer({
      purchaseInvoiceId: this.invoice.id,
      supplierId: this.invoice.supplierId || undefined,
    }).subscribe({
      next: (res) => {
        if (res.isSuccess && res.tin) {
          this.toaster.success('::TinFetchedSuccessfullyValue', undefined, { messageLocalizationParams: [res.tin ?? ''] });
          this.reloadAfterAction();
        } else {
          this.toaster.warn(res.errorMessage || '::TinLookupNotFound');
        }
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::ErrorWhileFetchingTin')),
    });
  }

  private cancelLhdn(): void {
    this.cancelLhdnReason.set('');
    this.showCancelLhdnDialog.set(true);
  }

  closeCancelLhdnDialog(): void {
    if (this.isCancellingLhdn()) return;
    this.showCancelLhdnDialog.set(false);
    this.cancelLhdnReason.set('');
  }

  confirmCancelLhdn(): void {
    const reason = this.cancelLhdnReason().trim();
    if (!this.invoice?.id || !reason || reason.length > 300 || this.isCancellingLhdn()) return;
    this.isCancellingLhdn.set(true);
    const submissionId = (this.invoice as any).lhdnSubmissionId ?? this.invoice.id;
    this.eInvoiceService.cancel({ submissionId, reason }).subscribe({
      next: () => {
        this.isCancellingLhdn.set(false);
        this.showCancelLhdnDialog.set(false);
        this.cancelLhdnReason.set('');
        this.toaster.success('::LhdnInvoiceCancelled');
        this.reloadAfterAction();
      },
      error: (err: any) => {
        this.isCancellingLhdn.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::LhdnCancelFailed'));
      },
    });
  }

  private rejectLhdn(): void {
    this.rejectLhdnReason.set('');
    this.showRejectLhdnDialog.set(true);
  }

  closeRejectLhdnDialog(): void {
    if (this.isRejectingLhdn()) return;
    this.showRejectLhdnDialog.set(false);
    this.rejectLhdnReason.set('');
  }

  confirmRejectLhdn(): void {
    const reason = this.rejectLhdnReason().trim();
    if (!this.invoice?.id || !reason || reason.length > 300 || this.isRejectingLhdn()) return;
    this.isRejectingLhdn.set(true);
    const submissionId = (this.invoice as any).lhdnSubmissionId ?? this.invoice.id;
    this.eInvoiceService.reject({ submissionId, reason }).subscribe({
      next: () => {
        this.isRejectingLhdn.set(false);
        this.showRejectLhdnDialog.set(false);
        this.rejectLhdnReason.set('');
        this.toaster.success('::LhdnRejectedSuccessfully');
        this.reloadAfterAction();
      },
      error: (err: any) => {
        this.isRejectingLhdn.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  isWithin72HourWindow(): boolean {
    const submittedAt = (this.invoice as any)?.lhdnSubmittedAt;
    if (!submittedAt) return false;
    const hoursSince = (Date.now() - new Date(submittedAt).getTime()) / (1000 * 60 * 60);
    return hoursSince <= 72;
  }

  lhdnValidationSteps = signal<LhdnValidationStepDto[]>([]);
  lhdnDetailsLoading = signal(false);

  loadLhdnValidationSteps(): void {
    const uuid = (this.invoice as any)?.lhdnUuid;
    if (!uuid || this.lhdnDetailsLoading() || typeof this.eInvoiceService?.getDocumentDetails !== 'function') return;
    this.lhdnDetailsLoading.set(true);
    this.eInvoiceService.getDocumentDetails(uuid).subscribe({
      next: res => {
        this.lhdnDetailsLoading.set(false);
        if (res.isSuccess === false) {
          this.toaster.error(res.errorMessage || '::OperationFailed');
          return;
        }
        this.lhdnValidationSteps.set(res.validationSteps ?? []);
      },
      error: (err: any) => {
        this.lhdnDetailsLoading.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  getLhdnQrCodeUrl(): string {
    const inv = this.invoice as any;
    if (inv?.qrCodeUrl && (inv.qrCodeUrl.startsWith('data:image/') || inv.qrCodeUrl.includes('api.qrserver.com'))) {
      return inv.qrCodeUrl;
    }
    const verifyUrl = this.getLhdnVerificationUrl();
    if (!verifyUrl) return '';
    return `https://api.qrserver.com/v1/create-qr-code/?size=96x96&data=${encodeURIComponent(verifyUrl)}`;
  }

  getLhdnVerificationUrl(): string {
    const inv = this.invoice as any;
    if (inv?.qrCodeUrl && /^https?:\/\//i.test(inv.qrCodeUrl) && !inv.qrCodeUrl.includes('api.qrserver.com')) {
      return inv.qrCodeUrl;
    }
    if (inv?.lhdnUuid && inv?.lhdnLongId) {
      return `https://myinvois.hasil.gov.my/${inv.lhdnUuid}/share/${inv.lhdnLongId}`;
    }
    if (inv?.lhdnLongId) {
      return `https://myinvois.hasil.gov.my/${inv.lhdnLongId}/share`;
    }
    return '';
  }

  // --- Quick Payment Dialog ---
  openQuickPayment(): void {
    const outstanding = this.getOutstandingAmount();
    this.quickPaymentAmount.set(outstanding);
    this.quickPaymentDate.set(todayLocalDate());
    this.quickPaymentReference.set('');
    this.quickPaymentMode.set('');
    this.showQuickPayment.set(true);
    if (this.modesOfPayment().length === 0) {
      this.masterDataService.getModesOfPayment().subscribe({
        next: (res: any) => this.modesOfPayment.set(res.items ?? res ?? []),
        error: (err: any) => this.handleError(err),
      });
    }
  }

  cancelQuickPayment(): void {
    this.showQuickPayment.set(false);
  }

  // --- Invoice-Level Hold Dialog ---
  openBlockDialog(): void {
    this.blockHoldComment.set('');
    this.blockReleaseDate.set('');
    this.showBlockDialog.set(true);
  }

  cancelBlockDialog(): void {
    this.showBlockDialog.set(false);
  }

  submitBlock(): void {
    const id = this.invoice?.id;
    if (!id) return;
    this.runAction(
      this.service.block(id, this.blockHoldComment() || undefined, this.blockReleaseDate() || undefined),
      '::SuccessfullySaved',
      '::BlockFailed',
    );
    this.showBlockDialog.set(false);
  }

  submitQuickPayment(): void {
    const inv = this.invoice;
    if (!inv?.id) return;
    const amount = this.quickPaymentAmount();
    if (amount <= 0) {
      this.toaster.warn('::AmountMustBePositive');
      return;
    }
    this.isProcessingPayment.set(true);
    this.paymentEntryService.getPaymentEntryTemplate('PurchaseInvoice', inv.id).subscribe({
      next: (template) => {
        const payment = buildQuickPayment(template, {
          amount,
          date: this.quickPaymentDate(),
          reference: this.quickPaymentReference().trim(),
          mode: this.modesOfPayment().find(m => m.id === this.quickPaymentMode()),
        });
        if (!payment) {
          this.isProcessingPayment.set(false);
          this.toaster.warn('::QuickPaymentNeedsBankAccount');
          return;
        }
        this.createQuickPayment(payment);
      },
      error: (err: any) => this.quickPaymentNotCreated(err),
    });
  }

  private createQuickPayment(payment: CreatePaymentEntryDto): void {
    this.paymentEntryService.create(payment).subscribe({
      next: (created) => {
        this.paymentEntryService.submit(created.id!).pipe(
          switchMap(() => this.paymentEntryService.post(created.id!)),
        ).subscribe({
          next: () => {
            this.closeQuickPayment();
            this.toaster.success('::PaymentMadeSuccessfully');
          },
          error: (err: any) => {
            // The payment exists by now: say why it was not posted and where that leaves it
            this.closeQuickPayment();
            this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
            this.toaster.info('::PaymentCreatedAsDraft');
          },
        });
      },
      error: (err: any) => this.quickPaymentNotCreated(err),
    });
  }

  private closeQuickPayment(): void {
    this.isProcessingPayment.set(false);
    this.showQuickPayment.set(false);
    this.reloadAfterAction();
  }

  private quickPaymentNotCreated(err: any): void {
    this.isProcessingPayment.set(false);
    this.toaster.error(extractAbpErrorMessage(err, '::FailedToCreatePaymentEntry'));
  }

  isMultiCurrency(): boolean {
    const inv = this.invoice as any;
    return inv?.exchangeRate != null && inv.exchangeRate !== 1 && inv.exchangeRate > 0;
  }

  getOutstandingAmount(): number {
    if (!this.invoice) return 0;
    const inv = this.invoice as any;
    return Math.max(0, (inv.grandTotal ?? 0) - (inv.amountPaid ?? 0) - (inv.writeOffAmount ?? 0) - (inv.totalAdvance ?? 0));
  }

  getPaymentPercent(): number {
    if (!this.invoice || !this.invoice.grandTotal || this.invoice.grandTotal <= 0) return 0;
    const paid = (this.invoice as any).amountPaid ?? 0;
    return Math.min(100, (paid / this.invoice.grandTotal) * 100);
  }

  goToFullPaymentForm(): void {
    this.showQuickPayment.set(false);
    const inv = this.invoice!;
    const outstanding = Math.max(0, inv.outstandingAmount ?? ((inv.grandTotal ?? 0) - (inv.amountPaid ?? 0)));
    this.router.navigate(['/accounting/payments/new'], {
      queryParams: {
        partyType: 'Supplier',
        partyId: inv.supplierId,
        againstInvoiceType: 'PurchaseInvoice',
        againstInvoiceId: inv.id,
        amount: outstanding > 0 ? outstanding : undefined,
        companyId: inv.companyId,
        currency: inv.currencyCode || undefined,
      }
    });
  }

  /** Reloads only once the action is done, so the page never shows the status from before it. */
  private runAction(request: Observable<unknown>, done: string, failed: string): void {
    request.subscribe({
      next: () => {
        this.toaster.success(done);
        this.reloadAfterAction();
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, failed)),
    });
  }

  private reloadAfterAction(): void {
    const id = this.invoice!.id!;
    this.service.get(id).subscribe({
      next: (r) => { this.invoice = r; this.loadLinkedPayments(id); },
      error: (err: any) => this.handleError(err),
    });
  }

  private handleError(err: any): void {
    this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
  }

  printInvoice(): void {
    window.print();
  }

  downloadPdf(): void {
    if (!this.invoice?.id || !this.documentPrintService) return;
    this.documentPrintService.getPurchaseInvoicePrint(this.invoice.id).subscribe({
      next: (result) => {
        if (!downloadPdfFromResult(result, `${this.invoice?.invoiceNumber || 'purchase-invoice'}.pdf`)) {
          this.toaster.error('::OperationFailed');
        }
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  amend(): void {
    this.service.amend(this.invoice!.id!).subscribe({
      next: (amended) => {
        this.router.navigate(['/purchasing/invoices', amended.id]);
      },
      error: (err: any) => this.handleError(err),
    });
  }

  deleteInvoice(): void {
    this.confirmation.warn('::DeleteConfirmation', '::AreYouSure').subscribe((status) => {
      if (status !== Confirmation.Status.confirm) return;
      this.service.delete(this.invoice!.id!).subscribe({
        next: () => this.router.navigate(['/purchasing/invoices']),
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    });
  }

  // --- Early Payment Discount Helpers ---

  isTermOverdue(entry: any): boolean {
    if (!entry.dueDate || entry.outstanding <= 0.01) return false;
    const today = new Date();
    today.setHours(0, 0, 0, 0);
    const dueDate = new Date(entry.dueDate);
    dueDate.setHours(0, 0, 0, 0);
    return dueDate < today;
  }

  /** Net total of the rows, before the document discount. */
  getSubtotal(): number {
    return (this.invoice?.items ?? []).reduce((sum, i) => sum + (i.quantity ?? 0) * (i.unitPrice ?? 0), 0);
  }

  hasActiveDiscount(entry: any): boolean {
    if (!entry.discountType || entry.discountPercentage <= 0 || entry.outstanding <= 0.01) return false;
    if (!entry.discountValidTill) return true;
    const today = new Date();
    today.setHours(0, 0, 0, 0);
    const validTill = new Date(entry.discountValidTill);
    validTill.setHours(0, 0, 0, 0);
    return today <= validTill;
  }

  isDiscountExpired(entry: any): boolean {
    if (!entry.discountValidTill) return false;
    const today = new Date();
    today.setHours(0, 0, 0, 0);
    const validTill = new Date(entry.discountValidTill);
    validTill.setHours(0, 0, 0, 0);
    return today > validTill;
  }

  getDiscountSaving(entry: any): number {
    if (!entry.discountType || entry.discountPercentage <= 0) return 0;
    if (entry.discountType === 'Percentage') {
      return entry.paymentAmount * entry.discountPercentage / 100;
    }
    return entry.discountPercentage;
  }

  getTotalDiscountSavings(): number {
    return this.paymentSchedule()
      .filter(e => this.hasActiveDiscount(e))
      .reduce((sum, e) => sum + this.getDiscountSaving(e), 0);
  }

  private getHoldLabel(holdType: number): string {
    switch (holdType) {
      case 1: return 'All Transactions';
      case 2: return 'Invoices';
      case 3: return 'Payments';
      default: return 'On Hold';
    }
  }
}
