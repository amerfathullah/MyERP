import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { Router, RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { ExpenseClaimService } from '../../proxy/human-resources';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { EmployeeService } from '../../proxy/human-resources/employee.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { PaymentEntryService } from '../../proxy/accounting/payment-entry.service';
import { AccountType } from '../../proxy/accounting/account-type.enum';
import { DocumentStatus } from '../../proxy/core/document-status.enum';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';

@Component({
  selector: 'app-expense-claim-form',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterModule, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::NewExpenseClaim' | abpLocalization">
      <div class="card"><div class="card-body">
        <div class="row mb-3">
          <div class="col-md-4">
            <label class="form-label">{{ '::Employee' | abpLocalization }}</label>
            <select class="form-select" (ngModelChange)="isDirty=true" [(ngModel)]="form.employeeId">
              <option value="">-- {{ '::SelectEmployee' | abpLocalization }} --</option>
              @for (e of employees(); track e.id) {
                <option [value]="e.id">{{ e.name }}</option>
              }
            </select>
          </div>
          <div class="col-md-2">
            <label class="form-label">{{ '::Date' | abpLocalization }}</label>
            <input type="date" class="form-control" (ngModelChange)="isDirty=true" [(ngModel)]="form.postingDate" />
          </div>
          <div class="col-md-3">
            <label class="form-label">{{ '::Type' | abpLocalization }}</label>
            <select class="form-select" (ngModelChange)="isDirty=true" [(ngModel)]="form.expenseType">
              <option value="Travel">{{ '::Travel' | abpLocalization }}</option>
              <option value="Food">{{ '::Food' | abpLocalization }}</option>
              <option value="Accommodation">{{ '::Accommodation' | abpLocalization }}</option>
              <option value="Transportation">{{ '::Transportation' | abpLocalization }}</option>
              <option value="Other">{{ '::Other' | abpLocalization }}</option>
            </select>
          </div>
          <div class="col-md-3">
            <label class="form-label">{{ '::PayableAccount' | abpLocalization }}</label>
            <select class="form-select" (ngModelChange)="isDirty=true" [(ngModel)]="form.payableAccountId">
              <option value="">-- {{ '::SelectAccount' | abpLocalization }} --</option>
              @for (a of payableAccounts(); track a.id) {
                <option [value]="a.id">{{ a.accountCode }} — {{ a.accountName }}</option>
              }
            </select>
          </div>
        </div>
        <div class="row mb-3">
          <div class="col-md-6">
            <label class="form-label">{{ '::EmployeeAdvance' | abpLocalization }}</label>
            <select class="form-select" [(ngModel)]="form.advancePaymentEntryId" (ngModelChange)="onAdvanceSelected($event)">
              <option value="">-- {{ '::SelectAdvance' | abpLocalization }} --</option>
              @for (adv of getEmployeeAdvances(); track adv.id) {
                <option [value]="adv.id">{{ adv.paymentNumber }} ({{ adv.paidAmount | number:'1.2-2' }})</option>
              }
            </select>
          </div>
          <div class="col-md-3">
            <label class="form-label">{{ '::AdvanceAmount' | abpLocalization }}</label>
            <input type="number" class="form-control" min="0" step="0.01" (ngModelChange)="isDirty=true" [(ngModel)]="form.advanceAmount" />
          </div>
        </div>

        <h6 class="mb-2">{{ '::Expenses' | abpLocalization }}</h6>
        <table class="table table-sm">
          <thead><tr>
            <th>{{ '::Date' | abpLocalization }}</th>
            <th>{{ '::Description' | abpLocalization }}</th>
            <th>{{ '::ExpenseAccount' | abpLocalization }}</th>
            <th>{{ '::Amount' | abpLocalization }}</th>
            <th></th>
          </tr></thead>
          <tbody>
            @for (exp of form.expenses; track $index) {
              <tr>
                <td><input type="date" class="form-control form-control-sm" (ngModelChange)="isDirty=true" [(ngModel)]="exp.expenseDate" /></td>
                <td><input class="form-control form-control-sm" (ngModelChange)="isDirty=true" [(ngModel)]="exp.description" /></td>
                <td>
                  <select class="form-select form-select-sm" (ngModelChange)="isDirty=true" [(ngModel)]="exp.expenseAccountId">
                    <option value="">-- {{ '::SelectAccount' | abpLocalization }} --</option>
                    @for (a of expenseAccounts(); track a.id) {
                      <option [value]="a.id">{{ a.accountCode }} — {{ a.accountName }}</option>
                    }
                  </select>
                </td>
                <td><input type="number" class="form-control form-control-sm" min="0" step="0.01" (ngModelChange)="isDirty=true" [(ngModel)]="exp.amount" /></td>
                <td><button class="btn btn-sm btn-outline-danger" (click)="removeExpense($index)"><i class="fa fa-trash"></i></button></td>
              </tr>
            }
          </tbody>
        </table>
        <button class="btn btn-sm btn-outline-primary mb-3" (click)="addExpense()">
          <i class="fa fa-plus me-1"></i>{{ '::AddItem' | abpLocalization }}
        </button>

        <div class="d-flex justify-content-between align-items-center">
          <div>
            <span class="fw-bold">{{ '::Total' | abpLocalization }}: {{ getTotal() | number:'1.2-2' }}</span>
            @if ((form.advanceAmount || 0) > 0) {
              <span class="ms-3 text-muted small">
                {{ '::NetReimbursable' | abpLocalization }}: <strong>{{ getNetReimbursable() | number:'1.2-2' }}</strong>
              </span>
            }
          </div>
          <div class="d-flex gap-2">
            <button class="btn btn-secondary" routerLink="/hr/expense-claims">{{ '::Cancel' | abpLocalization }}</button>
            <button class="btn btn-primary" (click)="save()" [disabled]="saving">
              <i class="fa fa-save me-1"></i>{{ '::Save' | abpLocalization }}
            </button>
          </div>
        </div>
      </div></div>
    </abp-page>
  `,
})
export class ExpenseClaimFormComponent implements OnInit {
  private expenseClaimService = inject(ExpenseClaimService);
  private router = inject(Router);
  private companyContext = inject(CompanyContextService);
  private employeeService = inject(EmployeeService);
  private accountService = inject(AccountService, { optional: true });
  private paymentEntryService = inject(PaymentEntryService, { optional: true });
  private toaster = inject(ToasterService);

  saving = false;
  isDirty = false;
  employees = signal<{ id: string; name: string }[]>([]);
  expenseAccounts = signal<{ id: string; accountCode: string; accountName: string }[]>([]);
  payableAccounts = signal<{ id: string; accountCode: string; accountName: string }[]>([]);
  employeeAdvances = signal<{ id: string; paymentNumber: string; partyId?: string; paidAmount: number }[]>([]);
  form: any = {
    employeeId: '',
    postingDate: todayLocalDate(),
    expenseType: 'Travel',
    payableAccountId: '',
    advancePaymentEntryId: '',
    advanceAmount: 0,
    expenses: [{ expenseDate: '', description: '', amount: 0, expenseAccountId: '' }]
  };

  ngOnInit(): void {
    const companyId = this.companyContext.currentCompanyId() || undefined;
    this.employeeService.getList({ companyId, maxResultCount: 200 } as any).subscribe(r =>
      this.employees.set((r.items ?? []).map((e: any) => ({ id: e.id, name: `${e.firstName} ${e.lastName}`.trim() })))
    );
    this.accountService?.getList({ companyId, maxResultCount: 500, skipCount: 0, sorting: '' } as any).subscribe(r => {
      const leaf = (r.items ?? []).filter((a: any) => !a.isGroup && (!companyId || !a.companyId || a.companyId === companyId));
      this.expenseAccounts.set(
        leaf.filter((a: any) => a.accountType === AccountType.Expense)
          .map((a: any) => ({ id: a.id, accountCode: a.accountCode ?? '', accountName: a.accountName ?? '' }))
      );
      this.payableAccounts.set(
        leaf.filter((a: any) => a.accountType === AccountType.Liability)
          .map((a: any) => ({ id: a.id, accountCode: a.accountCode ?? '', accountName: a.accountName ?? '' }))
      );
    });
    this.paymentEntryService?.getList({ companyId, maxResultCount: 200, skipCount: 0 } as any).subscribe(r => {
      const advances = (r.items ?? [])
        .filter((p: any) => p.partyType === 'Employee' && p.status !== DocumentStatus.Cancelled && (p.paidAmount ?? 0) > 0)
        .map((p: any) => ({ id: p.id, paymentNumber: p.paymentNumber || p.id, partyId: p.partyId, paidAmount: p.paidAmount ?? 0 }));
      this.employeeAdvances.set(advances);
    });
  }

  getEmployeeAdvances() {
    const empId = this.form.employeeId;
    const all = this.employeeAdvances();
    return empId ? all.filter(a => !a.partyId || a.partyId === empId) : all;
  }

  onAdvanceSelected(advanceId: string): void {
    this.isDirty = true;
    if (!advanceId) {
      this.form.advanceAmount = 0;
      return;
    }
    const adv = this.employeeAdvances().find(a => a.id === advanceId);
    if (adv) {
      const total = this.getTotal();
      this.form.advanceAmount = total > 0 ? Math.min(adv.paidAmount, total) : adv.paidAmount;
    }
  }

  getNetReimbursable(): number {
    return Math.max(0, this.getTotal() - (Number(this.form.advanceAmount) || 0));
  }

  addExpense() { this.form.expenses.push({ expenseDate: '', description: '', amount: 0, expenseAccountId: '' }); this.isDirty = true; }
  removeExpense(i: number) { this.form.expenses.splice(i, 1); this.isDirty = true; }
  getTotal(): number { return this.form.expenses.reduce((s: number, e: any) => s + (e.amount || 0), 0); }

  save() {
    this.saving = true;
    const selectedEmp = this.employees().find(e => e.id === this.form.employeeId);
    const dto = {
      companyId: this.companyContext.currentCompanyId(),
      employeeId: this.form.employeeId || undefined,
      employeeName: selectedEmp?.name || undefined,
      postingDate: this.form.postingDate,
      expenseType: this.form.expenseType,
      payableAccountId: this.form.payableAccountId || null,
      advancePaymentEntryId: this.form.advancePaymentEntryId || null,
      advanceAmount: Number(this.form.advanceAmount) || 0,
      expenses: this.form.expenses
        .filter((e: any) => e.description)
        .map((e: any) => ({
          expenseDate: e.expenseDate || this.form.postingDate,
          description: e.description,
          amount: e.amount || 0,
          expenseAccountId: e.expenseAccountId || null,
        }))
    };
    this.expenseClaimService.create(dto).subscribe({
      next: () => { this.isDirty = false; this.router.navigate(['/hr/expense-claims']); },
      error: (err) => {
        this.saving = false;
        this.toaster.error(extractAbpErrorMessage(err, '::FailedToSaveExpenseClaim'));
      }
    });
  }

  hasUnsavedChanges(): boolean { return this.isDirty && !this.saving; }
}
