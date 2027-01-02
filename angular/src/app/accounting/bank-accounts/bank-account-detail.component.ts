import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { LocalizationPipe } from '@abp/ng.core';
import { BankAccountService } from '../../proxy/accounting/bank-account.service';
import { BankAccountBalanceService } from '../../proxy/accounting/bank-account-balance.service';
import type { BankAccountBalanceDto, BankAccountDto } from '../../proxy/accounting/models';
import { ToasterService, ConfirmationService, Confirmation } from '@abp/ng.theme.shared';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { ActivityLogComponent } from '../../shared/components/activity-log/activity-log.component';
import { DocumentConnectionsComponent } from '../../shared/components/document-connections/document-connections.component';

@Component({
  selector: 'app-bank-account-detail',
  standalone: true,
  imports: [CommonModule, RouterModule, LocalizationPipe, ActivityLogComponent, DocumentConnectionsComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    @if (account()) {
      <div class="card">
        <div class="card-header d-flex justify-content-between align-items-center">
          <h5 class="mb-0">
            <i class="bi bi-bank me-2"></i>{{ account()!.accountName }}
            @if (account()!.isDefault) {
              <span class="badge bg-warning ms-2">Default</span>
            }
            @if (account()!.isDisabled) {
              <span class="badge bg-secondary ms-2">Disabled</span>
            }
          </h5>
          <div class="btn-group btn-group-sm">
            <a [routerLink]="['edit']" class="btn btn-outline-primary">
              <i class="bi bi-pencil me-1"></i>{{ 'MyERP::Edit' | abpLocalization }}
            </a>
            @if (!account()!.isDefault && !account()!.isDisabled) {
              <button class="btn btn-outline-warning" (click)="setDefault()">
                <i class="bi bi-star me-1"></i>{{ 'MyERP::SetAsDefault' | abpLocalization }}
              </button>
            }
            @if (!account()!.isDisabled) {
              <button class="btn btn-outline-danger" (click)="disable()">
                <i class="bi bi-x-circle me-1"></i>{{ 'MyERP::Disable' | abpLocalization }}
              </button>
            }
            <button class="btn btn-outline-danger" (click)="deleteAccount()">
              <i class="bi bi-trash me-1"></i>{{ 'MyERP::Delete' | abpLocalization }}
            </button>
          </div>
        </div>
        <div class="card-body">
          <div class="row mb-4">
            <div class="col-md-4">
              <label class="form-label text-muted small">{{ 'MyERP::BankName' | abpLocalization }}</label>
              <div class="fw-medium">{{ account()!.bankName }}</div>
            </div>
            <div class="col-md-4">
              <label class="form-label text-muted small">{{ 'MyERP::BankAccountNo' | abpLocalization }}</label>
              <div class="font-monospace">{{ account()!.bankAccountNo || '—' }}</div>
            </div>
            <div class="col-md-4">
              <label class="form-label text-muted small">{{ 'MyERP::Currency' | abpLocalization }}</label>
              <div>{{ account()!.currencyCode }}</div>
            </div>
          </div>
          <div class="row mb-4">
            <div class="col-md-4">
              <label class="form-label text-muted small">{{ 'MyERP::Iban' | abpLocalization }}</label>
              <div class="font-monospace">{{ account()!.iban || '—' }}</div>
            </div>
            <div class="col-md-4">
              <label class="form-label text-muted small">{{ 'MyERP::SwiftCode' | abpLocalization }}</label>
              <div>{{ account()!.swiftCode || '—' }}</div>
            </div>
            <div class="col-md-4">
              <label class="form-label text-muted small">{{ 'MyERP::BranchCode' | abpLocalization }}</label>
              <div>{{ account()!.branchCode || '—' }}</div>
            </div>
          </div>
          <div class="row">
            <div class="col-md-4">
              <label class="form-label text-muted small">{{ 'MyERP::IsCompanyAccount' | abpLocalization }}</label>
              <div>{{ account()!.isCompanyAccount ? 'Yes' : 'No' }}</div>
            </div>
            @if (account()!.isCreditCard) {
              <div class="col-md-4">
                <label class="form-label text-muted small">{{ '::Type' | abpLocalization }}</label>
                <div><span class="badge bg-info">Credit Card</span></div>
              </div>
            }
            @if (account()!.partyType) {
              <div class="col-md-4">
                <label class="form-label text-muted small">{{ 'MyERP::PartyType' | abpLocalization }}</label>
                <div>{{ account()!.partyType }} — {{ account()!.partyId }}</div>
              </div>
            }
          </div>
        </div>
      </div>

      <div class="card mt-3">
        <div class="card-header">
          <h6 class="mb-0"><i class="bi bi-graph-up me-2"></i>{{ '::BalanceHistory' | abpLocalization }}</h6>
        </div>
        <div class="card-body p-0">
          @if (balances().length === 0) {
            <div class="text-center text-muted small py-3">{{ '::NoBalanceRecords' | abpLocalization }}</div>
          } @else {
            <table class="table table-sm table-hover mb-0">
              <thead class="table-light">
                <tr>
                  <th>{{ '::Date' | abpLocalization }}</th>
                  <th class="text-end">{{ '::Balance' | abpLocalization }}</th>
                </tr>
              </thead>
              <tbody>
                @for (bal of balances(); track bal.id ?? $index) {
                  <tr>
                    <td>{{ bal.date | date:'dd/MM/yyyy' }}</td>
                    <td class="text-end font-monospace fw-semibold">{{ bal.balance | number:'1.2-2' }}</td>
                  </tr>
                }
              </tbody>
            </table>
          }
        </div>
      </div>

      @if (account()!.id) {
        <app-document-connections documentType="BankAccount" [documentId]="account()!.id!" />
        <app-activity-log documentType="BankAccount" [documentId]="account()!.id!" />
      }
    }
  `,
})
export class BankAccountDetailComponent implements OnInit {
  private route = inject(ActivatedRoute);
  private router = inject(Router);
  private service = inject(BankAccountService);
  private balanceService = inject(BankAccountBalanceService);
  private toaster = inject(ToasterService);
  private confirmation = inject(ConfirmationService);

  account = signal<BankAccountDto | null>(null);
  balances = signal<BankAccountBalanceDto[]>([]);

  ngOnInit() {
    const id = this.route.snapshot.paramMap.get('id')!;
    this.service.get(id).subscribe({ next: (a) => this.account.set(a) });
    this.balanceService.getAllList(id).subscribe({
      next: (list) => this.balances.set(list ?? []),
      error: (err: any) => { this.balances.set([]); this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); },
    });
  }

  setDefault() {
    this.service.setAsDefault(this.account()!.id).subscribe({
      next: (a) => {
        this.account.set(a);
        this.toaster.success('MyERP::SuccessfullyUpdated');
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  disable() {
    this.confirmation.warn('MyERP::AreYouSure', 'MyERP::AreYouSure').subscribe((status) => {
      if (status === Confirmation.Status.confirm) {
        this.service.disable(this.account()!.id).subscribe({
          next: (a) => {
            this.account.set(a);
            this.toaster.success('MyERP::SuccessfullyUpdated');
          },
          error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
        });
      }
    });
  }

  deleteAccount() {
    this.confirmation.warn('MyERP::AreYouSure', 'MyERP::AreYouSure').subscribe((status) => {
      if (status === Confirmation.Status.confirm) {
        this.service.delete(this.account()!.id).subscribe({
          next: () => {
            this.toaster.success('MyERP::SuccessfullyDeleted');
            this.router.navigate(['..'], { relativeTo: this.route });
          },
          error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
        });
      }
    });
  }
}
