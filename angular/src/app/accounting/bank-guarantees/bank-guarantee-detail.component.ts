import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { LocalizationPipe, LocalizationService } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { BankGuaranteeService } from '../../proxy/accounting/bank-guarantee.service';
import { BankGuaranteeType } from '../../proxy/accounting/bank-guarantee-type.enum';
import type { BankGuaranteeDto } from '../../proxy/accounting/models';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-bank-guarantee-detail',
  standalone: true,
  imports: [CommonModule, RouterLink, LocalizationPipe, StatusBadgeComponent, BreadcrumbComponent, ActivityLogComponent, DocumentConnectionsComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <app-breadcrumb />
    @if (entity(); as bg) {
      <div class="container-fluid my-3">
        <!-- KPI Cards -->
        <div class="row g-3 mb-4">
          <div class="col-md-3">
            <div class="card border-0 shadow-sm">
              <div class="card-body text-center">
                <div class="text-muted small mb-1">{{ '::Status' | abpLocalization }}</div>
                <app-status-badge [status]="statusLabel(bg.status)" />
                @if (expiryBadge(bg); as exp) {
                  <div class="mt-1"><span class="badge" [class]="exp.cssClass">{{ exp.labelKey | abpLocalization }}</span></div>
                }
              </div>
            </div>
          </div>
          <div class="col-md-3">
            <div class="card border-0 shadow-sm">
              <div class="card-body text-center">
                <div class="text-muted small mb-1">{{ '::Amount' | abpLocalization }}</div>
                <div class="fs-5 fw-bold text-primary">{{ bg.amount | number:'1.2-2' }}</div>
                <div class="text-muted small">{{ bg.bgType === BankGuaranteeType.Receiving ? ('::Receiving' | abpLocalization) : ('::Providing' | abpLocalization) }}</div>
              </div>
            </div>
          </div>
          <div class="col-md-3">
            <div class="card border-0 shadow-sm">
              <div class="card-body text-center">
                <div class="text-muted small mb-1">{{ '::Validity' | abpLocalization }}</div>
                <div class="fw-semibold">{{ bg.startDate | date:'mediumDate' }}</div>
                <div class="text-muted small">
                  @if (bg.endDate) {
                    {{ bg.endDate | date:'mediumDate' }} ({{ bg.validityDays }}d)
                  } @else {
                    —
                  }
                </div>
              </div>
            </div>
          </div>
          <div class="col-md-3">
            <div class="card border-0 shadow-sm">
              <div class="card-body text-center">
                <div class="text-muted small mb-1">{{ '::Party' | abpLocalization }}</div>
                <div class="fw-semibold text-truncate">{{ bg.customerName || bg.supplierName || '—' }}</div>
                <div class="text-muted small text-truncate">{{ bg.nameOfBeneficiary || '—' }}</div>
              </div>
            </div>
          </div>
        </div>

        <!-- Details Card -->
        <div class="card mb-3">
          <div class="card-header d-flex justify-content-between align-items-center flex-wrap gap-2">
            <h6 class="mb-0">
              <i class="bi bi-shield-check me-2"></i>
              {{ bg.bankGuaranteeNumber || ('::BankGuaranteeDetails' | abpLocalization) }}
            </h6>
            <div class="btn-group btn-group-sm">
              <a class="btn btn-outline-secondary" routerLink="/accounting/bank-guarantees">
                <i class="fas fa-arrow-left me-1"></i>{{ '::Back' | abpLocalization }}
              </a>
              @if (bg.status === 0) {
                <a class="btn btn-outline-primary" [routerLink]="['/accounting/bank-guarantees', bg.id, 'edit']">
                  <i class="fas fa-pen me-1"></i>{{ '::Edit' | abpLocalization }}
                </a>
                <button class="btn btn-outline-success" (click)="submit()">
                  <i class="fas fa-paper-plane me-1"></i>{{ '::Submit' | abpLocalization }}
                </button>
                <button class="btn btn-outline-danger" (click)="remove()">
                  <i class="fas fa-trash me-1"></i>{{ '::Delete' | abpLocalization }}
                </button>
              }
              @if (bg.status === 1) {
                <button class="btn btn-outline-danger" (click)="cancel()">
                  <i class="fas fa-ban me-1"></i>{{ '::Cancel' | abpLocalization }}
                </button>
              }
            </div>
          </div>
          <div class="card-body">
            <div class="row g-3 mb-3">
              <div class="col-md-4">
                <div class="text-muted small">{{ '::BankGuaranteeNumber' | abpLocalization }}</div>
                <div class="fw-semibold">{{ bg.bankGuaranteeNumber || '—' }}</div>
              </div>
              <div class="col-md-4">
                <div class="text-muted small">{{ '::NameOfBeneficiary' | abpLocalization }}</div>
                <div class="fw-semibold">{{ bg.nameOfBeneficiary || '—' }}</div>
              </div>
              <div class="col-md-4">
                <div class="text-muted small">{{ '::ReferenceOrder' | abpLocalization }}</div>
                <div class="fw-semibold">
                  @if (referenceRoute(bg); as route) {
                    <a [routerLink]="route" class="text-primary text-decoration-none">
                      {{ bg.referenceDocName || bg.referenceDocType }}
                      <i class="fas fa-external-link-alt ms-1 small"></i>
                    </a>
                  } @else {
                    {{ bg.referenceDocName || '—' }}
                  }
                </div>
              </div>
              @if (bg.projectId) {
                <div class="col-md-4">
                  <div class="text-muted small">{{ '::Project' | abpLocalization }}</div>
                  <a [routerLink]="['/projects', bg.projectId]" class="fw-semibold text-primary text-decoration-none">
                    {{ bg.projectName || bg.projectId }}
                    <i class="fas fa-external-link-alt ms-1 small"></i>
                  </a>
                </div>
              }
              <div class="col-md-4">
                <div class="text-muted small">{{ '::MarginMoney' | abpLocalization }}</div>
                <div class="fw-semibold font-monospace">{{ bg.marginMoney | number:'1.2-2' }}</div>
              </div>
              <div class="col-md-4">
                <div class="text-muted small">{{ '::ChargesIncurred' | abpLocalization }}</div>
                <div class="fw-semibold font-monospace">{{ bg.charges | number:'1.2-2' }}</div>
              </div>
            </div>

            <h6 class="border-bottom pb-2 mt-3 mb-3 text-muted small text-uppercase">{{ '::BankAccountInfo' | abpLocalization }}</h6>
            <div class="row g-3 mb-3">
              <div class="col-md-4">
                <div class="text-muted small">{{ '::Bank' | abpLocalization }}</div>
                <div class="fw-semibold">{{ bg.bank || '—' }}</div>
              </div>
              <div class="col-md-4">
                <div class="text-muted small">{{ '::BankAccountNo' | abpLocalization }}</div>
                <div class="fw-semibold font-monospace">{{ bg.bankAccountNumber || '—' }}</div>
              </div>
              <div class="col-md-4">
                <div class="text-muted small">{{ '::Iban' | abpLocalization }}</div>
                <div class="fw-semibold font-monospace">{{ bg.iban || '—' }}</div>
              </div>
              <div class="col-md-4">
                <div class="text-muted small">{{ '::BranchCode' | abpLocalization }}</div>
                <div class="fw-semibold font-monospace">{{ bg.branchCode || '—' }}</div>
              </div>
              <div class="col-md-4">
                <div class="text-muted small">{{ '::SwiftNumber' | abpLocalization }}</div>
                <div class="fw-semibold font-monospace">{{ bg.swiftNumber || '—' }}</div>
              </div>
              <div class="col-md-4">
                <div class="text-muted small">{{ '::FixedDepositNumber' | abpLocalization }}</div>
                <div class="fw-semibold font-monospace">{{ bg.fixedDepositNumber || '—' }}</div>
              </div>
            </div>

            @if (bg.clausesAndConditions) {
              <div class="mt-3">
                <div class="text-muted small">{{ '::ClausesAndConditions' | abpLocalization }}</div>
                <div class="border rounded p-2 bg-light small" style="white-space: pre-wrap;">{{ bg.clausesAndConditions }}</div>
              </div>
            }
          </div>
        </div>

        <app-document-connections documentType="BankGuarantee" [documentId]="bg.id!" />
        <app-activity-log documentType="BankGuarantee" [documentId]="bg.id!" />
      </div>
    } @else {
      <div class="text-center py-5">
        <div class="spinner-border text-primary" role="status"></div>
      </div>
    }
  `,
})
export class BankGuaranteeDetailComponent implements OnInit {
  private route = inject(ActivatedRoute);
  private router = inject(Router, { optional: true });
  private service = inject(BankGuaranteeService);
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);
  private l = inject(LocalizationService);

  protected readonly BankGuaranteeType = BankGuaranteeType;
  entity = signal<BankGuaranteeDto | null>(null);

  ngOnInit(): void {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.load(id);
  }

  private load(id: string): void {
    this.service.get(id).subscribe({
      next: r => this.entity.set(r),
      error: err => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  statusLabel(status: number | undefined): string {
    if (status === 1) return 'Submitted';
    if (status === 4) return 'Cancelled';
    return 'Draft';
  }

  expiryBadge(bg: BankGuaranteeDto): { labelKey: string; cssClass: string } | null {
    if (bg.status !== 1 || !bg.endDate) return null;
    const end = new Date(bg.endDate);
    end.setHours(0, 0, 0, 0);
    const today = new Date();
    today.setHours(0, 0, 0, 0);
    const diffDays = Math.round((end.getTime() - today.getTime()) / (1000 * 60 * 60 * 24));
    if (diffDays < 0) return { labelKey: '::Expired', cssClass: 'bg-danger' };
    if (diffDays <= 30) return { labelKey: '::ExpiringSoon', cssClass: 'bg-warning text-dark' };
    return null;
  }

  referenceRoute(bg: BankGuaranteeDto): string[] | null {
    if (!bg.referenceDocId || !bg.referenceDocType) return null;
    if (bg.referenceDocType === 'SalesOrder') return ['/sales/orders', bg.referenceDocId];
    if (bg.referenceDocType === 'PurchaseOrder') return ['/purchasing/orders', bg.referenceDocId];
    return null;
  }

  submit(): void {
    const id = this.entity()?.id;
    if (!id) return;
    this.confirmation.warn('::SubmitConfirmationMessage', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.service.submit(id).subscribe({
        next: r => {
          this.entity.set(r);
          this.toaster.success(this.l.instant('::SuccessfullySubmitted'));
        },
        error: err => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    });
  }

  cancel(): void {
    const id = this.entity()?.id;
    if (!id) return;
    this.confirmation.warn('::CancelConfirmationMessage', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.service.cancel(id).subscribe({
        next: r => {
          this.entity.set(r);
          this.toaster.success(this.l.instant('::SuccessfullyCancelled'));
        },
        error: err => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    });
  }

  remove(): void {
    const id = this.entity()?.id;
    if (!id) return;
    this.confirmation.warn('::DeleteConfirmationMessage', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.service.delete(id).subscribe({
        next: () => {
          this.toaster.success(this.l.instant('::SuccessfullyDeleted'));
          this.router?.navigate(['/accounting/bank-guarantees']);
        },
        error: err => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    });
  }
}
