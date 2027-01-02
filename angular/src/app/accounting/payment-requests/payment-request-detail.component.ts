import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe, LocalizationService } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';
import { PaymentRequestService } from '../../proxy/accounting/payment-request.service';
import type { PaymentRequestDto, PaymentRequestPaymentDto, PaymentRequestSubscriptionPlanDto } from '../../proxy/accounting/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-payment-request-detail',
  standalone: true,
  imports: [CommonModule, RouterLink, PageModule, LocalizationPipe, StatusBadgeComponent, BreadcrumbComponent, ActivityLogComponent, DocumentConnectionsComponent],
  template: `
    <app-breadcrumb />
    @if (entity(); as pr) {
      <div class="container-fluid my-3">
        <!-- KPI Cards -->
        <div class="row g-3 mb-4">
          <div class="col-md-3">
            <div class="card border-0 shadow-sm">
              <div class="card-body text-center">
                <div class="text-muted small mb-1">{{ '::Status' | abpLocalization }}</div>
                <app-status-badge [status]="statusLabel()" />
              </div>
            </div>
          </div>
          <div class="col-md-3">
            <div class="card border-0 shadow-sm">
              <div class="card-body text-center">
                <div class="text-muted small mb-1">{{ '::Amount' | abpLocalization }}</div>
                <div class="fs-5 fw-bold text-primary">{{ pr.grandTotal | number:'1.2-2' }}</div>
                <div class="text-muted small">{{ pr.currency || 'MYR' }}</div>
              </div>
            </div>
          </div>
          <div class="col-md-3">
            <div class="card border-0 shadow-sm">
              <div class="card-body text-center">
                <div class="text-muted small mb-1">{{ '::Outstanding' | abpLocalization }}</div>
                <div class="fs-5 fw-bold" [class.text-danger]="(pr.outstandingAmount ?? 0) > 0" [class.text-success]="(pr.outstandingAmount ?? 0) <= 0">
                  {{ pr.outstandingAmount | number:'1.2-2' }}
                </div>
              </div>
            </div>
          </div>
          <div class="col-md-3">
            <div class="card border-0 shadow-sm">
              <div class="card-body text-center">
                <div class="text-muted small mb-1">{{ '::PartyType' | abpLocalization }}</div>
                <div class="fw-semibold">{{ pr.partyType || '—' }}</div>
                <div class="text-muted small text-truncate">{{ pr.partyName || '—' }}</div>
              </div>
            </div>
          </div>
        </div>

        <!-- Details Card -->
        <div class="card mb-3">
          <div class="card-header d-flex justify-content-between align-items-center flex-wrap gap-2">
            <h6 class="mb-0"><i class="fas fa-credit-card me-2"></i>{{ '::PaymentRequestDetails' | abpLocalization }}</h6>
            <div class="btn-group btn-group-sm">
              @if (statusNum() === 0) {
                <a class="btn btn-outline-primary" [routerLink]="['/accounting/payment-requests', pr.id, 'edit']">
                  <i class="fas fa-pen me-1"></i>{{ '::Edit' | abpLocalization }}
                </a>
                <button class="btn btn-outline-success" (click)="submit()">
                  <i class="fas fa-paper-plane me-1"></i>{{ '::Submit' | abpLocalization }}
                </button>
                <button class="btn btn-outline-danger" (click)="deleteDraft()">
                  <i class="fas fa-trash me-1"></i>{{ '::Delete' | abpLocalization }}
                </button>
              }
              @if (isOpen()) {
                <a class="btn btn-outline-primary" routerLink="/accounting/payments/new" [queryParams]="paymentParams(pr)">
                  <i class="fas fa-money-check-alt me-1"></i>{{ '::CreatePaymentEntry' | abpLocalization }}
                </a>
                <button class="btn btn-outline-success" (click)="pay()" [disabled]="paying()">
                  @if (paying()) { <span class="spinner-border spinner-border-sm me-1"></span> }
                  <i class="fas fa-check-double me-1"></i>{{ '::PayInFull' | abpLocalization }}
                </button>
                @if (pr.paymentRequestType === 'Inward') {
                  <button class="btn btn-outline-secondary" (click)="resendEmail()" [disabled]="resendingEmail()">
                    @if (resendingEmail()) { <span class="spinner-border spinner-border-sm me-1"></span> }
                    <i class="fas fa-envelope me-1"></i>{{ (pr.lastEmailSentAt ? '::ResendPaymentEmail' : '::SendPaymentEmail') | abpLocalization }}
                  </button>
                }
                @if (statusNum() === 1) {
                  <button class="btn btn-outline-warning" (click)="markFailed()">
                    <i class="fas fa-exclamation-triangle me-1"></i>{{ '::MarkFailed' | abpLocalization }}
                  </button>
                }
                <button class="btn btn-outline-danger" (click)="cancel()">
                  <i class="fas fa-ban me-1"></i>{{ '::Cancel' | abpLocalization }}
                </button>
              }
              @if (statusNum() === 4) {
                <button class="btn btn-outline-primary" (click)="retry()">
                  <i class="fas fa-redo me-1"></i>{{ '::Retry' | abpLocalization }}
                </button>
                <button class="btn btn-outline-danger" (click)="cancel()">
                  <i class="fas fa-ban me-1"></i>{{ '::Cancel' | abpLocalization }}
                </button>
              }
            </div>
          </div>
          <div class="card-body">
            <div class="row g-3">
              <div class="col-md-4">
                <div class="text-muted small">{{ '::ReferenceNumber' | abpLocalization }}</div>
                <div class="fw-semibold">
                  @if (referenceRoute(pr); as route) {
                    <a [routerLink]="route" class="text-primary text-decoration-none">
                      {{ pr.referenceNumber || pr.referenceDoctype || '—' }}
                      <i class="fas fa-external-link-alt ms-1 small"></i>
                    </a>
                  } @else {
                    {{ pr.referenceNumber || pr.referenceDoctype || '—' }}
                  }
                  @if (pr.referenceNumber && pr.referenceDoctype) {
                    <span class="text-muted small ms-1">({{ pr.referenceDoctype }})</span>
                  }
                </div>
              </div>
              <div class="col-md-4">
                <div class="text-muted small">{{ '::PaymentType' | abpLocalization }}</div>
                <div class="fw-semibold">{{ pr.paymentRequestType || '—' }}</div>
              </div>
              <div class="col-md-4">
                <div class="text-muted small">{{ '::Currency' | abpLocalization }}</div>
                <div class="fw-semibold">{{ pr.currency || 'MYR' }}</div>
              </div>
              @if (pr.paymentGateway) {
                <div class="col-md-4">
                  <div class="text-muted small">{{ '::PaymentGateway' | abpLocalization }}</div>
                  <div class="fw-semibold">{{ pr.paymentGateway }}</div>
                </div>
              }
              @if (pr.paymentUrl) {
                <div class="col-md-8">
                  <div class="text-muted small">{{ '::PaymentUrl' | abpLocalization }}</div>
                  <div class="d-flex align-items-center gap-2">
                    <a [href]="pr.paymentUrl" target="_blank" rel="noopener noreferrer" class="text-truncate fw-semibold">
                      {{ pr.paymentUrl }}
                    </a>
                    <button type="button" class="btn btn-outline-secondary btn-sm py-0 px-2" (click)="copyPaymentUrl(pr.paymentUrl)">
                      <i class="fas fa-copy"></i>
                    </button>
                  </div>
                </div>
              }
              @if (pr.emailTo) {
                <div class="col-md-4">
                  <div class="text-muted small">{{ '::Email' | abpLocalization }}</div>
                  <div class="fw-semibold">{{ pr.emailTo }}</div>
                </div>
              }
              @if (pr.lastEmailSentAt) {
                <div class="col-md-4">
                  <div class="text-muted small">{{ '::LastEmailSentAt' | abpLocalization }}</div>
                  <div class="fw-semibold">{{ pr.lastEmailSentAt | date:'yyyy-MM-dd HH:mm' }}</div>
                </div>
              }
              @if (pr.subject) {
                <div class="col-md-8">
                  <div class="text-muted small">{{ '::Subject' | abpLocalization }}</div>
                  <div class="fw-semibold">{{ pr.subject }}</div>
                </div>
              }
              @if (pr.message) {
                <div class="col-12">
                  <div class="text-muted small">{{ '::Message' | abpLocalization }}</div>
                  <div class="border rounded p-2 bg-light small" style="white-space: pre-wrap;">{{ pr.message }}</div>
                </div>
              }
              @if (pr.subscriptionId) {
                <div class="col-md-4">
                  <div class="text-muted small">{{ '::Subscription' | abpLocalization }}</div>
                  <a class="fw-semibold text-decoration-none" [routerLink]="['/sales/subscriptions', pr.subscriptionId]">
                    {{ '::OpenDocument' | abpLocalization }} <i class="fas fa-external-link-alt ms-1 small"></i>
                  </a>
                </div>
              }
              @if (pr.paymentEntryId && payments().length === 0) {
                <div class="col-md-4">
                  <div class="text-muted small">{{ '::PaymentEntry' | abpLocalization }}</div>
                  <a class="fw-semibold text-success text-decoration-none" [routerLink]="['/accounting/payments', pr.paymentEntryId]">
                    <i class="fas fa-check-circle me-1"></i>{{ '::Paid' | abpLocalization }}
                    <i class="fas fa-external-link-alt ms-1 small"></i>
                  </a>
                </div>
              }
            </div>
          </div>
        </div>

        <!-- Payments -->
        @if (isOpen() || payments().length > 0) {
          <div class="card mb-3">
            <div class="card-header"><h6 class="mb-0"><i class="fas fa-coins me-2"></i>{{ '::Payments' | abpLocalization }}</h6></div>
            <div class="card-body p-0">
              @if (payments().length === 0) {
                <p class="text-muted small m-3">{{ '::NoPaymentsOnRequest' | abpLocalization }}</p>
              } @else {
                <div class="table-responsive">
                  <table class="table table-sm mb-0">
                    <thead>
                      <tr>
                        <th>{{ '::PaymentEntry' | abpLocalization }}</th>
                        <th>{{ '::Date' | abpLocalization }}</th>
                        <th class="text-end">{{ '::Amount' | abpLocalization }}</th>
                      </tr>
                    </thead>
                    <tbody>
                      @for (payment of payments(); track payment.id) {
                        <tr [class.text-muted]="payment.isReversed">
                          <td>
                            <a [routerLink]="['/accounting/payments', payment.paymentEntryId]">{{ payment.paymentNumber || ('::PaymentEntry' | abpLocalization) }}</a>
                            @if (payment.isReversed) {
                              <span class="badge bg-secondary ms-2">{{ '::PaymentCancelled' | abpLocalization }}</span>
                            }
                          </td>
                          <td>{{ payment.postingDate | date:'yyyy-MM-dd' }}</td>
                          <td class="text-end font-monospace" [class.text-decoration-line-through]="payment.isReversed">
                            {{ pr.currency || 'MYR' }} {{ payment.amount | number:'1.2-2' }}
                          </td>
                        </tr>
                      }
                    </tbody>
                  </table>
                </div>
              }
            </div>
          </div>
        }

        <!-- Subscription Plans -->
        @if (subscriptionPlans().length > 0) {
          <div class="card mb-3">
            <div class="card-header"><h6 class="mb-0"><i class="fas fa-sync-alt me-2"></i>{{ '::SubscriptionPlans' | abpLocalization }}</h6></div>
            <div class="card-body p-0">
              <table class="table table-sm mb-0">
                <thead>
                  <tr>
                    <th>{{ '::Item' | abpLocalization }}</th>
                    <th class="text-end">{{ '::Qty' | abpLocalization }}</th>
                    <th class="text-end">{{ '::Rate' | abpLocalization }}</th>
                    <th class="text-end">{{ '::Amount' | abpLocalization }}</th>
                  </tr>
                </thead>
                <tbody>
                  @for (plan of subscriptionPlans(); track plan.planId || $index) {
                    <tr>
                      <td>{{ plan.itemName || plan.itemId || '—' }}</td>
                      <td class="text-end font-monospace">{{ plan.qty | number:'1.0-2' }}</td>
                      <td class="text-end font-monospace">{{ plan.rate | number:'1.2-2' }}</td>
                      <td class="text-end font-monospace fw-semibold">{{ plan.amount | number:'1.2-2' }}</td>
                    </tr>
                  }
                </tbody>
              </table>
            </div>
          </div>
        }

        <!-- Activity Log -->
        <app-document-connections documentType="PaymentRequest" [documentId]="pr.id!" />
        <app-activity-log documentType="PaymentRequest" [documentId]="pr.id!" />
      </div>
    } @else {
      <div class="text-center py-5">
        <div class="spinner-border text-primary" role="status">
          <span class="visually-hidden">{{ '::Loading' | abpLocalization }}</span>
        </div>
      </div>
    }
  `,
  changeDetection: ChangeDetectionStrategy.Eager,
  styles: [``]
})
export class PaymentRequestDetailComponent implements OnInit {
  private route = inject(ActivatedRoute);
  private router = inject(Router, { optional: true });
  private service = inject(PaymentRequestService);
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);
  private l = inject(LocalizationService);

  entity = signal<PaymentRequestDto | null>(null);
  subscriptionPlans = signal<PaymentRequestSubscriptionPlanDto[]>([]);
  payments = signal<PaymentRequestPaymentDto[]>([]);
  statusNum = signal(0);
  paying = signal(false);
  resendingEmail = signal(false);

  statusLabel(): string {
    const labels: Record<number, string> = { 0: 'Draft', 1: 'Initiated', 2: 'Paid', 3: 'Cancelled', 4: 'Failed', 5: 'Partially Paid' };
    return labels[this.statusNum()] ?? 'Draft';
  }

  /** Submitted and still waiting for money. */
  isOpen(): boolean {
    return this.statusNum() === 1 || this.statusNum() === 5;
  }

  /** Prefills the payment form, where part of the amount or other accounts can be chosen. */
  paymentParams(pr: PaymentRequestDto): Record<string, string | number | undefined> {
    const isInvoice = pr.referenceDoctype === 'SalesInvoice' || pr.referenceDoctype === 'PurchaseInvoice';
    const isOrder = pr.referenceDoctype === 'SalesOrder' || pr.referenceDoctype === 'PurchaseOrder';
    return {
      paymentRequestId: pr.id,
      companyId: pr.companyId,
      partyType: pr.partyType,
      partyId: pr.partyId,
      amount: pr.outstandingAmount,
      currency: pr.currency,
      ...(isInvoice ? { againstInvoiceId: pr.referenceId, againstInvoiceType: pr.referenceDoctype } : {}),
      ...(isOrder ? { againstOrderId: pr.referenceId, againstOrderType: pr.referenceDoctype } : {}),
    };
  }

  referenceRoute(pr: PaymentRequestDto): string[] | null {
    if (!pr.referenceId || !pr.referenceDoctype) return null;
    if (pr.referenceDoctype === 'SalesInvoice') return ['/sales/invoices', pr.referenceId];
    if (pr.referenceDoctype === 'SalesOrder') return ['/sales/orders', pr.referenceId];
    if (pr.referenceDoctype === 'PurchaseInvoice') return ['/purchasing/invoices', pr.referenceId];
    if (pr.referenceDoctype === 'PurchaseOrder') return ['/purchasing/orders', pr.referenceId];
    if (pr.referenceDoctype === 'Subscription') return ['/sales/subscriptions', pr.referenceId];
    return null;
  }

  copyPaymentUrl(url: string): void {
    if (typeof navigator !== 'undefined' && navigator.clipboard) {
      navigator.clipboard.writeText(url);
      this.toaster.success(this.l.instant('::LinkCopied'));
    }
  }

  ngOnInit(): void {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.service.get(id).subscribe({
      next: (r) => {
        this.entity.set(r);
        this.statusNum.set(r.status ?? 0);
        this.loadPayments(id);
        if (r.isASubscription && r.referenceDoctype && r.referenceId) {
          this.service.getSubscriptionDetails(r.referenceDoctype, r.referenceId).subscribe({
            next: plans => this.subscriptionPlans.set(plans ?? []),
            error: (err: any) => {
              this.subscriptionPlans.set([]);
              this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
            },
          });
        }
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
    });
  }

  submit(): void {
    this.service.submit(this.entity()!.id!).subscribe({
      next: (result) => {
        if (result?.emailWarning) {
          this.toaster.warn(this.l.instant('::PaymentRequestSubmittedWithoutEmail', result.emailWarning));
        } else {
          this.toaster.success(this.l.instant('::SuccessfullySubmitted'));
        }
        this.reload();
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  deleteDraft(): void {
    this.confirmation.warn('::DeleteConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.service.delete(this.entity()!.id!).subscribe({
        next: () => {
          this.toaster.success(this.l.instant('::SuccessfullyDeleted'));
          this.router?.navigate(['/accounting/payment-requests']);
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    });
  }

  pay(): void {
    this.paying.set(true);
    this.service.pay(this.entity()!.id!).subscribe({
      next: () => {
        this.toaster.success(this.l.instant('::SuccessfullyPaid'));
        this.paying.set(false);
        this.reload();
      },
      error: (err: any) => {
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
        this.paying.set(false);
      },
    });
  }

  resendEmail(): void {
    this.resendingEmail.set(true);
    this.service.resendPaymentEmail(this.entity()!.id!).subscribe({
      next: (result) => {
        this.resendingEmail.set(false);
        if (result.success) {
          this.toaster.success(result.message ?? this.l.instant('::SuccessfullySent'));
          this.reload();
        } else {
          this.toaster.error(result.message ?? '::OperationFailed');
        }
      },
      error: (err: any) => {
        this.resendingEmail.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  markFailed(): void {
    this.confirmation.warn('::MarkFailedConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.service.markFailed(this.entity()!.id!).subscribe({
        next: () => {
          this.toaster.success(this.l.instant('::SuccessfullyUpdated'));
          this.reload();
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    });
  }

  retry(): void {
    this.service.retry(this.entity()!.id!).subscribe({
      next: () => {
        this.toaster.success(this.l.instant('::SuccessfullyUpdated'));
        this.reload();
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  cancel(): void {
    this.confirmation.warn('::CancelConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.service.cancel(this.entity()!.id!).subscribe({
        next: () => {
          this.toaster.success(this.l.instant('::SuccessfullyCancelled'));
          this.reload();
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    });
  }

  private loadPayments(id: string): void {
    this.service.getPayments(id).subscribe({
      next: payments => this.payments.set(payments ?? []),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  private reload(): void {
    this.loadPayments(this.entity()!.id!);
    this.service.get(this.entity()!.id!).subscribe({
      next: (r) => {
        this.entity.set(r);
        this.statusNum.set(r.status ?? 0);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
    });
  }
}
