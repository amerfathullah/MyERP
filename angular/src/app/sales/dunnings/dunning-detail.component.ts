import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe, LocalizationService } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { DunningService } from '../../proxy/sales/dunning.service';
import type { DunningDto, DunningOverduePaymentDto } from '../../proxy/sales/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';

@Component({
  selector: 'app-dunning-detail', standalone: true,
  imports: [BreadcrumbComponent, CommonModule, FormsModule, RouterModule, PageModule, LocalizationPipe, ActivityLogComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::Dunnings' | abpLocalization">
  <app-breadcrumb />
      @if (d) {
        <div class="card mb-3"><div class="card-body">
          <div class="row">
            <div class="col-md-3"><strong>{{ '::Customer' | abpLocalization }}:</strong> {{ d.customerName }}</div>
            <div class="col-md-2"><strong>{{ '::Level' | abpLocalization }}:</strong> <span class="badge bg-warning">Level {{ d.dunningLevel }}</span></div>
            <div class="col-md-2"><strong>{{ '::Date' | abpLocalization }}:</strong> {{ d.postingDate | date:'dd/MM/yyyy' }}</div>
            <div class="col-md-2"><strong>{{ '::Fee' | abpLocalization }}:</strong> {{ d.currency || 'MYR' }} {{ d.dunningFee | number:'1.2-2' }}</div>
            <div class="col-md-3">
              <span class="badge" [ngClass]="{'bg-secondary':d.status===0,'bg-primary':d.status===1,'bg-success':d.status===3,'bg-danger':d.status===4}">
                {{ getStatusLabel(d.status) }}
              </span>
            </div>
          </div>
          <div class="row mt-2">
            <div class="col-md-4"><strong>{{ '::Outstanding' | abpLocalization }}:</strong> <span class="text-danger fw-bold">{{ d.currency || 'MYR' }} {{ d.totalOutstanding | number:'1.2-2' }}</span></div>
            <div class="col-md-4"><strong>{{ '::Interest' | abpLocalization }}:</strong> {{ d.currency || 'MYR' }} {{ d.interestAmount | number:'1.2-2' }}</div>
            <div class="col-md-4"><strong>{{ '::GrandTotal' | abpLocalization }}:</strong> <span class="fw-bold">{{ d.currency || 'MYR' }} {{ d.grandTotal | number:'1.2-2' }}</span></div>
          </div>
          @if ((d.dunningAmount ?? 0) > 0) {
            <div class="row mt-2 text-muted small">
              <div class="col-md-4"><strong>{{ '::Paid' | abpLocalization }}:</strong> {{ d.currency || 'MYR' }} {{ d.paidDunningAmount | number:'1.2-2' }}</div>
              <div class="col-md-4"><strong>{{ '::Outstanding' | abpLocalization }}:</strong> {{ d.currency || 'MYR' }} {{ d.unpaidDunningAmount | number:'1.2-2' }}</div>
            </div>
          }
          @if (d.emailSentAt) {
            <div class="mt-2">
              <span class="badge bg-info"><i class="fa fa-envelope me-1"></i>{{ '::EmailSent' | abpLocalization }} {{ d.emailSentAt | date:'dd/MM/yyyy HH:mm' }} to {{ d.emailSentTo }}</span>
            </div>
          }
          @if (d.status === 0) {
            <div class="mt-3 d-flex gap-2">
              <button class="btn btn-sm btn-primary" [disabled]="actionLoading()" (click)="action('submit')"><i class="fa fa-paper-plane me-1"></i>{{ '::Submit' | abpLocalization }}</button>
            </div>
          }
          @if (d.status === 1) {
            <div class="mt-3 d-flex gap-2">
              <button class="btn btn-sm btn-primary" [disabled]="actionLoading()" (click)="recordPayment()"><i class="fa fa-credit-card me-1"></i>{{ '::RecordPayment' | abpLocalization }}</button>
              <button class="btn btn-sm btn-success" [disabled]="actionLoading()" (click)="action('resolve')"><i class="fa fa-check me-1"></i>{{ '::Resolve' | abpLocalization }}</button>
              <button class="btn btn-sm btn-outline-info" [disabled]="actionLoading()" (click)="showEmailDialog.set(true)"><i class="fa fa-envelope me-1"></i>{{ '::SendDunningNotice' | abpLocalization }}</button>
              <button class="btn btn-sm btn-danger" [disabled]="actionLoading()" (click)="action('cancel')"><i class="fa fa-times me-1"></i>{{ '::Cancel' | abpLocalization }}</button>
            </div>
          }
        </div></div>

        <!-- Email Dialog -->
        @if (showEmailDialog()) {
          <div class="card mb-3 border-info">
            <div class="card-header bg-info bg-opacity-10">
              <h6 class="mb-0"><i class="fa fa-envelope me-2"></i>{{ '::SendDunningNotice' | abpLocalization }}</h6>
            </div>
            <div class="card-body">
              <div class="row">
                <div class="col-md-6 mb-2">
                  <label class="form-label">{{ '::RecipientEmail' | abpLocalization }}</label>
                  <input type="email" class="form-control" [(ngModel)]="emailRecipient" [placeholder]="'::Placeholder:CustomerEmailSample' | abpLocalization" />
                </div>
                <div class="col-md-6 mb-2">
                  <label class="form-label">{{ '::CcEmails' | abpLocalization }}</label>
                  <input type="text" class="form-control" [(ngModel)]="emailCc" [placeholder]="'::Placeholder:CcEmailsSample' | abpLocalization" />
                </div>
              </div>
              <div class="d-flex gap-2 mt-2">
                <button type="button" class="btn btn-info btn-sm" [disabled]="isSending()" (click)="sendEmail()">
                  @if (isSending()) { <span class="spinner-border spinner-border-sm me-1"></span> }
                  <i class="fa fa-paper-plane me-1"></i>{{ '::Send' | abpLocalization }}
                </button>
                <button type="button" class="btn btn-outline-secondary btn-sm" (click)="showEmailDialog.set(false)">{{ '::Cancel' | abpLocalization }}</button>
              </div>
            </div>
          </div>
        }

        <!-- Live Unpaid Overdue Payments -->
        @if (overduePayments().length > 0) {
          <div class="card mb-3">
            <div class="card-header d-flex justify-content-between align-items-center">
              <h6 class="mb-0"><i class="fa fa-clock me-2 text-warning"></i>{{ '::UnpaidOverduePayments' | abpLocalization }} ({{ overduePayments().length }})</h6>
              <div class="form-check form-switch mb-0 small">
                <input class="form-check-input" type="checkbox" id="dunningAcctCurrency"
                  [ngModel]="inAccountCurrency()" (ngModelChange)="toggleAccountCurrency($event)" />
                <label class="form-check-label" for="dunningAcctCurrency">{{ '::ShowInAccountCurrency' | abpLocalization }}</label>
              </div>
            </div>
            <div class="card-body p-0">
              <table class="table table-sm table-hover mb-0">
                <thead>
                  <tr>
                    <th>{{ '::SalesInvoice' | abpLocalization }}</th>
                    <th>{{ '::DueDate' | abpLocalization }}</th>
                    <th class="text-end">{{ '::OverdueDays' | abpLocalization }}</th>
                    <th class="text-end">{{ '::Outstanding' | abpLocalization }}</th>
                  </tr>
                </thead>
                <tbody>
                  @for (op of overduePayments(); track (op.paymentScheduleId || op.salesInvoiceId)) {
                    <tr>
                      <td>
                        <a [routerLink]="['/sales/invoices', op.salesInvoiceId]" class="text-primary">
                          {{ op.invoiceNumber || op.salesInvoiceId }}
                        </a>
                      </td>
                      <td>{{ op.dueDate ? (op.dueDate | date:'dd/MM/yyyy') : '—' }}</td>
                      <td class="text-end"><span class="badge bg-danger">{{ op.overdueDays ?? 0 }}</span></td>
                      <td class="text-end font-monospace fw-semibold">{{ (op.outstandingAmount ?? 0) | number:'1.2-2' }}</td>
                    </tr>
                  }
                </tbody>
              </table>
            </div>
          </div>
        }

        <app-activity-log documentType="Dunning" [documentId]="d.id!" />
      }
    </abp-page>
  `,
})
export class DunningDetailComponent implements OnInit {
  private route = inject(ActivatedRoute);
  private router = inject(Router);
  private service = inject(DunningService);
  private toaster = inject(ToasterService);
  private confirmation = inject(ConfirmationService);
  private l = inject(LocalizationService);
  d: DunningDto | null = null;
  overduePayments = signal<DunningOverduePaymentDto[]>([]);
  inAccountCurrency = signal(false);
  actionLoading = signal(false);
  showEmailDialog = signal(false);
  isSending = signal(false);
  emailRecipient = '';
  emailCc = '';

  ngOnInit() { this.load(); }

  load() {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.service.get(id).subscribe({
      next: (r) => {
        this.d = r;
        this.loadOverduePayments(id);
      },
      error: (err: any) => this.handleError(err),
    });
  }

  loadOverduePayments(dunningId: string): void {
    this.service.getUnpaidOverduePayments(dunningId, this.inAccountCurrency()).subscribe({
      next: items => this.overduePayments.set(items ?? []),
      error: (err: any) => {
        this.overduePayments.set([]);
        this.handleError(err);
      },
    });
  }

  private handleError(err: any): void {
    this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
  }

  toggleAccountCurrency(inAcct: boolean): void {
    this.inAccountCurrency.set(inAcct);
    const id = this.d?.id ?? this.route.snapshot.paramMap.get('id');
    if (id) this.loadOverduePayments(id);
  }

  getStatusLabel(status: number | undefined): string {
    const keys = ['Draft', 'Submitted', '', 'Resolved', 'Cancelled'];
    return this.l.instant('::' + (keys[status ?? 0] || 'Draft'));
  }

  recordPayment(): void {
    if (!this.d?.id) return;
    this.router.navigate(['/accounting/payments/new'], {
      queryParams: {
        dunningId: this.d.id,
        partyType: 'Customer',
        partyId: this.d.customerId,
        companyId: this.d.companyId,
      },
    });
  }

  action(type: string) {
    const id = this.route.snapshot.paramMap.get('id')!;
    const execute = () => {
      this.actionLoading.set(true);
      let call$;
      if (type === 'submit') call$ = this.service.submit(id);
      else if (type === 'resolve') call$ = this.service.resolve(id);
      else call$ = this.service.cancel(id);

      call$.subscribe({
        next: () => {
          this.toaster.success(type === 'cancel' ? '::SuccessfullyCancelled' : '::SuccessfullySubmitted');
          this.actionLoading.set(false);
          this.load();
        },
        error: (err: any) => {
          this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
          this.actionLoading.set(false);
        }
      });
    };

    if (type === 'cancel') {
      this.confirmation.warn('::CancelConfirmation', '::AreYouSure').subscribe((status) => {
        if (status !== Confirmation.Status.confirm) return;
        execute();
      });
      return;
    }

    execute();
  }

  sendEmail(): void {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.isSending.set(true);
    this.service.sendDunningEmail(id, {
      recipientEmail: this.emailRecipient || null,
      cc: this.emailCc || null,
    } as any).subscribe({
      next: () => {
        this.toaster.success('::SuccessfullySent');
        this.isSending.set(false);
        this.showEmailDialog.set(false);
        this.load();
      },
      error: (err: any) => {
        this.toaster.error(extractAbpErrorMessage(err, '::FailedToSendEmail'));
        this.isSending.set(false);
      }
    });
  }
}
