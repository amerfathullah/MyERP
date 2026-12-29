import { Component, inject, OnDestroy, OnInit, signal, computed, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { CompanyService } from '../../proxy/core/company.service';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { DocumentWorkflowComponent, WorkflowAction } from '../../shared/components/document-workflow/document-workflow.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';
import { VoucherLedgerComponent } from '../../shared/components/voucher-ledger/voucher-ledger.component';
import { PaymentEntryPrintLayoutComponent } from '../../shared/components/pe-print-layout/pe-print-layout.component';
import { PaymentEntryService } from '../../proxy/accounting/payment-entry.service';
import { PaymentReconciliationService } from '../../proxy/accounting/payment-reconciliation.service';
import type { PaymentEntryDto, LinkedAllocationDto, UnreconcileDto } from '../../proxy/accounting/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { Subscription } from 'rxjs';
import { ShortIdPipe } from '../../shared/pipes/short-id.pipe';

@Component({
  selector: 'app-payment-entry-detail',
  standalone: true,
  imports: [ShortIdPipe, CommonModule, PageModule, LocalizationPipe, StatusBadgeComponent, BreadcrumbComponent, DocumentWorkflowComponent, ActivityLogComponent, DocumentConnectionsComponent, VoucherLedgerComponent, RouterLink, PaymentEntryPrintLayoutComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <app-breadcrumb />
    <abp-page [title]="entry()?.paymentNumber || ('::PaymentEntry' | abpLocalization)">
      @if (!entry()) {
        <div class="text-center py-5"><i class="fa fa-spinner fa-spin fa-2x"></i></div>
      } @else {
        <div class="d-flex justify-content-between align-items-center mb-2">
          <div></div>
          @if (entry()!.status === 'Draft') {
            <div class="btn-group btn-group-sm">
              <a class="btn btn-outline-primary" [routerLink]="['/accounting/payments', entry()!.id, 'edit']">
                <i class="fa fa-edit me-1"></i>{{ '::Edit' | abpLocalization }}
              </a>
              <button class="btn btn-outline-danger" (click)="deleteEntry()">
                <i class="fa fa-trash me-1"></i>{{ '::Delete' | abpLocalization }}
              </button>
            </div>
          }
          @if (entry()!.status === 'Posted') {
            <div class="btn-group btn-group-sm">
              @if (linkedAllocations().length > 0) {
                <button class="btn btn-outline-warning" (click)="openUnreconcileModal()">
                  <i class="fa fa-undo me-1"></i>{{ '::Unreconcile' | abpLocalization }}
                </button>
              }
              <button class="btn btn-outline-secondary" (click)="printReceipt()">
                <i class="fa fa-print me-1"></i>{{ '::Print' | abpLocalization }}
              </button>
            </div>
          }
        </div>
        <app-document-workflow [actions]="workflowActions" (actionClicked)="onAction($event)" />

        <div class="row mb-4">
          <div class="col-md-6">
            <div class="card">
              <div class="card-header"><h6 class="card-title mb-0">{{ '::PaymentDetails' | abpLocalization }}</h6></div>
              <div class="card-body">
                <table class="table table-borderless mb-0">
                  <tr><td class="text-muted" style="width:40%">{{ '::PaymentNumber' | abpLocalization }}</td><td class="fw-bold">{{ entry()!.paymentNumber }}</td></tr>
                  <tr><td class="text-muted">{{ '::Status' | abpLocalization }}</td><td><app-status-badge [status]="entry()!.status!" /></td></tr>
                  <tr><td class="text-muted">{{ '::PaymentType' | abpLocalization }}</td><td>
                    <span class="badge" [class.bg-success]="entry()!.paymentType === 'Receive'" [class.bg-primary]="entry()!.paymentType === 'Pay'" [class.bg-info]="entry()!.paymentType === 'InternalTransfer'">
                      {{ entry()!.paymentType }}
                    </span>
                  </td></tr>
                  <tr><td class="text-muted">{{ '::PostingDate' | abpLocalization }}</td><td>{{ entry()!.postingDate | date:'dd/MM/yyyy' }}</td></tr>
                </table>
              </div>
            </div>
          </div>
          <div class="col-md-6">
            <div class="card">
              <div class="card-header"><h6 class="card-title mb-0">{{ '::Amount' | abpLocalization }}</h6></div>
              <div class="card-body">
                <div class="text-center">
                  <div class="text-muted small">{{ '::PaidAmount' | abpLocalization }}</div>
                  <div class="fs-2 fw-bold text-primary">
                    {{ entry()!.currencyCode }} {{ entry()!.paidAmount | number:'1.2-2' }}
                  </div>
                </div>
                <hr />
                <table class="table table-borderless table-sm mb-0">
                  <tr><td class="text-muted">{{ '::ReceivedAmount' | abpLocalization }}</td><td>{{ entry()!.receivedAmount | number:'1.2-2' }}</td></tr>
                  @if (taxes().length > 0) {
                    <tr><td class="text-muted">{{ '::PaidAmountAfterTax' | abpLocalization }}</td><td class="fw-bold">{{ entry()!.paidAmountAfterTax | number:'1.2-2' }}</td></tr>
                    <tr><td class="text-muted">{{ '::ReceivedAmountAfterTax' | abpLocalization }}</td><td class="fw-bold">{{ entry()!.receivedAmountAfterTax | number:'1.2-2' }}</td></tr>
                  }
                  <tr><td class="text-muted">{{ '::ModeOfPayment' | abpLocalization }}</td><td>{{ entry()!.modeOfPayment || '-' }}</td></tr>
                  <tr><td class="text-muted">{{ '::ReferenceNumber' | abpLocalization }}</td><td>{{ entry()!.referenceNumber || '-' }}</td></tr>
                </table>
              </div>
            </div>
          </div>
        </div>

        <!-- References Table (if present) -->
        @if (references().length > 0) {
          <div class="card mb-4">
            <div class="card-header"><h6 class="card-title mb-0"><i class="fa fa-link me-2"></i>{{ '::References' | abpLocalization }}</h6></div>
            <div class="card-body p-0">
              <table class="table table-hover mb-0">
                <thead class="table-light">
                  <tr>
                    <th>{{ '::ReferenceType' | abpLocalization }}</th>
                    <th>{{ '::ReferenceNumber' | abpLocalization }}</th>
                    <th class="text-end">{{ '::TotalAmount' | abpLocalization }}</th>
                    <th class="text-end">{{ '::Outstanding' | abpLocalization }}</th>
                    <th class="text-end">{{ '::AllocatedAmount' | abpLocalization }}</th>
                  </tr>
                </thead>
                <tbody>
                  @for (ref of references(); track $index) {
                    <tr>
                      <td><span class="badge bg-info-subtle text-info">{{ ref.referenceType }}</span></td>
                      <td>
                        @if (getRefRoute(ref)) {
                          <a [routerLink]="getRefRoute(ref)" class="text-primary">{{ ref.referenceNumber || (ref.referenceId | shortId) }}</a>
                        } @else {
                          {{ ref.referenceNumber || (ref.referenceId | shortId) }}
                        }
                      </td>
                      <td class="text-end">{{ ref.totalAmount | number:'1.2-2' }}</td>
                      <td class="text-end">{{ ref.outstandingAmount | number:'1.2-2' }}</td>
                      <td class="text-end fw-bold">{{ ref.allocatedAmount | number:'1.2-2' }}</td>
                    </tr>
                  }
                </tbody>
              </table>
            </div>
          </div>
        }

        <!-- Taxes Table (if present) -->
        @if (taxes().length > 0) {
          <div class="card mb-4">
            <div class="card-header"><h6 class="card-title mb-0"><i class="fa fa-percent me-2"></i>{{ '::Taxes' | abpLocalization }}</h6></div>
            <div class="card-body p-0">
              <table class="table table-hover mb-0">
                <thead class="table-light">
                  <tr>
                    <th>{{ '::Description' | abpLocalization }}</th>
                    <th>{{ '::ChargeType' | abpLocalization }}</th>
                    <th class="text-end">{{ '::Rate' | abpLocalization }}</th>
                    <th class="text-end">{{ '::TaxAmount' | abpLocalization }}</th>
                    <th class="text-center">{{ '::Included' | abpLocalization }}</th>
                  </tr>
                </thead>
                <tbody>
                  @for (tax of taxes(); track $index) {
                    <tr>
                      <td>{{ tax.description || '-' }}</td>
                      <td><span class="badge bg-secondary">{{ tax.chargeType }}</span></td>
                      <td class="text-end">{{ tax.rate | number:'1.2-2' }}%</td>
                      <td class="text-end fw-bold">{{ tax.taxAmount | number:'1.2-2' }}</td>
                      <td class="text-center">
                        @if (tax.includedInPaidAmount) {
                          <i class="fa fa-check text-success"></i>
                        } @else {
                          <i class="fa fa-minus text-muted"></i>
                        }
                      </td>
                    </tr>
                  }
                </tbody>
                <tfoot>
                  <tr class="table-light">
                    <td colspan="3" class="text-end fw-bold">{{ '::Total' | abpLocalization }}</td>
                    <td class="text-end fw-bold">{{ totalTaxes() | number:'1.2-2' }}</td>
                    <td></td>
                  </tr>
                </tfoot>
              </table>
            </div>
          </div>
        }

        <app-document-connections documentType="PaymentEntry" [documentId]="entry()!.id!" />

        <app-activity-log documentType="PaymentEntry" [documentId]="entry()!.id!" />

        <!-- Ledger Views (GL entries for posted payments) -->
        @if (entry()!.status === 'Posted') {
          <app-voucher-ledger
            [voucherType]="'PaymentEntry'"
            [voucherId]="entry()!.id!"
            [showAccounting]="true" />
        }

        <!-- Print Layout (hidden on screen, rendered on print) -->
        <app-pe-print-layout
          [payment]="entry()"
          [companyName]="companyData().name"
          [companyTin]="companyData().tin"
          [companySst]="companyData().sst"
          [companyAddress]="companyData().address"
          [companyPhone]="companyData().phone"
          [partyAddress]="''"
          [modeOfPayment]="entry()!.modeOfPayment || ''"
          [paidFromAccountName]="''"
          [paidToAccountName]="''"
          [againstInvoiceNumber]="''"
          [amountInWords]="''"
        />

        <!-- Unreconcile Dialog Modal -->
        @if (showUnreconcileModal()) {
          <div class="modal fade show d-block" tabindex="-1" style="background: rgba(0,0,0,0.5)">
            <div class="modal-dialog modal-lg modal-dialog-centered">
              <div class="modal-content">
                <div class="modal-header">
                  <h5 class="modal-title"><i class="fa fa-undo me-2"></i>{{ '::Unreconcile' | abpLocalization }}</h5>
                  <button type="button" class="btn-close" (click)="closeUnreconcileModal()"></button>
                </div>
                <div class="modal-body">
                  <p class="text-muted small">
                    {{ '::SelectAllocationsToUnreconcile' | abpLocalization }}
                  </p>
                  <div class="table-responsive">
                    <table class="table table-sm table-hover mb-0">
                      <thead class="table-light">
                        <tr>
                          <th style="width: 40px">
                            <input type="checkbox" class="form-check-input" [checked]="allAllocationsSelected" (change)="toggleSelectAllAllocations($event)" />
                          </th>
                          <th>{{ '::VoucherType' | abpLocalization }}</th>
                          <th>{{ '::VoucherNo' | abpLocalization }}</th>
                          <th>{{ '::PostingDate' | abpLocalization }}</th>
                          <th class="text-end">{{ '::AllocatedAmount' | abpLocalization }}</th>
                        </tr>
                      </thead>
                      <tbody>
                        @for (alloc of linkedAllocations(); track $index) {
                          <tr>
                            <td>
                              <input type="checkbox" class="form-check-input" [checked]="alloc.selected" (change)="toggleAllocation(alloc)" />
                            </td>
                            <td><span class="badge bg-secondary">{{ alloc.invoiceVoucherType }}</span></td>
                            <td>{{ alloc.invoiceVoucherNumber || (alloc.invoiceVoucherId | shortId) }}</td>
                            <td>{{ alloc.invoiceDate | date:'dd/MM/yyyy' }}</td>
                            <td class="text-end fw-bold">{{ alloc.accountCurrency }} {{ alloc.allocatedAmount | number:'1.2-2' }}</td>
                          </tr>
                        }
                      </tbody>
                    </table>
                  </div>
                </div>
                <div class="modal-footer">
                  <button type="button" class="btn btn-secondary" (click)="closeUnreconcileModal()">{{ '::Cancel' | abpLocalization }}</button>
                  <button type="button" class="btn btn-warning" [disabled]="selectedAllocationsCount === 0 || unreconciling()" (click)="confirmUnreconcile()">
                    @if (unreconciling()) {
                      <i class="fa fa-spinner fa-spin me-1"></i>
                    }
                    {{ '::Unreconcile' | abpLocalization }} ({{ selectedAllocationsCount }})
                  </button>
                </div>
              </div>
            </div>
          </div>
        }
      }
    </abp-page>
  `
})
export class PaymentEntryDetailComponent implements OnInit, OnDestroy {
  private routeSub?: Subscription;
  /** Requests for the document on screen. Dropped when the URL moves to another one. */
  private loadSub = new Subscription();
  private route = inject(ActivatedRoute);
  private router = inject(Router);
  private paymentEntryService = inject(PaymentEntryService);
  private paymentReconciliationService = inject(PaymentReconciliationService);
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);
  private companyService = inject(CompanyService);

  entry = signal<PaymentEntryDto | null>(null);
  references = signal<any[]>([]);
  taxes = signal<any[]>([]);
  linkedAllocations = signal<(LinkedAllocationDto & { selected?: boolean })[]>([]);
  showUnreconcileModal = signal(false);
  unreconciling = signal(false);
  companyData = signal<{ name: string; tin: string; sst: string; address: string; phone: string }>({ name: '', tin: '', sst: '', address: '', phone: '' });
  totalTaxes = computed(() => this.taxes().reduce((sum: number, t: any) => sum + (t.taxAmount ?? 0), 0));

  get allAllocationsSelected(): boolean {
    return this.linkedAllocations().length > 0 && this.linkedAllocations().every(a => a.selected);
  }

  get selectedAllocationsCount(): number {
    return this.linkedAllocations().filter(a => a.selected).length;
  }

  toggleSelectAllAllocations(event: Event): void {
    const target = event.target as HTMLInputElement;
    const checked = target.checked;
    this.linkedAllocations.update(list => list.map(a => ({ ...a, selected: checked })));
  }

  toggleAllocation(alloc: LinkedAllocationDto & { selected?: boolean }): void {
    this.linkedAllocations.update(list =>
      list.map(a => (a === alloc ? { ...a, selected: !a.selected } : a))
    );
  }

  openUnreconcileModal(): void {
    this.showUnreconcileModal.set(true);
  }

  closeUnreconcileModal(): void {
    this.showUnreconcileModal.set(false);
  }

  confirmUnreconcile(): void {
    const selected = this.linkedAllocations().filter(a => a.selected);
    if (selected.length === 0) return;

    this.unreconciling.set(true);
    const inputs: UnreconcileDto[] = selected.map(a => ({
      paymentVoucherType: 'PaymentEntry',
      paymentVoucherId: this.entry()!.id,
      invoiceVoucherType: a.invoiceVoucherType || '',
      invoiceVoucherId: a.invoiceVoucherId || '',
    }));

    this.paymentReconciliationService.unreconcileAllocations(inputs).subscribe({
      next: () => {
        this.toaster.success('::SuccessfullyUnreconciled');
        this.unreconciling.set(false);
        this.closeUnreconcileModal();
        this.reload();
      },
      error: (err: any) => {
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
        this.unreconciling.set(false);
      }
    });
  }

  private fetchLinkedAllocations(id: string): void {
    this.loadSub.add(this.paymentReconciliationService.getLinkedAllocations('PaymentEntry', id).subscribe({
      next: (allocs) => this.linkedAllocations.set((allocs || []).map(a => ({ ...a, selected: true }))),
      error: (err: any) => {
        this.linkedAllocations.set([]);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    }));
  }

  get workflowActions(): WorkflowAction[] {
    const e = this.entry();
    if (!e) return [];
    const actions: WorkflowAction[] = [];
    if (e.status === 'Draft') {
      actions.push({ name: 'submit', label: '::Submit', icon: 'paper-plane', color: 'primary' });
    }
    if (e.status === 'Submitted') {
      actions.push({ name: 'post', label: '::Post', icon: 'check-double', color: 'success' });
    }
    if (e.status === 'Posted') {
      actions.push({ name: 'cancel', label: '::Cancel', icon: 'ban', color: 'danger' });
    }
    if (e.status === 'Cancelled') {
      actions.push({ name: 'amend', label: '::Amend', icon: 'file-circle-plus', color: 'success' });
    }
    return actions;
  }

  ngOnInit(): void {
    // Amend opens the new payment on this same route, which keeps the component.
    this.routeSub = this.route.paramMap.subscribe((params) => {
      this.clearEntry();
      this.loadEntry(params.get('id')!);
    });
  }

  ngOnDestroy(): void {
    this.routeSub?.unsubscribe();
    this.loadSub.unsubscribe();
  }

  private clearEntry(): void {
    this.loadSub.unsubscribe();
    this.loadSub = new Subscription();
    this.entry.set(null);
    this.references.set([]);
    this.taxes.set([]);
    this.linkedAllocations.set([]);
    this.companyData.set({ name: '', tin: '', sst: '', address: '', phone: '' });
    this.showUnreconcileModal.set(false);
  }

  private loadEntry(id: string): void {
    this.loadSub.add(this.paymentEntryService.get(id).subscribe({
      next: (data) => {
        this.entry.set(data);
        this.references.set((data as any).references || []);
        this.taxes.set((data as any).taxes || []);
        if (data.status === 'Posted') {
          this.fetchLinkedAllocations(id);
        } else {
          this.linkedAllocations.set([]);
        }
        if ((data as any).companyId) {
          this.loadCompanyData((data as any).companyId);
        }
      },
      error: (err: any) => this.showError(err),
    }));
  }

  /** Company details for the print layout */
  private loadCompanyData(companyId: string): void {
    this.loadSub.add(this.companyService.get(companyId).subscribe({
      next: (c) => this.companyData.set({ name: c.name || '', tin: c.taxId || '', sst: c.sstRegistrationNumber || '', address: c.address || '', phone: c.phone || '' }),
      error: (err: any) => this.showError(err),
    }));
  }

  private showError(err: any): void {
    this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
  }

  onAction(action: string): void {
    const id = this.entry()!.id;
    switch (action) {
      case 'submit':
        this.paymentEntryService.submit(id).subscribe({ next: () => this.reload(), error: (err: any) => this.showError(err) });
        break;
      case 'post':
        this.paymentEntryService.post(id).subscribe({ next: () => { this.toaster.success('::SuccessfullyPosted'); this.reload(); }, error: (err: any) => this.showError(err) });
        break;
      case 'cancel':
        this.confirmation.warn('::CancelConfirmation', '::AreYouSure').subscribe(s => {
          if (s === Confirmation.Status.confirm) {
            this.paymentEntryService.cancel(id).subscribe({ next: () => this.reload(), error: (err: any) => this.showError(err) });
          }
        });
        break;
      case 'amend':
        this.paymentEntryService.amend(id).subscribe({
          next: (amended: any) => this.router.navigate(['/accounting/payments', amended.id]),
          error: (err: any) => this.showError(err),
        });
        break;
    }
  }

  private reload(): void {
    this.loadEntry(this.route.snapshot.paramMap.get('id')!);
  }

  deleteEntry(): void {
    const id = this.entry()!.id;
    this.confirmation.warn('::DeleteConfirmation', '::AreYouSure').subscribe((status) => {
      if (status !== Confirmation.Status.confirm) return;
      this.paymentEntryService.delete(id).subscribe({
        next: () => this.router.navigate(['/accounting/payments']),
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    });
  }

  printReceipt(): void {
    window.print();
  }

  getRefRoute(ref: any): string[] | null {
    const routeMap: Record<string, string> = {
      'SalesInvoice': '/sales/invoices',
      'PurchaseInvoice': '/purchasing/invoices',
      'SalesOrder': '/sales/orders',
      'PurchaseOrder': '/purchasing/orders',
    };
    const base = routeMap[ref.referenceType];
    if (base && ref.referenceId) return [base, ref.referenceId];
    return null;
  }
}
