import { Component, inject, signal, computed, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterLink } from '@angular/router';
import { FormsModule } from '@angular/forms';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { EInvoiceService } from '../proxy/einvoice/einvoice.service';
import { SalesInvoiceService } from '../proxy/sales/sales-invoice.service';
import { PurchaseInvoiceService } from '../proxy/purchasing/purchase-invoice.service';
import { CompanyContextService } from '../shared/services/company-context.service';
import type { BatchSubmitResultDto } from '../proxy/einvoice/models';
import { firstDayOfMonthLocalDate, todayLocalDate } from '../shared/utils/date-defaults.util';
import { extractAbpErrorMessage } from '../shared/utils/abp-error.util';

@Component({
  selector: 'app-einvoice-batch-submit',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterLink, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::BatchSubmitEInvoice' | abpLocalization">
      <div class="card mb-4">
        <div class="card-header">
          <h6 class="mb-0"><i class="fa fa-paper-plane me-2"></i>{{ '::BatchSubmitToLhdnMyInvois' | abpLocalization }}</h6>
        </div>
        <div class="card-body">
          <div class="row g-3 mb-4">
            <div class="col-md-4">
              <label class="form-label">{{ '::DocumentType' | abpLocalization }}</label>
              <select class="form-select" [(ngModel)]="docType">
                <option value="SalesInvoice">{{ '::SalesInvoice' | abpLocalization }} (01)</option>
                <option value="CreditNote">{{ '::CreditNote' | abpLocalization }} (02)</option>
                <option value="DebitNote">{{ '::DebitNote' | abpLocalization }} (03)</option>
                <option value="RefundNote">{{ '::RefundNote' | abpLocalization }} (04)</option>
                <option value="PurchaseInvoice">{{ '::PurchaseInvoiceSelfBilled' | abpLocalization }} (11-14)</option>
                <option value="SelfBilledCreditNote">{{ '::SelfBilledCreditNote' | abpLocalization }} (12)</option>
                <option value="SelfBilledDebitNote">{{ '::SelfBilledDebitNote' | abpLocalization }} (13)</option>
                <option value="SelfBilledRefundNote">{{ '::SelfBilledRefundNote' | abpLocalization }} (14)</option>
              </select>
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ '::FromDate' | abpLocalization }}</label>
              <input type="date" class="form-control" [(ngModel)]="fromDate" />
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ '::ToDate' | abpLocalization }}</label>
              <input type="date" class="form-control" [(ngModel)]="toDate" />
            </div>
            <div class="col-md-2 d-flex align-items-end">
              <button class="btn btn-outline-primary w-100" (click)="loadInvoices()" [disabled]="loadingInvoices()">
                @if (loadingInvoices()) { <i class="fa fa-spinner fa-spin me-1"></i> }
                {{ '::Load' | abpLocalization }}
              </button>
            </div>
          </div>

          @if (invoices().length > 0) {
            <div class="d-flex justify-content-between align-items-center mb-2">
              <span class="small text-muted">{{ '::DocumentsLoadedSelected' | abpLocalization : ('' + invoices().length) : ('' + selected().length) }}</span>
              <div class="d-flex gap-2">
                <button class="btn btn-outline-secondary btn-sm" (click)="selectAll()">{{ '::SelectAll' | abpLocalization }}</button>
                <button class="btn btn-outline-secondary btn-sm" (click)="clearAll()">{{ '::Clear' | abpLocalization }}</button>
              </div>
            </div>

            <div class="table-responsive mb-3" style="max-height:350px;overflow-y:auto">
              <table class="table table-sm table-hover mb-0">
                <thead class="table-light sticky-top"><tr>
                  <th style="width:40px">
                    <input type="checkbox" [checked]="allSelected()" (change)="toggleAll($event)" />
                  </th>
                  <th>{{ '::DocumentNo' | abpLocalization }}</th>
                  <th>{{ '::LhdnDocType' | abpLocalization }}</th>
                  <th>{{ (isPurchaseDocType() ? '::Supplier' : '::Customer') | abpLocalization }}</th>
                  <th class="text-end">{{ '::Amount' | abpLocalization }}</th>
                  <th>{{ '::Date' | abpLocalization }}</th>
                  <th>{{ '::EInvoiceStatus' | abpLocalization }}</th>
                </tr></thead>
                <tbody>
                  @for (inv of invoices(); track inv.id) {
                    <tr [class.table-active]="isSelected(inv.id)">
                      <td>
                        <input type="checkbox" [checked]="isSelected(inv.id)" (change)="toggleOne(inv.id, $event)"
                          [disabled]="!isSelectable(inv)" />
                      </td>
                      <td class="fw-semibold small">{{ inv.invoiceNumber || inv.id }}</td>
                      <td><span class="badge bg-info text-dark">{{ resolveDocTypeCode(inv) }}</span></td>
                      <td class="small">{{ inv.customerName || inv.supplierName || '—' }}</td>
                      <td class="text-end small">{{ (inv.grandTotal ?? 0) | number:'1.2-2' }}</td>
                      <td class="small">{{ (inv.postingDate || inv.issueDate) ? ((inv.postingDate || inv.issueDate) | date:'dd/MM/yy') : '—' }}</td>
                      <td>
                        @if (inv.eInvoiceStatus) {
                          <span class="badge" [class]="eiBadge(inv.eInvoiceStatus)">{{ inv.eInvoiceStatus }}</span>
                        } @else {
                          <span class="badge bg-light text-dark border">{{ '::NotSubmitted' | abpLocalization }}</span>
                        }
                      </td>
                    </tr>
                  }
                </tbody>
              </table>
            </div>

            <button class="btn btn-primary" (click)="submitBatch()" [disabled]="selected().length === 0 || submitting()">
              @if (submitting()) { <i class="fa fa-spinner fa-spin me-1"></i> }
              {{ '::SubmitDocumentsToLhdn' | abpLocalization : ('' + selected().length) }}
            </button>
          }
        </div>
      </div>

      <!-- Results -->
      @if (results()) {
        <div class="card">
          <div class="card-header">
            <h6 class="mb-0">
              {{ '::SubmissionResults' | abpLocalization }}:
              <span class="badge bg-success ms-2">{{ results()!.succeededCount }} OK</span>
              @if ((results()!.failedCount ?? 0) > 0) {
                <span class="badge bg-danger ms-1">{{ results()!.failedCount }} {{ '::Failed' | abpLocalization }}</span>
              }
              @if ((results()!.skippedCount ?? 0) > 0) {
                <span class="badge bg-warning text-dark ms-1">{{ results()!.skippedCount }} {{ '::Skipped' | abpLocalization }}</span>
              }
            </h6>
          </div>
          <div class="card-body p-0">
            <table class="table table-sm mb-0">
              <thead><tr>
                <th>{{ '::Document' | abpLocalization }}</th>
                <th>{{ '::Result' | abpLocalization }}</th>
                <th>{{ '::Uuid' | abpLocalization }}</th>
                <th>{{ '::Details' | abpLocalization }}</th>
              </tr></thead>
              <tbody>
                @for (r of results()!.results ?? []; track r.documentId) {
                  <tr [class.table-success]="r.success" [class.table-warning]="isSkippedResult(r)" [class.table-danger]="!r.success && !isSkippedResult(r)">
                    <td>{{ r.documentNumber || r.documentId }}</td>
                    <td>
                      <span class="badge"
                        [class.bg-success]="r.success"
                        [class.bg-warning]="isSkippedResult(r)"
                        [class.text-dark]="isSkippedResult(r)"
                        [class.bg-danger]="!r.success && !isSkippedResult(r)">
                        {{ (r.success ? '::Success' : isSkippedResult(r) ? '::Skipped' : '::Failed') | abpLocalization }}
                      </span>
                    </td>
                    <td class="font-monospace small">{{ r.lhdnUuid || '—' }}</td>
                    <td class="small text-muted">{{ r.errorMessage || r.status || '—' }}</td>
                  </tr>
                }
              </tbody>
            </table>
          </div>
        </div>
      }

      <div class="mt-3">
        <a class="btn btn-secondary" routerLink="/einvoice">← {{ '::BackToSubmissions' | abpLocalization }}</a>
      </div>
    </abp-page>
  `,
})
export class EInvoiceBatchSubmitComponent {
  private eiService = inject(EInvoiceService);
  private invoiceService = inject(SalesInvoiceService);
  private purchaseInvoiceService = inject(PurchaseInvoiceService, { optional: true });
  private companyContext = inject(CompanyContextService);
  private toaster = inject(ToasterService);

  docType = 'SalesInvoice';
  fromDate = firstDayOfMonthLocalDate();
  toDate = todayLocalDate();

  invoices = signal<any[]>([]);
  selectedIds = signal<Set<string>>(new Set());
  loadingInvoices = signal(false);
  submitting = signal(false);
  results = signal<BatchSubmitResultDto | null>(null);

  selectableInvoices = computed(() => this.invoices().filter(i => this.isSelectable(i)));
  selected = computed(() => [...this.selectedIds()]);
  allSelected = computed(() => {
    const selectable = this.selectableInvoices();
    return selectable.length > 0 && selectable.every(i => this.selectedIds().has(i.id));
  });

  isSelectable(inv: any): boolean {
    if (inv?.isSubmitToLhdn === false) return false;
    if (inv?.status === 'Cancelled' || inv?.isConsolidated || inv?.consolidatedSalesInvoiceId) return false;
    if (inv?.isEInvoiceOnly && inv?.eInvoiceStatus === 'Cancelled') return false;
    const status = inv?.eInvoiceStatus;
    return status !== 'Valid'
      && status !== 'Submitted'
      && status !== 'Pending'
      && status !== 'Accepted'
      && status !== 'InProgress'
      && status !== 'In Progress';
  }

  isSkippedResult(r: any): boolean {
    if (r?.success || !r?.status) return false;
    const status = String(r.status).toLowerCase();
    return status !== 'rejected' && status !== 'invalid' && status !== 'failed';
  }

  isPurchaseDocType(): boolean {
    return this.docType === 'PurchaseInvoice' || this.docType.startsWith('SelfBilled');
  }

  resolveDocTypeCode(inv: any): string {
    const raw = inv?.eInvoiceDocType;
    if (raw !== undefined && raw !== null && raw !== '') {
      const map: Record<string, string> = {
        '1': '01', '01': '01', Invoice: '01',
        '2': '02', '02': '02', CreditNote: '02',
        '3': '03', '03': '03', DebitNote: '03',
        '4': '04', '04': '04', RefundNote: '04',
        '11': '11', SelfBilledInvoice: '11',
        '12': '12', SelfBilledCreditNote: '12',
        '13': '13', SelfBilledDebitNote: '13',
        '14': '14', SelfBilledRefundNote: '14',
      };
      const mapped = map[String(raw).trim()];
      if (mapped) return mapped;
    }
    if (this.isPurchaseDocType()) {
      if (inv?.isReturn) return '12';
      if (inv?.isDebitNote) return '13';
      return '11';
    }
    if (inv?.isReturn) return '02';
    if (inv?.isDebitNote) return '03';
    return '01';
  }

  loadInvoices(): void {
    if (this.fromDate && this.toDate && this.fromDate > this.toDate) {
      this.toaster.error('::MyERP:00011');
      return;
    }

    this.loadingInvoices.set(true);
    this.invoices.set([]);
    this.selectedIds.set(new Set());
    const cid = this.companyContext.currentCompanyId();
    const filter = {
      companyId: cid ?? undefined,
      fromDate: this.fromDate,
      toDate: this.toDate,
      skipCount: 0,
      maxResultCount: 200,
    } as any;

    if (this.isPurchaseDocType() && this.purchaseInvoiceService) {
      this.purchaseInvoiceService.getList(filter).subscribe({
        next: r => {
          const rows = (r.items ?? []).filter((inv: any) => {
            if (inv.status !== 'Posted' && inv.status !== 'Submitted') return false;
            const code = this.resolveDocTypeCode(inv);
            if (this.docType === 'SelfBilledCreditNote') return code === '12';
            if (this.docType === 'SelfBilledDebitNote') return code === '13';
            if (this.docType === 'SelfBilledRefundNote') return code === '14';
            return true;
          });
          this.invoices.set(rows);
          this.loadingInvoices.set(false);
        },
        error: (err: any) => {
          this.loadingInvoices.set(false);
          this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadInvoices'));
        },
      });
      return;
    }

    this.invoiceService.getList(filter).subscribe({
      next: r => {
        const rows = (r.items ?? []).filter((inv: any) => {
          if (inv.status !== 'Posted' && inv.status !== 'Submitted') return false;
          if (inv.consolidatedSalesInvoiceId) return false;
          const code = this.resolveDocTypeCode(inv);
          if (this.docType === 'RefundNote') return code === '04';
          if (this.docType === 'CreditNote') return code === '02';
          if (this.docType === 'DebitNote') return code === '03';
          return code === '01';
        });
        this.invoices.set(rows);
        this.loadingInvoices.set(false);
      },
      error: (err: any) => {
        this.loadingInvoices.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadInvoices'));
      },
    });
  }

  isSelected(id?: string): boolean { return this.selectedIds().has(id!); }

  toggleOne(id: string | undefined, e: Event): void {
    if (!id) return;
    const checked = (e.target as HTMLInputElement).checked;
    this.selectedIds.update(s => { const ns = new Set(s); checked ? ns.add(id) : ns.delete(id); return ns; });
  }

  toggleAll(e: Event): void {
    const checked = (e.target as HTMLInputElement).checked;
    if (checked) {
      this.selectedIds.set(new Set(this.selectableInvoices().map((i: any) => i.id)));
    } else {
      this.selectedIds.set(new Set());
    }
  }

  selectAll(): void { this.selectedIds.set(new Set(this.selectableInvoices().map((i: any) => i.id))); }
  clearAll(): void { this.selectedIds.set(new Set()); }

  eiBadge(status: string): string {
    const m: Record<string, string> = {
      Valid: 'bg-success',
      Invalid: 'bg-danger',
      Rejected: 'bg-danger',
      Failed: 'bg-danger',
      Submitted: 'bg-primary',
      InProgress: 'bg-primary',
      Cancelled: 'bg-secondary',
    };
    return m[status] ?? 'bg-warning text-dark';
  }

  submitBatch(): void {
    const cid = this.companyContext.currentCompanyId();
    if (!cid) { this.toaster.error('::SelectCompanyFirst'); return; }
    this.submitting.set(true);
    this.results.set(null);
    const sourceDocumentType = this.isPurchaseDocType() ? 'PurchaseInvoice' : 'SalesInvoice';
    this.eiService.batchSubmit({
      companyId: cid,
      sourceDocumentType,
      documentIds: this.selected(),
    }).subscribe({
      next: r => {
        this.results.set(r);
        this.submitting.set(false);
        const succeededMap = new Map<string, string>();
        for (const item of r.results ?? []) {
          if (item.success && item.documentId) {
            succeededMap.set(item.documentId, item.status || 'Submitted');
          }
        }
        if (succeededMap.size > 0) {
          this.invoices.update(list => list.map(inv =>
            succeededMap.has(inv.id)
              ? { ...inv, eInvoiceStatus: succeededMap.get(inv.id) }
              : inv
          ));
          this.selectedIds.update(s => {
            const next = new Set(s);
            for (const id of succeededMap.keys()) next.delete(id);
            return next;
          });
        }
        if ((r.succeededCount ?? 0) > 0) {
          this.toaster.success({ key: '::DocumentsSubmittedSuccessfully', defaultValue: `${r.succeededCount} document(s) submitted successfully` }, undefined, { messageLocalizationParams: [String(r.succeededCount)] });
        }
        if ((r.failedCount ?? 0) > 0) {
          this.toaster.error({ key: '::DocumentsFailed', defaultValue: `${r.failedCount} document(s) failed` }, undefined, { messageLocalizationParams: [String(r.failedCount)] });
        }
        if ((r.skippedCount ?? 0) > 0 && (r.succeededCount ?? 0) === 0 && (r.failedCount ?? 0) === 0) {
          this.toaster.warn('::LhdnSubmissionSkipped');
        }
      },
      error: (err: any) => {
        this.toaster.error(extractAbpErrorMessage(err, '::BatchSubmitFailed'));
        this.submitting.set(false);
      },
    });
  }
}
