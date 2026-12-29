import { Component, inject, OnDestroy, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ActivatedRoute, Router } from '@angular/router';
import { CompanyService } from '../../proxy/core/company.service';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import type { Observable, Subscription } from 'rxjs';
import { LoadingOverlayComponent } from '../../shared/components/loading-overlay/loading-overlay.component';
import { DocumentWorkflowComponent, WorkflowAction } from '../../shared/components/document-workflow/document-workflow.component';
import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { DraftLinkGuardComponent } from '../../shared/components/draft-link-guard/draft-link-guard.component';
import { DeliveryNotePrintLayoutComponent } from '../../shared/components/dn-print-layout/dn-print-layout.component';
import { DeliveryNoteService } from '../../proxy/sales/delivery-note.service';
import { DocumentConversionService } from '../../proxy/sales/document-conversion.service';
import { DocumentEmailService } from '../../proxy/sales/document-email.service';
import { FormsModule } from '@angular/forms';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { VoucherLedgerComponent } from '../../shared/components/voucher-ledger/voucher-ledger.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';
import { CompanyCurrencyPipe } from '../../shared/pipes/company-currency.pipe';
import { SalesTeamCardComponent } from '../../shared/components/sales-team-card/sales-team-card.component';
import { DocumentPrintService } from '../../proxy/core/document-print.service';
import { downloadPdfFromResult } from '../../shared/utils/pdf-download.util';
import type { DeliveryNoteDto, DeliveryNoteItemDto, SalesTeamAllocationInputDto } from '../../proxy/sales/models';
import { extractAbpErrorMessage, extractAbpErrorOrNull } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-delivery-note-detail',
  standalone: true,
  imports: [
    CommonModule, DocumentWorkflowComponent, LoadingOverlayComponent, StatusBadgeComponent, PageModule, LocalizationPipe, BreadcrumbComponent, ActivityLogComponent, DraftLinkGuardComponent, DeliveryNotePrintLayoutComponent, VoucherLedgerComponent, DocumentConnectionsComponent, CompanyCurrencyPipe, FormsModule, SalesTeamCardComponent],
  templateUrl: './delivery-note-detail.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./delivery-note-detail.component.scss'],
})
export class DeliveryNoteDetailComponent implements OnInit, OnDestroy {
  private loadSub?: Subscription;
  private routeSub?: Subscription;
  private route = inject(ActivatedRoute);
  private service = inject(DeliveryNoteService);
  private conversionService = inject(DocumentConversionService);
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);
  private router = inject(Router);
  private companyService = inject(CompanyService);
  private documentEmailService = inject(DocumentEmailService);
  private documentPrintService = inject(DocumentPrintService);

  deliveryNote: DeliveryNoteDto | null = null;
  itemColumns = ['description', 'quantity', 'uom'];

  // Print layout data
  companyName = '';
  companyTin = '';
  companySst = '';
  companyAddress = '';
  warehouseName = '';

  // Draft Link Guard state
  showDraftGuard = signal(false);
  private pendingConversionAction: (() => void) | null = null;
  savingSalesTeam = signal(false);
  editingSalesTeam = signal(false);

  onSaveSalesTeam(rows: SalesTeamAllocationInputDto[]): void {
    if (!this.deliveryNote?.id) return;
    this.savingSalesTeam.set(true);
    this.service.updateSalesTeam(this.deliveryNote.id, rows).subscribe({
      next: updated => {
        this.deliveryNote = updated;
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

  /**
   * Returns true when a Draft Delivery Note has at least one unpacked non-bundle item or packed
   * component row per ERPNext PR #71854 (reads each row's own isProductBundle flag rather than
   * querying active Product Bundle masters, so a fully packed bundle hides the Packing Slip button).
   */
  hasUnpackedItems(): boolean {
    if (!this.deliveryNote) return false;
    const items = (this.deliveryNote.items ?? []) as (DeliveryNoteItemDto & { isProductBundle?: boolean })[];
    const packedItems = ((this.deliveryNote as DeliveryNoteDto & { packedItems?: DeliveryNoteItemDto[] }).packedItems ?? []);
    if (items.length === 0 && packedItems.length === 0) {
      return true;
    }
    const rowsToPack = [
      ...items.filter(item => !item.isProductBundle),
      ...packedItems,
    ];
    return rowsToPack.some(row => !row.isClosed && (row.packedQty ?? 0) < (row.quantity ?? 0));
  }

  get workflowActions(): WorkflowAction[] {
    if (!this.deliveryNote) return [];
    const actions: WorkflowAction[] = [];
    switch (this.deliveryNote.status) {
      case 'Draft':
        actions.push({ name: 'submit', label: '::Submit', icon: 'paper-plane', color: 'primary' });
        if (this.hasUnpackedItems()) {
          actions.push({ name: 'packing_slip', label: '::PackingSlip', icon: 'box', color: 'info' });
        }
        break;
      case 'Submitted':
        // Per ERPNext PR #72569: promote Make Invoice as primary on Submitted non-return Delivery Notes
        if (!this.deliveryNote.isReturn) {
          actions.push({ name: 'invoice', label: '::MakeInvoice', icon: 'file-invoice', color: 'primary' });
          actions.push({ name: 'delivery_trip', label: '::NewDeliveryTrip', icon: 'route', color: 'info' });
          actions.push({ name: 'installation_note', label: '::InstallationNote', icon: 'screwdriver-wrench', color: 'info' });
          actions.push({ name: 'return', label: '::CreateReturn', icon: 'rotate-left', color: 'warning' });
        } else {
          actions.push({ name: 'invoice', label: '::MakeInvoice', icon: 'file-invoice', color: 'info' });
        }
        actions.push({ name: 'sendEmail', label: '::SendEmail', icon: 'envelope', color: 'secondary' });
        actions.push({ name: 'cancel', label: '::Cancel', icon: 'ban', color: 'danger' });
        break;
      case 'Cancelled':
        actions.push({ name: 'amend', label: '::Amend', icon: 'file-circle-plus', color: 'success' });
        break;
    }
    return actions;
  }

  ngOnInit(): void {
    if (this.route.paramMap) {
      this.routeSub = this.route.paramMap.subscribe(params => {
        const id = params.get('id');
        if (id) this.loadDeliveryNote(id);
      });
    } else {
      const id = this.route.snapshot?.paramMap?.get('id');
      if (id) this.loadDeliveryNote(id);
    }
  }

  ngOnDestroy(): void {
    this.routeSub?.unsubscribe();
    this.loadSub?.unsubscribe();
  }

  private loadDeliveryNote(id: string): void {
    // Never leave the previous document, or a late response for it, under the new URL
    this.loadSub?.unsubscribe();
    this.deliveryNote = null;
    this.loadSub = this.service.get(id).subscribe({
      next: (result) => {
        this.deliveryNote = result;
        this.loadCompanyData(result.companyId);
      },
      error: (err: any) => this.handleError(err),
    });
  }

  printDeliveryNote(): void {
    window.print();
  }

  downloadPdf(): void {
    if (!this.deliveryNote?.id) return;
    this.documentPrintService.getDeliveryNotePrint(this.deliveryNote.id).subscribe({
      next: (result) => {
        if (!downloadPdfFromResult(result, 'delivery-note.pdf')) {
          this.toaster.error('::OperationFailed');
        }
      },
      error: (err: any) => this.toaster.error(
        extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  private loadCompanyData(companyId: string | undefined): void {
    if (!companyId) return;
    this.companyService.get(companyId).subscribe({
      next: (company) => {
        this.companyName = company.name || '';
        this.companyTin = company.taxId || '';
        this.companySst = company.sstRegistrationNumber || '';
        this.companyAddress = company.address || '';
      },
      error: (err: any) => this.handleError(err),
    });
  }

  onWorkflowAction(action: string): void {
    const id = this.deliveryNote!.id!;
    switch (action) {
      case 'submit':
        this.runAction(this.service.submit(id), '::SuccessfullySubmitted', '::SubmitFailed');
        break;
      case 'invoice':
        this.pendingConversionAction = () => {
          this.conversionService.convertDeliveryNoteToSalesInvoice(id).subscribe({
            next: (inv) => this.router.navigate(['/sales/invoices', inv.id]),
            error: (err) => {
              // Show the specific reason from backend (e.g., "fully invoiced or returned")
              const reason = extractAbpErrorOrNull(err);
              this.toaster.error(reason || '::ConversionFailed');
            },
          });
        };
        this.showDraftGuard.set(true);
        break;
      case 'cancel':
        this.confirmation.warn('::CancelConfirmation', '::AreYouSure').subscribe((status) => {
          if (status === Confirmation.Status.confirm) {
            this.runAction(this.service.cancel(id), '::SuccessfullyCancelled', '::CancelFailed');
          }
        });
        break;
      case 'packing_slip':
        this.router.navigate(['/sales/packing-slips/new'], {
          queryParams: { deliveryNoteId: id }
        });
        break;
      case 'delivery_trip':
        // Per ERPNext PRs #65468 & #65580: create Delivery Trip in the Delivery Note's company
        this.router.navigate(['/inventory/delivery-trips/new'], {
          queryParams: { deliveryNoteId: id, companyId: this.deliveryNote?.companyId }
        });
        break;
      case 'installation_note':
        this.router.navigate(['/sales/installation-notes/new'], {
          queryParams: { deliveryNoteId: id }
        });
        break;
      case 'return':
        this.confirmation.warn('::ReturnConfirmation', '::AreYouSure').subscribe((status) => {
          if (status === Confirmation.Status.confirm) {
            this.conversionService.makeDeliveryNoteReturn(id).subscribe({
              next: (ret) => {
                this.toaster.success('::ReturnCreated');
                this.router.navigate(['/sales/delivery-notes', ret.id]);
              },
              error: (err: any) => {
                const reason = extractAbpErrorOrNull(err);
                this.toaster.error(reason || '::OperationFailed');
              }
            });
          }
        });
        break;
      case 'amend':
        this.service.amend(id).subscribe({
          next: (amended) => this.router.navigate(['/sales/delivery-notes', amended.id]),
          error: (err: any) => this.handleError(err),
        });
        break;
      case 'sendEmail':
        this.openSendEmailDialog();
        break;
    }
  }

  // --- Send Email Dialog ---
  showEmailDialog = false;
  emailRecipient = '';
  emailCc = '';
  emailAttachPdf = true;
  emailSending = false;

  openSendEmailDialog(): void {
    this.emailRecipient = '';
    this.emailCc = '';
    this.emailAttachPdf = true;
    this.showEmailDialog = true;
  }

  sendEmail(): void {
    if (!this.emailRecipient) {
      this.toaster.warn('::PleaseEnterRecipientEmail');
      return;
    }
    this.emailSending = true;
    const payload = {
      documentId: this.deliveryNote!.id,
      recipientEmail: this.emailRecipient,
      ccEmails: this.emailCc ? this.emailCc.split(',').map((e: string) => e.trim()) : null,
      attachPdf: this.emailAttachPdf,
    };
    this.documentEmailService.sendDeliveryNoteEmail(payload as any).subscribe({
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
    this.service.get(this.deliveryNote!.id!).subscribe({
      next: (result) => { this.deliveryNote = result; },
      error: (err: any) => this.handleError(err),
    });
  }

  private handleError(err: any): void {
    const reason = extractAbpErrorOrNull(err);
    this.toaster.error(reason || '::OperationFailed');
  }

  onDraftGuardProceed(): void {
    this.showDraftGuard.set(false);
    if (this.pendingConversionAction) {
      this.pendingConversionAction();
      this.pendingConversionAction = null;
    }
  }

  onDraftGuardCancelled(): void {
    this.showDraftGuard.set(false);
    this.pendingConversionAction = null;
  }

  getRowBillingState(row: DeliveryNoteItemDto): 'billed' | 'returned' | 'completed' | 'partial' | 'pending' {
    const qty = Math.abs(row.quantity ?? 0);
    const billed = Math.abs(row.billedQty ?? 0);
    const settled = Math.abs(row.settledQty ?? 0);
    const returned = Math.abs(row.returnedQty ?? 0);

    if (this.deliveryNote?.isReturn) {
      if (qty > 0 && billed + settled >= qty) {
        return settled >= qty ? 'completed' : 'billed';
      }
      return billed + settled > 0 ? 'partial' : 'pending';
    }

    if (qty > 0 && billed >= qty) return 'billed';
    if (qty > 0 && returned >= qty) return 'returned';
    if (qty > 0 && billed + returned >= qty) return 'completed';
    return billed > 0 ? 'partial' : 'pending';
  }
}
