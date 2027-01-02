import { Component, OnInit, inject, signal, computed, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { LocalizationPipe, LocalizationService } from '@abp/ng.core';
import { Confirmation, ToasterService, ConfirmationService } from '@abp/ng.theme.shared';
import { finalize, Observable } from 'rxjs';
import { PosClosingService } from '../../proxy/sales/pos-closing.service';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';
import { VoucherLedgerComponent } from '../../shared/components/voucher-ledger/voucher-ledger.component';
import type { PosClosingDto } from '../../proxy/sales/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-pos-closing-detail',
  standalone: true,
  imports: [CommonModule, LocalizationPipe, StatusBadgeComponent, BreadcrumbComponent, ActivityLogComponent, DocumentConnectionsComponent, VoucherLedgerComponent, RouterLink],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <app-breadcrumb />
    <div class="container-fluid py-3">
      @if (!entry()) {
        <div class="text-center py-5"><i class="fa fa-spinner fa-spin fa-2x"></i></div>
      } @else {
        <div class="d-flex justify-content-between align-items-center mb-3">
          <h4 class="mb-0">
            <i class="fa fa-register me-2 text-primary"></i>
            {{ '::PosClosingEntry' | abpLocalization }}
          </h4>
          <div class="btn-group">
            @if (entry()!.status === 'Draft') {
              <button class="btn btn-outline-success btn-sm" (click)="submit()" [disabled]="busy()">
                <i class="fa fa-check me-1"></i>{{ '::Submit' | abpLocalization }}
              </button>
            }
            @if (entry()!.canRetry) {
              <button class="btn btn-outline-primary btn-sm" (click)="retry()" [disabled]="busy()">
                <i class="fa fa-rotate-right me-1"></i>{{ '::Retry' | abpLocalization }}
              </button>
            }
            @if (entry()!.status === 'Submitted' || entry()!.status === 'Failed') {
              <button class="btn btn-outline-danger btn-sm" (click)="cancelEntry()">
                <i class="fa fa-ban me-1"></i>{{ '::Cancel' | abpLocalization }}
              </button>
            }
            <button class="btn btn-outline-secondary btn-sm" (click)="goBack()">
              <i class="fa fa-arrow-left me-1"></i>{{ '::Back' | abpLocalization }}
            </button>
          </div>
        </div>

        @if (entry()!.status === 'Failed') {
          <div class="alert alert-danger" role="alert">
            <i class="fa fa-triangle-exclamation me-2"></i>
            <strong>{{ '::PosClosingFailed' | abpLocalization }}</strong>
            @if (entry()!.errorMessage) {
              <div class="mt-1">{{ entry()!.errorMessage }}</div>
            }
          </div>
        }

        <div class="row g-3 mb-3">
          <div class="col-md-3">
            <div class="card border-0 shadow-sm text-center py-3">
              <div class="text-muted small">{{ '::Status' | abpLocalization }}</div>
              <div class="mt-1"><app-status-badge [status]="entry()!.status || 'Draft'" /></div>
            </div>
          </div>
          <div class="col-md-3">
            <div class="card border-0 shadow-sm text-center py-3">
              <div class="text-muted small">{{ '::PostingDate' | abpLocalization }}</div>
              <div class="fw-bold mt-1">{{ entry()!.postingDate | date:'dd/MM/yyyy HH:mm' }}</div>
            </div>
          </div>
          <div class="col-md-3">
            <div class="card border-0 shadow-sm text-center py-3">
              <div class="text-muted small">{{ '::GrandTotal' | abpLocalization }}</div>
              <div class="fw-bold mt-1 text-primary fs-5">{{ entry()!.grandTotal | number:'1.2-2' }}</div>
            </div>
          </div>
          <div class="col-md-3">
            <div class="card border-0 shadow-sm text-center py-3">
              <div class="text-muted small">{{ '::TotalDifference' | abpLocalization }}</div>
              <div class="fw-bold mt-1" [class.text-success]="(entry()!.totalDifference || 0) >= 0"
                [class.text-danger]="(entry()!.totalDifference || 0) < 0">
                {{ entry()!.totalDifference | number:'1.2-2' }}
              </div>
            </div>
          </div>
        </div>

        <!-- Payment Reconciliation -->
        <div class="card shadow-sm mb-3">
          <div class="card-header"><h6 class="mb-0">{{ '::PaymentReconciliation' | abpLocalization }}</h6></div>
          <div class="card-body p-0">
            <table class="table table-hover mb-0">
              <thead>
                <tr>
                  <th>{{ '::PaymentMode' | abpLocalization }}</th>
                  <th class="text-end">{{ '::ExpectedAmount' | abpLocalization }}</th>
                  <th class="text-end">{{ '::ClosingAmount' | abpLocalization }}</th>
                  <th class="text-end">{{ '::Difference' | abpLocalization }}</th>
                </tr>
              </thead>
              <tbody>
                @for (p of entry()!.payments || []; track p.modeName) {
                  <tr>
                    <td><i class="fa fa-credit-card me-2 text-muted"></i>{{ p.modeName }}</td>
                    <td class="text-end">{{ p.expectedAmount | number:'1.2-2' }}</td>
                    <td class="text-end">{{ p.closingAmount | number:'1.2-2' }}</td>
                    <td class="text-end" [class.text-success]="(p.difference || 0) >= 0"
                      [class.text-danger]="(p.difference || 0) < 0">
                      {{ p.difference | number:'1.2-2' }}
                    </td>
                  </tr>
                } @empty {
                  <tr><td colspan="4" class="text-center text-muted py-3">{{ '::NoPayments' | abpLocalization }}</td></tr>
                }
              </tbody>
            </table>
          </div>
        </div>

        <!-- Linked Invoices -->
        <div class="card shadow-sm mb-3">
          <div class="card-header d-flex justify-content-between align-items-center">
            <h6 class="mb-0">{{ '::LinkedInvoices' | abpLocalization }}</h6>
            <span class="badge bg-primary">{{ entry()!.invoices?.length || 0 }}</span>
          </div>
          <div class="card-body p-0">
            <table class="table table-hover mb-0">
              <thead>
                <tr>
                  <th>{{ '::InvoiceNumber' | abpLocalization }}</th>
                  <th class="text-end">{{ '::GrandTotal' | abpLocalization }}</th>
                </tr>
              </thead>
              <tbody>
                @for (inv of entry()!.invoices || []; track inv.posInvoiceId) {
                  <tr>
                    <td>
                      <a [routerLink]="['/sales/invoices', inv.posInvoiceId]">
                        {{ inv.invoiceNumber || inv.posInvoiceId || '—' }}
                      </a>
                    </td>
                    <td class="text-end">{{ inv.grandTotal | number:'1.2-2' }}</td>
                  </tr>
                } @empty {
                  <tr><td colspan="2" class="text-center text-muted py-3">{{ '::NoInvoicesLinked' | abpLocalization }}</td></tr>
                }
              </tbody>
            </table>
          </div>
        </div>

        @if (entry()!.consolidatedSalesInvoiceId) {
          <div class="alert alert-success">
            <i class="fa fa-check-circle me-2"></i>
            {{ '::ConsolidatedInto' | abpLocalization }}:
            <a [routerLink]="['/sales/invoices', entry()!.consolidatedSalesInvoiceId]" class="alert-link">
              {{ '::ViewConsolidatedInvoice' | abpLocalization }}
            </a>
          </div>
        }

        @if (entry()!.status === 'Submitted' || entry()!.status === 'Cancelled') {
          <app-voucher-ledger
            voucherType="PosClosingEntry"
            [voucherId]="entryId"
            [showStock]="false"
            [showAccounting]="true" />
        }
        <app-document-connections documentType="PosClosingEntry" [documentId]="entryId" />
        <app-activity-log documentType="PosClosingEntry" [documentId]="entryId" />
      }
    </div>
  `,
})
export class PosClosingDetailComponent implements OnInit {
  private route = inject(ActivatedRoute);
  private confirmation = inject(ConfirmationService);
  private router = inject(Router);
  private service = inject(PosClosingService);
  private toaster = inject(ToasterService);
  private localization = inject(LocalizationService);

  entry = signal<PosClosingDto | null>(null);
  entryId = '';
  busy = signal(false);

  ngOnInit() {
    this.entryId = this.route.snapshot.params['id'];
    this.loadEntry();
  }

  loadEntry() {
    this.service.get(this.entryId).subscribe({
      next: (data) => this.entry.set(data),
      error: (err: any) => this.toaster.error(
        extractAbpErrorMessage(err, this.l('::FailedToLoad'))),
    });
  }

  submit() {
    this.confirmation.warn('::PosClosingSubmitConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.runClose(this.service.submit(this.entryId));
    });
  }

  cancelEntry() {
    this.confirmation.warn('::CancelConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.service.cancel(this.entryId).subscribe({
        next: () => {
          this.toaster.success(this.l('::SuccessfullyCancelled'));
          this.loadEntry();
        },
        error: (err: any) => this.handleError(err),
      });
    });
  }

  retry() {
    this.runClose(this.service.retry(this.entryId));
  }

  /** The API answers 200 with status Failed when posting the shift did not work out. */
  private runClose(request: Observable<PosClosingDto>): void {
    if (this.busy()) return;
    this.busy.set(true);
    request.pipe(finalize(() => this.busy.set(false))).subscribe({
      next: (result) => {
        if (result?.status === 'Failed') {
          this.toaster.error(result.errorMessage || this.l('::PosClosingFailed'), this.l('::PosClosingFailed'));
        } else {
          this.toaster.success(this.l('::SuccessfullySubmitted'));
        }
        this.loadEntry();
      },
      error: (err: any) => this.handleError(err),
    });
  }

  private handleError(err: any): void {
    this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
  }

  goBack() {
    this.router.navigate(['/sales/pos-closing']);
  }

  private l(key: string): string { return this.localization.instant(key); }
}
