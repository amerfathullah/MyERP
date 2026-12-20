import { Component, OnInit, inject, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterModule } from '@angular/router';
import { FormsModule } from '@angular/forms';
import { ConfirmationService, Confirmation, ToasterService } from '@abp/ng.theme.shared';
import { LocalizationPipe } from '@abp/ng.core';
import { BankAccountBalanceService } from '../../proxy/accounting/bank-account-balance.service';
import { BankAccountService } from '../../proxy/accounting/bank-account.service';
import { BankAccountBalanceDto, BankAccountDto } from '../../proxy/accounting/models';
import { CompanyContextService } from '../../shared/services/company-context.service';

@Component({
  selector: 'app-bank-account-balance-list',
  standalone: true,
  imports: [CommonModule, RouterModule, FormsModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="card">
      <div class="card-header d-flex justify-content-between align-items-center">
        <h5 class="card-title mb-0">{{ '::BankAccountBalances' | abpLocalization }}</h5>
        <a routerLink="/accounting/bank-account-balances/new" class="btn btn-primary btn-sm">{{ '::NewBalanceSnapshot' | abpLocalization }}</a>
      </div>
      <div class="card-body">
        <div class="row mb-3">
          <div class="col-md-4">
            <select class="form-select form-select-sm" [(ngModel)]="bankAccountId" (ngModelChange)="load()">
              <option [ngValue]="undefined">{{ '::AllBankAccounts' | abpLocalization }}</option>
              @for (acc of bankAccounts; track acc.id) {
                <option [ngValue]="acc.id">{{ acc.accountName }}</option>
              }
            </select>
          </div>
        </div>

        <table class="table table-bordered table-hover">
          <thead class="table-light">
            <tr>
              <th>{{ '::BankAccount' | abpLocalization }}</th>
              <th>{{ '::Company' | abpLocalization }}</th>
              <th>{{ '::Date' | abpLocalization }}</th>
              <th class="text-end">{{ '::Balance' | abpLocalization }}</th>
              <th class="text-end">{{ '::Actions' | abpLocalization }}</th>
            </tr>
          </thead>
          <tbody>
            @for (item of items; track item.id) {
              <tr>
                <td>
                  <a [routerLink]="['/accounting/bank-account-balances', item.id, 'edit']" class="fw-semibold">
                    {{ item.bankAccountName }}
                  </a>
                </td>
                <td>{{ item.companyName || '—' }}</td>
                <td>{{ item.date | date:'mediumDate' }}</td>
                <td class="text-end">{{ item.balance | number:'1.2-2' }}</td>
                <td class="text-end">
                  <a [routerLink]="['/accounting/bank-account-balances', item.id, 'edit']" class="btn btn-sm btn-outline-primary me-2">{{ '::Edit' | abpLocalization }}</a>
                  <button class="btn btn-sm btn-outline-danger" (click)="delete(item)">{{ '::Delete' | abpLocalization }}</button>
                </td>
              </tr>
            } @empty {
              <tr>
                <td colspan="5" class="text-center text-muted py-4">{{ '::NoBalanceSnapshotsRecorded' | abpLocalization }}</td>
              </tr>
            }
          </tbody>
        </table>
      </div>
    </div>
  `
})
export class BankAccountBalanceListComponent implements OnInit {
  private service = inject(BankAccountBalanceService);
  private bankAccountService = inject(BankAccountService);
  private companyContext = inject(CompanyContextService);
  private confirmation = inject(ConfirmationService);
  private toaster = inject(ToasterService);

  items: BankAccountBalanceDto[] = [];
  bankAccounts: BankAccountDto[] = [];
  bankAccountId?: string;

  ngOnInit() {
    const cid = this.companyContext.currentCompanyId() || '';
    this.bankAccountService.getList({ companyId: cid || undefined, maxResultCount: 200, skipCount: 0 } as any).subscribe(res => {
      this.bankAccounts = (res.items ?? []).filter(
        ba => !cid || !ba.companyId || ba.companyId === cid
      );
    });
    this.load();
  }

  load(): void {
    this.service.getList({ bankAccountId: this.bankAccountId, maxResultCount: 200, skipCount: 0 } as any).subscribe(res => {
      this.items = res.items ?? [];
    });
  }

  delete(item: BankAccountBalanceDto): void {
    this.confirmation.warn('::AreYouSure', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.service.delete(item.id!).subscribe({
        next: () => {
          this.toaster.success('::SuccessfullyDeleted');
          this.load();
        },
        error: (err: any) => this.toaster.error(this.extractErrorMessage(err, '::Failed')),
      });
    });
  }

  private extractErrorMessage(err: any, fallback: string): string {
    return err?.error?.error?.data?.detail
      || err?.error?.error?.data?.reason
      || err?.error?.error?.message
      || fallback;
  }
}
