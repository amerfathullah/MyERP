import { isAwaitingLhdnValidation, notifyLhdnSubmission } from '../../shared/utils/lhdn-submission.util';
import { Component, inject, OnDestroy, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { DocumentPrintService } from '../../proxy/core/document-print.service';
import { MasterDataService } from '../../proxy/core/master-data.service';
import { PaymentEntryService } from '../../proxy/accounting/payment-entry.service';
import { DocumentEmailService } from '../../proxy/sales/document-email.service';
import { FormsModule } from '@angular/forms';
import { CompanyService } from '../../proxy/core/company.service';
import { PageModule } from '@abp/ng.components/page';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { LocalizationPipe, LocalizationService, PermissionService } from '@abp/ng.core';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { LhdnStatusBadgeComponent } from '../../shared/components/lhdn-status-badge/lhdn-status-badge.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { SalesInvoiceService } from '../../proxy/sales/sales-invoice.service';
import { SalesPersonService } from '../../proxy/sales/sales-person.service';
import { DunningService } from '../../proxy/sales/dunning.service';
import { DocumentConversionService } from '../../proxy/sales/document-conversion.service';
import { EInvoiceService } from '../../proxy/einvoice/einvoice.service';
import type { LhdnValidationStepDto } from '../../proxy/einvoice/models';
import type { SalesInvoiceDto, SalesInvoiceTimesheetDto } from '../../proxy/sales/models';
import { extractAbpErrorMessage, extractAbpErrorOrNull } from '../../shared/utils/abp-error.util';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';
import { buildQuickPayment } from '../../shared/utils/quick-payment.util';
import type { CreatePaymentEntryDto } from '../../proxy/accounting/models';
import type { ModeOfPaymentLookupDto } from '../../proxy/core/models';
import { Observable, Subscription, switchMap } from 'rxjs';

export interface DetailWorkflowAction {
  name: string;
  label: string;
  icon: string;
  btnClass: string;
}

import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { InvoicePrintLayoutComponent } from '../../shared/components/invoice-print-layout/invoice-print-layout.component';
import { VoucherLedgerComponent } from '../../shared/components/voucher-ledger/voucher-ledger.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';
import { CompanyCurrencyPipe } from '../../shared/pipes/company-currency.pipe';
import { downloadPdfFromResult } from '../../shared/utils/pdf-download.util';

@Component({
  selector: 'app-sales-invoice-detail',
  standalone: true,
  imports: [
    CommonModule,
    PageModule,
    StatusBadgeComponent,
    LhdnStatusBadgeComponent,
    ActivityLogComponent,
    BreadcrumbComponent,
    InvoicePrintLayoutComponent,
    VoucherLedgerComponent,
    DocumentConnectionsComponent,
    CompanyCurrencyPipe,
    FormsModule,
    RouterLink,
    LocalizationPipe],
  templateUrl: './sales-invoice-detail.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./sales-invoice-detail.component.scss'],
})
export class SalesInvoiceDetailComponent implements OnInit, OnDestroy {
  private loadSub?: Subscription;
  private routeSub?: Subscription;
  private route = inject(ActivatedRoute);
  private router = inject(Router);
  private companyService = inject(CompanyService);
  private service = inject(SalesInvoiceService);
  private salesPersonService = inject(SalesPersonService);
  private eInvoiceService = inject(EInvoiceService);
  private dunningService = inject(DunningService);
  private conversionService = inject(DocumentConversionService);
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);
  private documentPrintService = inject(DocumentPrintService);
  private masterDataService = inject(MasterDataService);
  private paymentEntryService = inject(PaymentEntryService);
  private documentEmailService = inject(DocumentEmailService);
  private localization = inject(LocalizationService);
  private permissionService = inject(PermissionService);

  invoice: (SalesInvoiceDto & {
    isConsolidated?: boolean;
    consolidatedSalesInvoiceId?: string | null;
    consolidatedSalesInvoiceNumber?: string | null;
  }) | null = null;
  itemColumns = ['description', 'quantity', 'unitPrice', 'taxAmount', 'lineTotal'];
  paymentSchedule = signal<any[]>([]);
  linkedPayments = signal<any[]>([]);
  timeLogs = signal<SalesInvoiceTimesheetDto[]>([]);
  companyData = signal<any>(null);

  // Quick Payment Dialog state
  showQuickPayment = signal(false);
  quickPaymentAmount = signal(0);
  quickPaymentDate = signal(todayLocalDate());
  quickPaymentReference = signal('');
  quickPaymentMode = signal('');
  isProcessingPayment = signal(false);
  modesOfPayment = signal<ModeOfPaymentLookupDto[]>([]);

  // LHDN e-Invoice cancellation modal state (matches EInvoiceListComponent)
  showCancelLhdnDialog = signal(false);
  cancelLhdnReason = signal('');
  isCancellingLhdn = signal(false);
  readonly lhdnCancelPresets = ['Wrong buyer details', 'Incorrect invoice amount', 'Duplicate submission', 'Order cancelled'];

  canEdit(): boolean {
    return this.permissionService.getGrantedPolicy('MyERP.SalesInvoices.Edit');
  }

  canDelete(): boolean {
    return this.permissionService.getGrantedPolicy('MyERP.SalesInvoices.Delete');
  }

  canCreate(): boolean {
    return this.permissionService.getGrantedPolicy('MyERP.SalesInvoices.Create');
  }

  hasOverduePayment(): boolean {
    const today = new Date();
    today.setHours(0, 0, 0, 0);
    const hasOverdueSchedule = this.paymentSchedule().some(
      (row: any) => row.dueDate && new Date(row.dueDate) < today && (row.outstanding ?? 1) > 0
    );
    // Per ERPNext PR #64508 / commit 1b149f03fb: opening invoices may not have payment schedule
    const isOverdueOpening =
      Boolean((this.invoice as any)?.isOpening) &&
      Boolean(this.invoice?.dueDate) &&
      new Date(this.invoice!.dueDate) < today &&
      ((this.invoice as any).outstandingAmount ?? 1) > 0;
    return hasOverdueSchedule || isOverdueOpening;
  }

  get workflowActions(): DetailWorkflowAction[] {
    if (!this.invoice) return [];
    const actions: DetailWorkflowAction[] = [];
    const canCreateSalesInvoice = this.permissionService.getGrantedPolicy('MyERP.SalesInvoices.Create');
    const canSubmitSI = this.permissionService.getGrantedPolicy('MyERP.SalesInvoices.Submit');
    const canCancelSI = this.permissionService.getGrantedPolicy('MyERP.SalesInvoices.Cancel');
    const canCreateDeliveryNote = this.permissionService.getGrantedPolicy('MyERP.DeliveryNotes.Create');
    const canCreateDunning = this.permissionService.getGrantedPolicy('MyERP.Dunnings.Create');
    const canCreateMaintenanceSchedule = this.permissionService.getGrantedPolicy('MyERP.MaintenanceSchedules.Create');
    const canCreatePurchaseInvoice = this.permissionService.getGrantedPolicy('MyERP.PurchaseInvoices.Create');
    const canCreateInvoiceDiscounting = this.permissionService.getGrantedPolicy('MyERP.InvoiceDiscounting.Create');
    const canCreatePaymentRequest = this.permissionService.getGrantedPolicy('MyERP.PaymentEntries.Create');

    switch (this.invoice.status) {
      case 'Draft':
        if (canSubmitSI) {
          actions.push({ name: 'submit', label: '::Submit', icon: 'fa fa-paper-plane', btnClass: 'btn-primary' });
        }
        break;
      case 'Submitted':
        if (this.invoice.isEInvoiceOnly) {
          // Never reaches Posted, so its LHDN actions belong here
          this.addLhdnActions(actions);
          if (canCancelSI) {
            actions.push({ name: 'cancel', label: '::Cancel', icon: 'fa fa-ban', btnClass: 'btn-outline-danger' });
          }
          break;
        }
        actions.push({ name: 'post', label: '::Post', icon: 'fa fa-check-double', btnClass: 'btn-success' });
        this.addLhdnActions(actions);
        if (canCancelSI) {
          actions.push({ name: 'cancel', label: '::Cancel', icon: 'fa fa-ban', btnClass: 'btn-outline-danger' });
        }
        break;
      case 'Posted':
        const outstanding = (this.invoice as any).outstandingAmount ?? 0;
        const grandTotal = this.invoice.grandTotal ?? 0;
        if (!(this.invoice as any).isReturn && outstanding > 0) {
          actions.push({ name: 'payment', label: '::MakePayment', icon: 'fa fa-money-bill', btnClass: 'btn-success' });
        }
        // Per ERPNext: SI→DN enables goods delivery from an already-posted invoice (service→goods flow)
        if (!(this.invoice as any).updateStock && !(this.invoice as any).isReturn && canCreateDeliveryNote) {
          actions.push({ name: 'createDN', label: '::CreateDeliveryNote', icon: 'fa fa-truck', btnClass: 'btn-outline-info' });
        }
        // Per ERPNext #59367: Return / Credit Note respects Sales Invoice create permission
        if (canCreateSalesInvoice && !(this.invoice as any).isReturn && (outstanding >= 0 || Math.abs(outstanding) < grandTotal)) {
          actions.push({ name: 'return', label: '::CreateReturn', icon: 'fa fa-rotate-left', btnClass: 'btn-outline-warning' });
        }
        if (canCreateSalesInvoice && !(this.invoice as any).isReturn && !(this.invoice as any).isDebitNote && !(this.invoice as any).consolidatedSalesInvoiceId) {
          actions.push({ name: 'debitNote', label: '::CreateDebitNote', icon: 'fa fa-file-circle-plus', btnClass: 'btn-outline-info' });
        }
        // Per ERPNext #59367: Dunning if payment is overdue and can create Dunning
        if (!(this.invoice as any).updateStock && canCreateDunning && this.hasOverduePayment()) {
          actions.push({ name: 'dunning', label: '::Dunning', icon: 'fa fa-bell', btnClass: 'btn-outline-warning' });
        }
        // Per ERPNext #59367: Maintenance Schedule if posted and can create Maintenance Schedule
        if (canCreateMaintenanceSchedule) {
          actions.push({ name: 'maintenanceSchedule', label: '::MaintenanceSchedule', icon: 'fa fa-wrench', btnClass: 'btn-outline-info' });
        }
        // Per ERPNext PR #66937: show while uninvoiced pending qty remains and not made from counterpart PI
        const canCreateIcPi = this.invoice.canCreateInterCompanyPurchaseInvoice
          ?? (this.invoice.isInternalCustomer && !this.invoice.interCompanyPurchaseInvoiceId && !(this.invoice as any).isReturn);
        if (canCreateIcPi && canCreatePurchaseInvoice) {
          actions.push({ name: 'createPurchaseInvoice', label: '::MakePurchaseInvoice', icon: 'fa fa-file-invoice', btnClass: 'btn-outline-info' });
        }
        if (outstanding > 0) {
          if (canCreatePaymentRequest && !(this.invoice as any).isReturn) {
            actions.push({ name: 'paymentRequest', label: '::CreatePaymentRequest', icon: 'fa fa-credit-card', btnClass: 'btn-outline-primary' });
          }
          actions.push({ name: 'writeOff', label: '::WriteOff', icon: 'fa fa-eraser', btnClass: 'btn-outline-secondary' });
          if (canCreateInvoiceDiscounting && !(this.invoice as any).isReturn && !this.invoice.isDiscounted) {
            actions.push({ name: 'invoiceDiscounting', label: '::CreateInvoiceDiscounting', icon: 'fa fa-percent', btnClass: 'btn-outline-info' });
          }
        }
        if (canCancelSI) {
          actions.push({ name: 'cancel', label: '::Cancel', icon: 'fa fa-ban', btnClass: 'btn-outline-danger' });
        }
        this.addLhdnActions(actions);
        actions.push({ name: 'sendEmail', label: '::SendEmail', icon: 'fa fa-envelope', btnClass: 'btn-outline-secondary' });
        actions.push({ name: 'setRecurring', label: '::SetRecurring', icon: 'fa fa-repeat', btnClass: 'btn-outline-info' });
        break;
      case 'Cancelled':
        if (canCreateSalesInvoice) {
          actions.push({ name: 'amend', label: '::Amend', icon: 'fa fa-file-circle-plus', btnClass: 'btn-outline-success' });
        }
        break;
    }
    return actions;
  }

  private addLhdnActions(actions: DetailWorkflowAction[]): void {
    const invoice = this.invoice!;
    const status = invoice.eInvoiceStatus;
    const canSubmitEInvoice = this.permissionService.getGrantedPolicy('MyERP.EInvoice.Submit');
    const canCancelEInvoice = this.permissionService.getGrantedPolicy('MyERP.EInvoice.Cancel');
    // Per MyInvois commit 0e3fc83 & 37d716d: allow submit/resubmit for NotSubmitted, Invalid, Rejected, Failed, or Cancelled (unless already consolidated)
    const isResubmit = status === 'Invalid' || status === 'Rejected' || status === 'Failed' || status === 'Cancelled';
    if (canSubmitEInvoice && (!status || status === 'NotSubmitted' || isResubmit) && !invoice.consolidatedSalesInvoiceId) {
      actions.push({ name: 'submitLhdn', label: isResubmit ? '::ResubmitToLhdn' : '::SubmitToLhdn', icon: 'fa fa-cloud-arrow-up', btnClass: 'btn-outline-primary' });
    }
    // Per MyInvois public/js/sales.js (custom_check_customer_tin): allow on-demand LHDN TIN lookup from Sales Invoice
    if (invoice.customerId && !invoice.isEInvoiceOnly) {
      actions.push({ name: 'checkCustomerTin', label: '::CheckCustomerTin', icon: 'fa fa-id-card', btnClass: 'btn-outline-info' });
    }
    if (status === 'Valid' || isAwaitingLhdnValidation(status)) {
      actions.push({ name: 'refreshLhdn', label: '::RefreshStatus', icon: 'fa fa-rotate', btnClass: 'btn-outline-info' });
    }
    if (canCancelEInvoice && (status === 'Valid' || isAwaitingLhdnValidation(status)) && this.isWithin72HourWindow()) {
      actions.push({ name: 'cancelLhdn', label: '::CancelEInvoice', icon: 'fa fa-cloud-xmark', btnClass: 'btn-outline-warning' });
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
    this.timeLogs.set([]);
    // Never leave the previous document, or a late response for it, under the new URL
    this.loadSub?.unsubscribe();
    this.invoice = null;
    this.loadSub = this.service.get(id).subscribe((result) => {
      this.invoice = result;
      // Load payment schedule
      this.service.getPaymentSchedule(id)
        .subscribe(schedule => this.paymentSchedule.set(schedule ?? []));
      this.service.getTimesheets(id).subscribe({
        next: logs => this.timeLogs.set(logs ?? []),
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
      });
      // Load linked payments for posted invoices
      if (result.status === 'Posted' || result.status === 'Submitted') {
        this.loadLinkedPayments(id);
      }
      // Load company data for print layout
      if ((result as any).companyId) {
        this.companyService.get((result as any).companyId).subscribe({
          next: (company) => this.companyData.set(company),
          error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
        });
      }
    });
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
        this.confirmation.warn('::Sales:CancelInvoiceConfirmation', '::AreYouSure').subscribe((status) => {
          if (status === Confirmation.Status.confirm) {
            this.runAction(this.service.cancel(id), '::SuccessfullyCancelled', '::CancelFailed');
          }
        });
        break;
      case 'payment':
        this.openQuickPayment();
        break;
      case 'return':
        this.confirmation.warn('::ReturnConfirmation', '::AreYouSure').subscribe((status) => {
          if (status === Confirmation.Status.confirm) {
            this.conversionService.makeSalesInvoiceReturn(id).subscribe({
              next: (ret) => {
                this.toaster.success('::ReturnCreated');
                this.router.navigate(['/sales/invoices', ret.id]);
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
                this.router.navigate(['/sales/invoices', dn.id]);
              },
              error: (err: any) => {
                const reason = extractAbpErrorOrNull(err);
                this.toaster.error(reason || '::OperationFailed');
              },
            });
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
      case 'checkCustomerTin':
        this.checkCustomerTin();
        break;
      case 'paymentRequest':
        this.router.navigate(['/accounting/payment-requests/new'], {
          queryParams: { referenceDoctype: 'SalesInvoice', referenceId: id },
        });
        break;
      case 'writeOff':
        this.confirmation.warn('::WriteOffConfirmation', '::AreYouSure').subscribe((status) => {
          if (status === Confirmation.Status.confirm) {
            this.service.writeOff(id).subscribe({
              next: () => { this.toaster.success('::SuccessfullyUpdated'); this.reloadAfterAction(); },
              error: (err: any) => {
                const reason = extractAbpErrorOrNull(err);
                this.toaster.error(reason || '::OperationFailed');
              },
            });
          }
        });
        break;
      case 'amend':
        this.service.amend(id).subscribe({
          next: (amended) => this.router.navigate(['/sales/invoices', amended.id]),
          error: (err: any) => {
            const reason = extractAbpErrorOrNull(err);
            this.toaster.error(reason || '::OperationFailed');
          },
        });
        break;
      case 'createDN':
        // Navigate to DN form with pre-fill from this SI
        this.router.navigate(['/sales/delivery-notes/new'], {
          queryParams: { salesInvoiceId: id, customerId: this.invoice!.customerId }
        });
        break;
      case 'dunning':
        this.dunningService.createFromSalesInvoice(id).subscribe({
          next: (dunning) => {
            this.toaster.success('::SuccessfullyCreated');
            this.router.navigate(['/sales/dunnings', dunning.id]);
          },
          error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
        });
        break;
      case 'maintenanceSchedule':
        this.router.navigate(['/maintenance/schedules/new'], {
          queryParams: { customerId: this.invoice!.customerId, salesInvoiceId: id }
        });
        break;
      case 'createPurchaseInvoice':
        this.service.createInterCompanyPurchaseInvoice(id).subscribe({
          next: (pi) => {
            this.toaster.success('::SuccessfullyCreated');
            this.router.navigate(['/purchasing/invoices', pi.id]);
          },
          error: (err: any) => {
            const reason = extractAbpErrorOrNull(err);
            this.toaster.error(reason || '::OperationFailed');
          },
        });
        break;
      case 'sendEmail':
        this.openSendEmailDialog();
        break;
      case 'invoiceDiscounting':
        this.router.navigate(['/accounting/invoice-discounting'], {
          queryParams: { salesInvoiceId: id },
        });
        break;
      case 'setRecurring':
        this.router.navigate(['/settings/auto-repeat'], {
          queryParams: {
            docType: 'SalesInvoice',
            docId: id,
            docNumber: this.invoice!.invoiceNumber
          }
        });
        break;
    }
  }

  private submitToLhdn(): void {
    this.eInvoiceService.submit({
      companyId: this.invoice!.companyId!,
      sourceDocumentType: 'SalesInvoice',
      sourceDocumentId: this.invoice!.id!,
      isExplicitManualSubmission: true,
    }).subscribe({
      next: (submission) => {
        notifyLhdnSubmission(this.toaster, submission);
        this.reloadAfterAction();
      },
      error: (err: any) => {
        this.toaster.error(extractAbpErrorMessage(err, '::LhdnSubmissionFailed'));
      },
    });
  }

  private refreshLhdnStatus(): void {
    const submissionId = this.invoice!.lhdnSubmissionId ?? this.invoice!.id!;
    this.eInvoiceService.getStatus(submissionId).subscribe({
      next: () => {
        this.toaster.success('::LhdnStatusRefreshed');
        this.reloadAfterAction();
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::LhdnRefreshFailed')),
    });
  }

  /** Per MyInvois public/js/sales.js (custom_check_customer_tin): fetches and persists Customer TIN via LHDN API. */
  checkCustomerTin(): void {
    if (!this.invoice?.id) return;
    this.eInvoiceService.searchTaxpayer({
      salesInvoiceId: this.invoice.id,
      customerId: this.invoice.customerId || undefined,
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

  isWithin72HourWindow(): boolean {
    const submittedAt = this.invoice?.lhdnSubmittedAt;
    if (!submittedAt) return false;
    const hoursSince = (Date.now() - new Date(submittedAt).getTime()) / (1000 * 60 * 60);
    return hoursSince <= 72;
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
    this.eInvoiceService.cancel({
      submissionId: this.invoice.lhdnSubmissionId ?? this.invoice.id,
      reason,
    }).subscribe({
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

  edit(): void {
    this.router.navigate(['/sales/invoices', this.invoice!.id, 'edit']);
  }

  goBack(): void {
    this.router.navigate(['/sales/invoices']);
  }

  printInvoice(): void {
    window.print();
  }

  downloadPdf(): void {
    this.documentPrintService.getSalesInvoicePrint(this.invoice!.id!)
      .subscribe({
        next: (result) => {
          if (!downloadPdfFromResult(result, 'invoice.pdf')) {
            this.toaster.error('::OperationFailed');
          }
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
  }

  duplicate(): void {
    this.router.navigate(['/sales/invoices/new'], {
      queryParams: { duplicateFrom: this.invoice!.id }
    });
  }

  amend(): void {
    this.service.amend(this.invoice!.id!).subscribe({
      next: (amended) => {
        this.router.navigate(['/sales/invoices', amended.id]);
      },
    });
  }

  // --- Quick Payment Dialog ---
  openQuickPayment(): void {
    const outstanding = this.getOutstandingAmount();
    this.quickPaymentAmount.set(outstanding);
    this.quickPaymentDate.set(todayLocalDate());
    this.quickPaymentReference.set('');
    this.quickPaymentMode.set('');
    this.showQuickPayment.set(true);
    // Load modes of payment if not yet loaded
    if (this.modesOfPayment().length === 0) {
      this.masterDataService.getModesOfPayment().subscribe({
        next: (res: any) => this.modesOfPayment.set(res.items ?? res ?? []),
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
      });
    }
  }

  cancelQuickPayment(): void {
    this.showQuickPayment.set(false);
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
    this.paymentEntryService.getPaymentEntryTemplate('SalesInvoice', inv.id).subscribe({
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
            this.toaster.success('::PaymentReceivedSuccessfully');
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
    const outstanding = (inv.grandTotal ?? 0)
      - (inv.amountPaid ?? 0)
      - (inv.writeOffAmount ?? 0)
      - (inv.totalAdvance ?? 0)
      - (inv.loyaltyRedemptionAmount ?? 0);
    return Math.max(0, outstanding);
  }

  getPaymentPercent(): number {
    if (!this.invoice || !this.invoice.grandTotal || this.invoice.grandTotal <= 0) return 0;
    const inv = this.invoice as any;
    const settled = (inv.amountPaid ?? 0) + (inv.writeOffAmount ?? 0) + (inv.totalAdvance ?? 0) + (inv.loyaltyRedemptionAmount ?? 0);
    return Math.min(100, (settled / this.invoice.grandTotal) * 100);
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

  /** LHDN QR code image URL generated from verification portal URL (per myinvois createxml.py) */
  getLhdnQrCodeUrl(): string {
    const inv = this.invoice as any;
    if (inv?.qrCodeUrl && (inv.qrCodeUrl.startsWith('data:image/') || inv.qrCodeUrl.includes('api.qrserver.com'))) {
      return inv.qrCodeUrl;
    }
    const verifyUrl = this.getLhdnVerificationUrl();
    if (!verifyUrl) return '';
    return `https://api.qrserver.com/v1/create-qr-code/?size=96x96&data=${encodeURIComponent(verifyUrl)}`;
  }

  /** LHDN MyInvois verification portal URL (https://myinvois.hasil.gov.my/{uuid}/share/{longId}) */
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

  goToFullPaymentForm(): void {
    this.showQuickPayment.set(false);
    const inv = this.invoice!;
    const outstanding = Math.max(0, inv.outstandingAmount ?? ((inv.grandTotal ?? 0) - (inv.amountPaid ?? 0)));
    this.router.navigate(['/accounting/payments/new'], {
      queryParams: {
        partyType: 'Customer',
        partyId: inv.customerId,
        againstInvoiceType: 'SalesInvoice',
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
      next: (result) => {
        this.invoice = result;
        this.loadLinkedPayments(id);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
    });
  }

  private loadLinkedPayments(invoiceId: string): void {
    this.service.getPayments(invoiceId).subscribe({
      next: (payments: any) => this.linkedPayments.set(payments ?? []),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
    });
  }

  getTotalPaid(): number {
    return this.linkedPayments().reduce((sum, p) => sum + (p.paidAmount ?? 0), 0);
  }

  deleteInvoice(): void {
    this.confirmation.warn('::DeleteConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.service.delete(this.invoice!.id!).subscribe({
        next: () => this.router.navigate(['/sales/invoices']),
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    });
  }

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

  /** Whether the entry has an active (non-expired) early payment discount. */
  hasActiveDiscount(entry: any): boolean {
    if (!entry.discountType || entry.discountPercentage <= 0 || entry.outstanding <= 0.01) return false;
    if (!entry.discountValidTill) return true; // No expiry = always available
    const today = new Date();
    today.setHours(0, 0, 0, 0);
    const validTill = new Date(entry.discountValidTill);
    validTill.setHours(0, 0, 0, 0);
    return today <= validTill;
  }

  /** Whether the entry's discount has expired (had a discount but window passed). */
  isDiscountExpired(entry: any): boolean {
    if (!entry.discountValidTill) return false;
    const today = new Date();
    today.setHours(0, 0, 0, 0);
    const validTill = new Date(entry.discountValidTill);
    validTill.setHours(0, 0, 0, 0);
    return today > validTill;
  }

  /** Calculate the discount saving for a single payment term entry. */
  getDiscountSaving(entry: any): number {
    if (!entry.discountType || entry.discountPercentage <= 0) return 0;
    if (entry.discountType === 'Percentage') {
      return entry.paymentAmount * entry.discountPercentage / 100;
    }
    return entry.discountPercentage; // Fixed amount discount
  }

  /** Total savings available across all payment schedule entries with active discounts. */
  getTotalDiscountSavings(): number {
    return this.paymentSchedule()
      .filter(e => this.hasActiveDiscount(e))
      .reduce((sum, e) => sum + this.getDiscountSaving(e), 0);
  }

  // --- Send Email Dialog ---
  showEmailDialog = false;
  emailRecipient = '';
  emailCc = '';
  emailAttachPdf = true;
  emailSending = false;
  emailPreview = signal<{ subject?: string; body?: string } | null>(null);
  loadingEmailPreview = signal(false);

  // Inline Sales Team editor state (ERPNext post-submit commission adjustment)
  editingSalesTeam = signal(false);
  savingSalesTeam = signal(false);
  salesPersons = signal<Array<{ id?: string; name?: string }>>([]);
  salesTeamDraft = signal<Array<{ salesPersonId: string; allocatedPercentage: number; commissionRate: number | null }>>([]);

  openEditSalesTeam(): void {
    const existing = (this.invoice?.salesTeam ?? []).map(r => ({
      salesPersonId: r.salesPersonId ?? '',
      allocatedPercentage: r.allocatedPercentage ?? 0,
      commissionRate: r.commissionRate ?? null,
    }));
    this.salesTeamDraft.set(existing.length > 0 ? existing : [{ salesPersonId: '', allocatedPercentage: 100, commissionRate: null }]);
    if (this.salesPersons().length === 0) {
      this.salesPersonService.getList({ maxResultCount: 200 }).subscribe({
        next: res => this.salesPersons.set(res.items ?? []),
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
      });
    }
    this.editingSalesTeam.set(true);
  }

  cancelEditSalesTeam(): void {
    this.editingSalesTeam.set(false);
  }

  addSalesTeamDraftRow(): void {
    this.salesTeamDraft.update(rows => [...rows, { salesPersonId: '', allocatedPercentage: 0, commissionRate: null }]);
  }

  removeSalesTeamDraftRow(index: number): void {
    this.salesTeamDraft.update(rows => rows.filter((_, i) => i !== index));
  }

  salesTeamDraftTotal(): number {
    return Math.round(this.salesTeamDraft().reduce((sum, r) => sum + (Number(r.allocatedPercentage) || 0), 0) * 100) / 100;
  }

  saveSalesTeam(): void {
    if (!this.invoice?.id) return;
    const validRows = this.salesTeamDraft().filter(r => r.salesPersonId);
    // Per ERPNext PR #67436: refuse negative or >100 commission rates and clamp out-of-range values
    const invalidCommissionRow = validRows.find(
      r => r.commissionRate != null && (r.commissionRate < 0 || r.commissionRate > 100),
    );
    if (invalidCommissionRow) {
      invalidCommissionRow.commissionRate = invalidCommissionRow.commissionRate! < 0 ? 0 : 100;
      this.toaster.warn('::CommissionRateMustBeBetween0And100');
      return;
    }
    if (validRows.length > 0 && Math.abs(this.salesTeamDraftTotal() - 100) > 0.01) {
      this.toaster.warn('::SalesTeamMustEqual100');
      return;
    }
    this.savingSalesTeam.set(true);
    this.service.updateSalesTeam(this.invoice.id, validRows).subscribe({
      next: updated => {
        this.invoice = updated;
        this.savingSalesTeam.set(false);
        this.editingSalesTeam.set(false);
        this.toaster.success('::SuccessfullyUpdated');
      },
      error: (err: any) => {
        this.savingSalesTeam.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  openSendEmailDialog(): void {
    // Pre-fill with customer email
    this.emailRecipient = (this.invoice as any)?.customerEmail || '';
    this.emailCc = '';
    this.emailAttachPdf = true;
    this.showEmailDialog = true;
    this.loadEmailPreview();
  }

  loadEmailPreview(): void {
    if (!this.invoice) return;
    this.loadingEmailPreview.set(true);
    this.documentEmailService.previewEmail({
      documentType: 'SalesInvoice',
      variables: {
        invoice_no: this.invoice.invoiceNumber ?? '',
        customer: this.invoice.customerName ?? '',
        amount: String(this.invoice.grandTotal ?? 0),
      },
    }).subscribe({
      next: (res) => {
        this.emailPreview.set(res ?? null);
        this.loadingEmailPreview.set(false);
      },
      error: (err: any) => {
        this.emailPreview.set(null);
        this.loadingEmailPreview.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData'));
      },
    });
  }

  sendEmail(): void {
    if (!this.emailRecipient) {
      this.toaster.warn('::PleaseEnterRecipientEmail');
      return;
    }
    this.emailSending = true;
    const payload = {
      invoiceId: this.invoice!.id,
      recipientEmail: this.emailRecipient,
      ccEmails: this.emailCc ? this.emailCc.split(',').map((e: string) => e.trim()) : null,
      attachPdf: this.emailAttachPdf,
    };
    this.documentEmailService.sendSalesInvoiceEmail(payload as any).subscribe({
      next: () => {
        this.toaster.success('::SuccessfullySent');
        this.showEmailDialog = false;
        this.emailSending = false;
      },
      error: (err: any) => {
        this.toaster.error(extractAbpErrorMessage(err, '::FailedToSendEmail'));
        this.emailSending = false;
      },
    });
  }

  cancelEmailDialog(): void {
    this.showEmailDialog = false;
  }

  hasGrossProfitData(): boolean {
    return (this.invoice?.items ?? []).some((i: any) => i.valuationRate > 0);
  }

  getItemMarginPct(item: any): number {
    if (!item.unitPrice || item.unitPrice <= 0) return 0;
    return ((item.unitPrice - (item.valuationRate ?? 0)) / item.unitPrice) * 100;
  }

  getTotalGrossProfit(): number {
    return (this.invoice?.items ?? []).reduce((sum: number, i: any) =>
      sum + ((i.unitPrice ?? 0) - (i.valuationRate ?? 0)) * (i.quantity ?? 0), 0);
  }

  getOverallMarginPct(): number {
    const net = this.invoice?.netTotal ?? 0;
    if (net <= 0) return 0;
    return (this.getTotalGrossProfit() / net) * 100;
  }
}
