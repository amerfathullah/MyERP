import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { LoadingOverlayComponent } from '../../shared/components/loading-overlay/loading-overlay.component';
import { LoanService } from '../../proxy/human-resources/loan.service';
import type { LoanDto } from '../../proxy/human-resources/models';
import { AccountService } from '../../proxy/accounting/account.service';
import { AccountSubType } from '../../proxy/accounting/account-sub-type.enum';
import { FormsModule } from '@angular/forms';
import { StatusBadgeComponent } from '../../shared/components/status-badge/status-badge.component';
import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';

const LOAN_STATUS = ['Draft', 'Sanctioned', 'Disbursed', 'PartiallyRepaid', 'FullyRepaid', 'Cancelled'] as const;
const LOAN_TYPE = ['Term Loan', 'Demand Loan'] as const;
const INTEREST_METHOD = ['Diminishing Balance', 'Flat Rate'] as const;

function addOneMonth(isoDate: string): string {
  const parts = isoDate.split('-').map(Number);
  if (parts.length !== 3 || parts.some(isNaN)) return isoDate;
  const d = new Date(parts[0], parts[1], parts[2]);
  const y = d.getFullYear();
  const m = String(d.getMonth() + 1).padStart(2, '0');
  const day = String(d.getDate()).padStart(2, '0');
  return `${y}-${m}-${day}`;
}

@Component({
  selector: 'app-loan-detail',
  standalone: true,
  imports: [CommonModule, RouterModule, FormsModule, PageModule, LocalizationPipe, LoadingOverlayComponent, StatusBadgeComponent, BreadcrumbComponent, ActivityLogComponent, DocumentConnectionsComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <app-breadcrumb />
    @if (isLoading) { <app-loading-overlay /> }
    @if (!isLoading && loan) {
      <abp-page [title]="loan.loanNumber ?? ('::Loan' | abpLocalization)">
        <!-- Status + Actions -->
        <div class="d-flex justify-content-between align-items-center mb-4">
          <app-status-badge [status]="statusLabel(loan.status)" />
          <div class="btn-group btn-group-sm">
            @if (loan.status === 0) {
              <button class="btn btn-outline-success" (click)="sanction()"><i class="fa fa-check me-1"></i>{{ '::Sanction' | abpLocalization }}</button>
              <button class="btn btn-outline-danger" (click)="cancel()"><i class="fa fa-times me-1"></i>{{ '::Cancel' | abpLocalization }}</button>
            }
            @if (loan.status === 1) {
              <button class="btn btn-outline-primary" (click)="showDisburseModal = true"><i class="fa fa-money-bill-wave me-1"></i>{{ '::Disburse' | abpLocalization }}</button>
              <button class="btn btn-outline-danger" (click)="cancel()"><i class="fa fa-times me-1"></i>{{ '::Cancel' | abpLocalization }}</button>
            }
            @if (loan.status === 2 || loan.status === 3) {
              <button class="btn btn-outline-success" (click)="showRepaymentModal = true"><i class="fa fa-hand-holding-dollar me-1"></i>{{ '::RecordRepayment' | abpLocalization }}</button>
            }
            @if (loan.status === 2 && (loan.totalAmountRepaid ?? 0) === 0) {
              <button class="btn btn-outline-danger" (click)="cancel()"><i class="fa fa-times me-1"></i>{{ '::Cancel' | abpLocalization }}</button>
            }
          </div>
        </div>

        <!-- KPI Cards -->
        <div class="row g-3 mb-4">
          <div class="col-md-3"><div class="card text-center"><div class="card-body py-3">
            <div class="text-muted small">{{ '::LoanAmount' | abpLocalization }}</div>
            <div class="fs-4 fw-bold">{{ loan.loanAmount | number:'1.2-2' }}</div>
          </div></div></div>
          <div class="col-md-3"><div class="card text-center"><div class="card-body py-3">
            <div class="text-muted small">{{ '::Outstanding' | abpLocalization }}</div>
            <div class="fs-4 fw-bold" [class.text-danger]="(loan.outstandingBalance ?? 0) > 0">{{ loan.outstandingBalance | number:'1.2-2' }}</div>
          </div></div></div>
          <div class="col-md-3"><div class="card text-center"><div class="card-body py-3">
            <div class="text-muted small">{{ '::InterestRate' | abpLocalization }}</div>
            <div class="fs-4 fw-bold">{{ loan.annualInterestRate }}%</div>
          </div></div></div>
          <div class="col-md-3"><div class="card text-center"><div class="card-body py-3">
            <div class="text-muted small">{{ '::EMI' | abpLocalization }}</div>
            <div class="fs-4 fw-bold">{{ loan.emi | number:'1.2-2' }}</div>
          </div></div></div>
        </div>

        <!-- Loan Details -->
        <div class="card mb-4"><div class="card-body">
          <h6 class="card-title">{{ '::LoanDetails' | abpLocalization }}</h6>
          <div class="row">
            <div class="col-md-4"><strong>{{ '::Employee' | abpLocalization }}:</strong>
              @if (loan.employeeId) {
                <a [routerLink]="['/hr/employees', loan.employeeId]">{{ loan.employeeName || loan.employeeId }}</a>
              } @else { — }
            </div>
            <div class="col-md-4"><strong>{{ '::LoanType' | abpLocalization }}:</strong> {{ LOAN_TYPE[loan.loanType ?? 0] }}</div>
            <div class="col-md-4"><strong>{{ '::InterestMethod' | abpLocalization }}:</strong> {{ INTEREST_METHOD[loan.interestMethod ?? 0] }}</div>
          </div>
          <div class="row mt-2">
            <div class="col-md-4"><strong>{{ '::Tenure' | abpLocalization }}:</strong> {{ loan.tenureMonths }} {{ '::Months' | abpLocalization }}</div>
            <div class="col-md-4"><strong>{{ '::DisbursementDate' | abpLocalization }}:</strong> {{ loan.disbursementDate | date:'dd/MM/yyyy' }}</div>
            <div class="col-md-4"><strong>{{ '::RepaymentStartDate' | abpLocalization }}:</strong> {{ loan.repaymentStartDate | date:'dd/MM/yyyy' }}</div>
          </div>
        </div></div>

        <!-- Repayment Schedule -->
        @if (loan.schedule && loan.schedule.length > 0) {
          <div class="card mb-4"><div class="card-body">
            <h6 class="card-title">{{ '::RepaymentSchedule' | abpLocalization }}</h6>
            <div class="table-responsive">
              <table class="table table-sm mb-0">
                <thead><tr>
                  <th>#</th>
                  <th>{{ '::DueDate' | abpLocalization }}</th>
                  <th class="text-end">{{ '::Principal' | abpLocalization }}</th>
                  <th class="text-end">{{ '::Interest' | abpLocalization }}</th>
                  <th class="text-end">{{ '::Total' | abpLocalization }}</th>
                  <th class="text-end">{{ '::Outstanding' | abpLocalization }}</th>
                  <th>{{ '::Status' | abpLocalization }}</th>
                </tr></thead>
                <tbody>
                  @for (entry of loan.schedule; let i = $index; track i) {
                    <tr [class.table-success]="entry.isPaid">
                      <td>{{ i + 1 }}</td>
                      <td>{{ entry.paymentDate | date:'dd/MM/yyyy' }}</td>
                      <td class="text-end">{{ entry.principalAmount | number:'1.2-2' }}</td>
                      <td class="text-end">{{ entry.interestAmount | number:'1.2-2' }}</td>
                      <td class="text-end fw-bold">{{ entry.totalPayment | number:'1.2-2' }}</td>
                      <td class="text-end">{{ entry.outstandingBalance | number:'1.2-2' }}</td>
                      <td>
                        @if (entry.isPaid) { <span class="badge bg-success">{{ '::Paid' | abpLocalization }}</span> }
                        @else { <span class="badge bg-warning text-dark">{{ '::Pending' | abpLocalization }}</span> }
                      </td>
                    </tr>
                  }
                </tbody>
              </table>
            </div>
          </div></div>
        }

        <!-- Document Connections -->
        <app-document-connections documentType="Loan" [documentId]="loan.id!" />

        <!-- Activity Log -->
        <app-activity-log documentType="Loan" [documentId]="loan.id!" />

        <!-- Disburse Modal -->
        @if (showDisburseModal) {
          <div class="modal show d-block" style="background: rgba(0,0,0,0.5)">
            <div class="modal-dialog"><div class="modal-content">
              <div class="modal-header"><h5 class="modal-title">{{ '::DisburseLoan' | abpLocalization }}</h5>
                <button class="btn-close" (click)="showDisburseModal = false"></button>
              </div>
              <div class="modal-body">
                <div class="mb-3">
                  <label class="form-label">{{ '::DisbursementDate' | abpLocalization }}</label>
                  <input type="date" class="form-control" [(ngModel)]="disburseDate" />
                </div>
                <div class="mb-3">
                  <label class="form-label">{{ '::RepaymentStartDate' | abpLocalization }}</label>
                  <input type="date" class="form-control" [(ngModel)]="repaymentStartDate" />
                </div>
                <div class="mb-3">
                  <label class="form-label">{{ '::PaymentAccount' | abpLocalization }}</label>
                  <select class="form-select" [(ngModel)]="paymentAccountId">
                    <option value="">-- {{ '::SelectAccount' | abpLocalization }} --</option>
                    @for (a of paymentAccounts; track a.id) {
                      <option [value]="a.id">{{ a.accountCode }} — {{ a.accountName }}</option>
                    }
                  </select>
                </div>
              </div>
              <div class="modal-footer">
                <button class="btn btn-secondary btn-sm" (click)="showDisburseModal = false">{{ '::Close' | abpLocalization }}</button>
                <button class="btn btn-primary btn-sm" (click)="disburse()">{{ '::ConfirmDisburse' | abpLocalization }}</button>
              </div>
            </div></div>
          </div>
        }

        <!-- Repayment Modal -->
        @if (showRepaymentModal) {
          <div class="modal show d-block" style="background: rgba(0,0,0,0.5)">
            <div class="modal-dialog"><div class="modal-content">
              <div class="modal-header"><h5 class="modal-title">{{ '::RecordRepayment' | abpLocalization }}</h5>
                <button class="btn-close" (click)="showRepaymentModal = false"></button>
              </div>
              <div class="modal-body">
                <div class="mb-3">
                  <label class="form-label">{{ '::PaymentDate' | abpLocalization }}</label>
                  <input type="date" class="form-control" [(ngModel)]="repaymentDate" />
                </div>
                <div class="mb-3">
                  <label class="form-label">{{ '::Amount' | abpLocalization }}</label>
                  <input type="number" class="form-control" [(ngModel)]="repaymentAmount" min="0.01" step="0.01" />
                </div>
                <div class="mb-3">
                  <label class="form-label">{{ '::PaymentAccount' | abpLocalization }}</label>
                  <select class="form-select" [(ngModel)]="paymentAccountId">
                    <option value="">-- {{ '::SelectAccount' | abpLocalization }} --</option>
                    @for (a of paymentAccounts; track a.id) {
                      <option [value]="a.id">{{ a.accountCode }} — {{ a.accountName }}</option>
                    }
                  </select>
                </div>
              </div>
              <div class="modal-footer">
                <button class="btn btn-secondary btn-sm" (click)="showRepaymentModal = false">{{ '::Close' | abpLocalization }}</button>
                <button class="btn btn-success btn-sm" (click)="recordRepayment()">{{ '::RecordPayment' | abpLocalization }}</button>
              </div>
            </div></div>
          </div>
        }
      </abp-page>
    }
  `
})
export class LoanDetailComponent implements OnInit {
  private route = inject(ActivatedRoute);
  private router = inject(Router);
  private loanService = inject(LoanService);
  private accountService = inject(AccountService, { optional: true });
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);

  loan: LoanDto | null = null;
  isLoading = false;
  showDisburseModal = false;
  showRepaymentModal = false;
  disburseDate = todayLocalDate();
  repaymentStartDate = addOneMonth(todayLocalDate());
  repaymentDate = todayLocalDate();
  repaymentAmount = 0;
  paymentAccountId = '';
  paymentAccounts: { id: string; accountCode: string; accountName: string }[] = [];

  LOAN_TYPE = LOAN_TYPE;
  INTEREST_METHOD = INTEREST_METHOD;

  ngOnInit() {
    const id = this.route.snapshot.paramMap.get('id');
    if (id) this.load(id);
  }

  load(id: string) {
    this.isLoading = true;
    this.loanService.get(id).subscribe({
      next: loan => {
        this.loan = loan;
        this.isLoading = false;
        this.repaymentAmount = loan.emi ?? 0;
        if (loan.companyId) {
          this.loadPaymentAccounts(loan.companyId);
        }
      },
      error: (err: any) => {
        this.isLoading = false;
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      }
    });
  }

  private loadPaymentAccounts(companyId: string) {
    this.accountService?.getList({ companyId, maxResultCount: 500, skipCount: 0, sorting: '' } as any).subscribe(r => {
      this.paymentAccounts = (r.items ?? [])
        .filter((a: any) =>
          !a.isGroup
          && (a.accountSubType === AccountSubType.BankAccount || a.accountSubType === AccountSubType.CashAccount)
          && (!a.companyId || a.companyId === companyId))
        .map((a: any) => ({ id: a.id, accountCode: a.accountCode ?? '', accountName: a.accountName ?? '' }));
      if (!this.paymentAccountId && this.paymentAccounts.length > 0) {
        this.paymentAccountId = this.paymentAccounts[0].id;
      }
    });
  }

  statusLabel(status: number | undefined): string { return LOAN_STATUS[status ?? 0]; }

  sanction() {
    this.loanService.sanction(this.loan!.id!).subscribe({
      next: () => { this.toaster.success('::SuccessfullyUpdated'); this.load(this.loan!.id!); },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
    });
  }

  disburse() {
    this.loanService.disburse(this.loan!.id!, {
      disbursementDate: this.disburseDate,
      repaymentStartDate: this.repaymentStartDate || addOneMonth(this.disburseDate),
      paymentAccountId: this.paymentAccountId || null,
    }).subscribe({
      next: () => { this.showDisburseModal = false; this.toaster.success('::SuccessfullyDisbursed'); this.load(this.loan!.id!); },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
    });
  }

  recordRepayment() {
    this.loanService.recordRepayment(this.loan!.id!, {
      paymentDate: this.repaymentDate,
      principalAmount: 0,
      interestAmount: 0,
      totalAmount: Number(this.repaymentAmount ?? 0),
      paymentAccountId: this.paymentAccountId || null,
    }).subscribe({
      next: () => { this.showRepaymentModal = false; this.toaster.success('::SuccessfullyCreated'); this.load(this.loan!.id!); },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
    });
  }

  cancel() {
    this.confirmation.warn('::CancelConfirmation', '::AreYouSure').subscribe((status) => {
      if (status !== Confirmation.Status.confirm) return;
      this.loanService.cancel(this.loan!.id!).subscribe({
        next: () => { this.toaster.success('::SuccessfullyCancelled'); this.load(this.loan!.id!); },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    });
  }
}
