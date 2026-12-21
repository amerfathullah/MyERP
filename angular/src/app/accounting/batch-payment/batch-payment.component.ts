import { Component, inject, signal, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe, LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { BatchPaymentService } from '../../proxy/accounting/batch-payment.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';

interface OutstandingInvoice {
  invoiceId?: string;
  invoiceNumber?: string;
  invoiceType?: string;
  partyId?: string;
  issueDate?: string;
  dueDate?: string;
  grandTotal?: number;
  outstanding?: number;
  currencyCode?: string;
  exchangeRate?: number;
  selected?: boolean;
  payAmount?: number;
}

@Component({
  selector: 'app-batch-payment',
  standalone: true,
  imports: [CommonModule, FormsModule, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::BatchPayment' | abpLocalization">
      <!-- Configuration -->
      <div class="card mb-4">
        <div class="card-header">
          <h6 class="card-title mb-0"><i class="fa fa-cogs me-2"></i>{{ '::PaymentConfiguration' | abpLocalization }}</h6>
        </div>
        <div class="card-body">
          <div class="row g-3">
            <div class="col-md-3">
              <label class="form-label">{{ '::PartyType' | abpLocalization }}</label>
              <select class="form-select" [(ngModel)]="partyType" (ngModelChange)="onPartyTypeChange()">
                <option value="Supplier">{{ '::Supplier' | abpLocalization }}</option>
                <option value="Customer">{{ '::Customer' | abpLocalization }}</option>
              </select>
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ '::Party' | abpLocalization }}</label>
              <select class="form-select" [(ngModel)]="selectedPartyId" (ngModelChange)="loadOutstanding()">
                <option value="">{{ '::SelectParty' | abpLocalization }}</option>
                @for (p of parties(); track p.id) { <option [value]="p.id">{{ p.name }}</option> }
              </select>
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ '::PostingDate' | abpLocalization }}</label>
              <input type="date" class="form-control" [(ngModel)]="postingDate" />
            </div>
            <div class="col-md-3">
              <div class="form-check mt-4">
                <input class="form-check-input" type="checkbox" [(ngModel)]="groupByParty" id="groupByParty">
                <label class="form-check-label" for="groupByParty">{{ '::GroupByParty' | abpLocalization }}</label>
              </div>
            </div>
          </div>
        </div>
      </div>

      <!-- Outstanding Invoices -->
      <div class="card mb-4">
        <div class="card-header d-flex justify-content-between align-items-center">
          <h6 class="card-title mb-0"><i class="fa fa-file-invoice me-2"></i>{{ '::OutstandingInvoices' | abpLocalization }}</h6>
          @if (selectedInvoices().length > 0) {
            <span class="badge bg-primary">{{ selectedInvoices().length }} selected — {{ '::Total' | abpLocalization }}: {{ totalPayAmount() | number:'1.2-2' }}</span>
          }
        </div>
        <div class="card-body">
          @if (loading()) {
            <div class="text-center p-4"><i class="fa fa-spinner fa-spin"></i></div>
          } @else if (!selectedPartyId) {
            <div class="text-center text-muted p-4">
              <i class="fa fa-hand-pointer fa-2x mb-2 d-block"></i>
              {{ '::SelectPartyToViewOutstanding' | abpLocalization }}
            </div>
          } @else if (invoices().length === 0) {
            <div class="text-center text-muted p-4">
              <i class="fa fa-check-circle fa-2x mb-2 d-block text-success"></i>
              {{ '::NoOutstandingInvoices' | abpLocalization }}
            </div>
          } @else {
            <table class="table table-hover">
              <thead>
                <tr>
                  <th><input type="checkbox" (change)="toggleAll($event)" /></th>
                  <th>{{ '::InvoiceNumber' | abpLocalization }}</th>
                  <th>{{ '::IssueDate' | abpLocalization }}</th>
                  <th>{{ '::DueDate' | abpLocalization }}</th>
                  <th class="text-end">{{ '::GrandTotal' | abpLocalization }}</th>
                  <th class="text-end">{{ '::Outstanding' | abpLocalization }}</th>
                  <th class="text-end">{{ '::PayAmount' | abpLocalization }}</th>
                </tr>
              </thead>
              <tbody>
                @for (inv of invoices(); track inv.invoiceId) {
                  <tr [class.table-active]="inv.selected">
                    <td><input type="checkbox" [(ngModel)]="inv.selected" (ngModelChange)="updateSelection()" /></td>
                    <td>{{ inv.invoiceNumber }}</td>
                    <td>{{ inv.issueDate | date:'dd/MM/yyyy' }}</td>
                    <td>
                      {{ inv.dueDate | date:'dd/MM/yyyy' }}
                      @if (isOverdue(inv)) { <span class="badge bg-danger ms-1">Overdue</span> }
                    </td>
                    <td class="text-end">{{ inv.grandTotal | number:'1.2-2' }}</td>
                    <td class="text-end">{{ inv.outstanding | number:'1.2-2' }}</td>
                    <td class="text-end" style="width: 150px;">
                      <input type="number" class="form-control form-control-sm text-end"
                        [(ngModel)]="inv.payAmount" [max]="inv.outstanding ?? 0" [min]="0"
                        [disabled]="!inv.selected" (ngModelChange)="updateSelection()" />
                    </td>
                  </tr>
                }
              </tbody>
            </table>
          }
        </div>
      </div>

      <!-- Submit -->
      @if (selectedInvoices().length > 0) {
        <div class="card">
          <div class="card-body">
            <div class="d-flex justify-content-between align-items-center mb-2">
              <div>
                <strong>{{ selectedInvoices().length }}</strong> {{ '::InvoicesSelected' | abpLocalization }},
                {{ '::TotalPayment' | abpLocalization }}: <strong>{{ totalPayAmount() | number:'1.2-2' }} {{ invoices()[0]?.currencyCode }}</strong>
              </div>
              <button class="btn btn-primary btn-lg" (click)="validateAndCreate()" [disabled]="processing()">
                @if (processing()) { <i class="fa fa-spinner fa-spin me-2"></i> }
                <i class="fa fa-paper-plane me-1"></i>{{ '::CreatePaymentEntries' | abpLocalization }}
              </button>
            </div>
            @if (previewResult()) {
              <div class="border rounded p-3 bg-light">
                <div class="d-flex align-items-center gap-3 mb-2">
                  <span class="badge bg-primary fs-6">{{ previewResult()!.paymentEntryCount }} {{ '::PaymentEntries' | abpLocalization }}</span>
                  <span class="badge bg-success fs-6">{{ previewResult()!.totalPayable | number:'1.2-2' }} {{ invoices()[0]?.currencyCode }}</span>
                  <span class="badge bg-info"><i class="fa fa-file-pen me-1"></i>{{ '::CreatedAsDraft' | abpLocalization }}</span>
                </div>
                @if (previewResult()!.excluded && previewResult()!.excluded!.length > 0) {
                  <div class="text-warning small mt-2">
                    <i class="fa fa-triangle-exclamation me-1"></i>
                    <strong>{{ previewResult()!.excluded!.length }}</strong> {{ '::InvoicesExcluded' | abpLocalization }}:
                    @for (ex of previewResult()!.excluded!; track ex.invoiceId) {
                      <span class="ms-2 badge bg-warning text-dark">{{ ex.invoiceNumber || ex.invoiceId }} — {{ ex.reason }}</span>
                    }
                  </div>
                }
              </div>
            }
          </div>
        </div>
      }
    </abp-page>
  `
})
export class BatchPaymentComponent implements OnInit {
  private batchPaymentService = inject(BatchPaymentService);
  private customerService = inject(CustomerService);
  private supplierService = inject(SupplierService);
  private toaster = inject(ToasterService);
  private l = inject(LocalizationService);
  private companyContext = inject(CompanyContextService);

  partyType = 'Supplier';
  selectedPartyId = '';
  postingDate = todayLocalDate();
  groupByParty = true;

  parties = signal<{ id: string; name: string }[]>([]);
  invoices = signal<OutstandingInvoice[]>([]);
  loading = signal(false);
  processing = signal(false);
  previewResult = signal<{ paymentEntryCount?: number; totalPayable?: number; excluded?: { invoiceId?: string; invoiceNumber?: string; reason?: string }[] } | null>(null);

  selectedInvoices = signal<OutstandingInvoice[]>([]);
  totalPayAmount = signal(0);

  ngOnInit() {
    this.loadParties();
  }

  onPartyTypeChange() {
    this.selectedPartyId = '';
    this.invoices.set([]);
    this.loadParties();
  }

  loadParties() {
    if (this.partyType === 'Supplier') {
      this.supplierService.getList({ skipCount: 0, maxResultCount: 200, sorting: '' } as any).subscribe({
        next: (res) => {
          const items = res.items ?? [];
          this.parties.set(items.map((p: any) => ({
            id: p.id,
            name: p.supplierName ?? p.name ?? ''
          })));
        }
      });
    } else {
      this.customerService.getList({ skipCount: 0, maxResultCount: 200, sorting: '' } as any).subscribe({
        next: (res) => {
          const items = res.items ?? [];
          this.parties.set(items.map((p: any) => ({
            id: p.id,
            name: p.customerName ?? p.name ?? ''
          })));
        }
      });
    }
  }

  loadOutstanding() {
    if (!this.selectedPartyId) {
      this.invoices.set([]);
      return;
    }
    this.loading.set(true);
    const companyId = this.companyContext.currentCompanyId();
    this.batchPaymentService.getOutstandingInvoices({
      companyId,
      partyType: this.partyType,
      partyId: this.selectedPartyId
    } as any).subscribe({
      next: (res) => {
        const invoices = (res ?? []).map(inv => ({ ...inv, selected: false, payAmount: inv.outstanding }));
        this.invoices.set(invoices);
        this.loading.set(false);
      },
      error: (err: any) => {
        this.loading.set(false);
        this.toaster.error(this.extractErrorMessage(err, '::OperationFailed'));
      }
    });
  }

  toggleAll(event: any) {
    const checked = event.target.checked;
    this.invoices.update(invs => invs.map(inv => ({ ...inv, selected: checked })));
    this.updateSelection();
  }

  updateSelection() {
    const selected = this.invoices().filter(i => i.selected && (i.payAmount ?? 0) > 0);
    this.selectedInvoices.set(selected);
    this.totalPayAmount.set(selected.reduce((sum, i) => sum + (i.payAmount ?? 0), 0));
  }

  isOverdue(inv: OutstandingInvoice): boolean {
    if (!inv.dueDate) return false;
    return new Date(inv.dueDate) < new Date();
  }

  validateAndCreate() {
    const selected = this.selectedInvoices();
    if (!selected.length) return;

    this.processing.set(true);
    this.previewResult.set(null);

    // Step 1: validate selection via backend partition
    this.batchPaymentService.getPayableInvoices({
      invoiceIds: selected.map(i => i.invoiceId!),
    }).subscribe({
      next: (partition) => {
        this.previewResult.set(partition);
        if (!partition.payable?.length) {
          this.toaster.warn(this.l.instant('::NonePayable'));
          this.processing.set(false);
          return;
        }
        // Step 2: create PEs for payable invoices
        this.createBatchPayment();
      },
      error: (err: any) => {
        // Graceful: if validation fails, log and proceed with creation anyway (advisory)
        console.error('Batch payment pre-validation failed', err);
        this.createBatchPayment();
      }
    });
  }

  createBatchPayment() {
    const selected = this.selectedInvoices();
    if (!selected.length) return;

    this.processing.set(true);
    const companyId = this.companyContext.currentCompanyId();

    // Account IDs are resolved from company defaults by the backend BatchPaymentAppService
    // Frontend passes empty GUIDs — backend uses Company.DefaultBankAccountId/DefaultReceivableAccountId
    this.batchPaymentService.createBatchPayment({
      companyId,
      partyType: this.partyType,
      paymentType: this.partyType === 'Supplier' ? 1 : 0, // Pay=1, Receive=0
      postingDate: this.postingDate,
      groupByParty: this.groupByParty,
      items: selected.map(inv => ({
        partyId: inv.partyId,
        invoiceId: inv.invoiceId,
        invoiceType: inv.invoiceType,
        totalAmount: inv.grandTotal,
        outstanding: inv.outstanding,
        amount: inv.payAmount ?? inv.outstanding,
        exchangeRate: inv.exchangeRate && inv.exchangeRate > 0 ? inv.exchangeRate : 1
      }))
    } as any).subscribe({
      next: (res) => {
        const msg = this.l.instant('::DraftPaymentEntriesCreated', String(res.successCount ?? 0), res.totalAmount?.toFixed(2) ?? '0');
        this.toaster.success(msg);
        this.processing.set(false);
        this.previewResult.set(null);
        this.loadOutstanding();
      },
      error: (err: any) => {
        this.processing.set(false);
        this.toaster.error(this.extractErrorMessage(err, '::OperationFailed'));
      }
    });
  }

  private extractErrorMessage(err: any, fallback: string): string {
    return err?.error?.error?.data?.detail
      || err?.error?.error?.data?.reason
      || err?.error?.error?.message
      || fallback;
  }
}
