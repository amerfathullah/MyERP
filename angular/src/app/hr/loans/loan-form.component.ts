import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ReactiveFormsModule, FormBuilder, Validators } from '@angular/forms';
import { Router, RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { LoanService } from '../../proxy/human-resources/loan.service';
import type { CreateLoanDto } from '../../proxy/human-resources/models';
import { EmployeeService } from '../../proxy/human-resources/employee.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { AccountType } from '../../proxy/accounting/account-type.enum';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { AutoValidationDirective } from '../../shared/directives/auto-validation.directive';
import { SaveShortcutDirective } from '../../shared/directives/save-shortcut.directive';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-loan-form',
  standalone: true,
  imports: [CommonModule, ReactiveFormsModule, RouterModule, PageModule, LocalizationPipe, AutoValidationDirective, SaveShortcutDirective],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::NewLoan' | abpLocalization">
      <form [formGroup]="form" (appSaveShortcut)="save()">
        <div class="card mb-3"><div class="card-body">
          <h6 class="card-title">{{ '::LoanDetails' | abpLocalization }}</h6>
          <div class="row g-3">
            <div class="col-md-6">
              <label class="form-label">{{ '::Employee' | abpLocalization }}</label>
              <select class="form-select" formControlName="employeeId">
                <option value="">{{ '::SelectEmployee' | abpLocalization }}</option>
                @for (emp of employees; track emp.id) {
                  <option [value]="emp.id">{{ emp.firstName }} {{ emp.lastName }}</option>
                }
              </select>
            </div>
            <div class="col-md-6">
              <label class="form-label">{{ '::LoanType' | abpLocalization }}</label>
              <select class="form-select" formControlName="loanType">
                <option [ngValue]="0">Term Loan</option>
                <option [ngValue]="1">Demand Loan</option>
              </select>
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ '::LoanAmount' | abpLocalization }}</label>
              <input type="number" class="form-control" formControlName="loanAmount" step="0.01" />
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ '::InterestRate' | abpLocalization }} (%)</label>
              <input type="number" class="form-control" formControlName="annualInterestRate" step="0.01" />
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ '::InterestMethod' | abpLocalization }}</label>
              <select class="form-select" formControlName="interestMethod">
                <option [ngValue]="0">Diminishing Balance</option>
                <option [ngValue]="1">Flat Rate</option>
              </select>
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ '::Tenure' | abpLocalization }} (months)</label>
              <input type="number" class="form-control" formControlName="tenureMonths" min="1" />
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ '::GracePeriod' | abpLocalization }} (months)</label>
              <input type="number" class="form-control" formControlName="gracePeriodMonths" min="0" />
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ '::PenaltyRate' | abpLocalization }} (%)</label>
              <input type="number" class="form-control" formControlName="penaltyRate" step="0.01" min="0" />
            </div>
            <div class="col-md-6">
              <label class="form-label">{{ '::LoanAccount' | abpLocalization }}</label>
              <select class="form-select" formControlName="loanAccountId">
                <option value="">-- {{ '::SelectAccount' | abpLocalization }} --</option>
                @for (acc of loanAccounts; track acc.id) {
                  <option [value]="acc.id">{{ acc.accountCode }} — {{ acc.accountName }}</option>
                }
              </select>
            </div>
            <div class="col-md-6">
              <label class="form-label">{{ '::InterestIncomeAccount' | abpLocalization }}</label>
              <select class="form-select" formControlName="interestIncomeAccountId">
                <option value="">-- {{ '::SelectAccount' | abpLocalization }} --</option>
                @for (acc of incomeAccounts; track acc.id) {
                  <option [value]="acc.id">{{ acc.accountCode }} — {{ acc.accountName }}</option>
                }
              </select>
            </div>
          </div>
        </div></div>

        <div class="d-flex justify-content-end gap-2">
          <button type="button" class="btn btn-outline-secondary" routerLink="/hr/loans">{{ '::Cancel' | abpLocalization }}</button>
          <button type="button" class="btn btn-primary" (click)="save()" [disabled]="!form.valid || saving">
            <i class="fa fa-save me-1"></i>{{ '::Save' | abpLocalization }}
          </button>
        </div>
      </form>
    </abp-page>
  `
})
export class LoanFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private router = inject(Router);
  private loanService = inject(LoanService);
  private employeeService = inject(EmployeeService);
  private accountService = inject(AccountService, { optional: true });
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);

  employees: any[] = [];
  loanAccounts: { id: string; accountCode: string; accountName: string }[] = [];
  incomeAccounts: { id: string; accountCode: string; accountName: string }[] = [];
  saving = false;

  form = this.fb.group({
    employeeId: ['', Validators.required],
    loanType: [0],
    loanAmount: [0, [Validators.required, Validators.min(1)]],
    annualInterestRate: [0, [Validators.required, Validators.min(0)]],
    interestMethod: [0],
    tenureMonths: [12, [Validators.required, Validators.min(1)]],
    gracePeriodMonths: [0, [Validators.min(0)]],
    penaltyRate: [0, [Validators.min(0)]],
    loanAccountId: [''],
    interestIncomeAccountId: [''],
  });

  ngOnInit() {
    const companyId = this.companyContext.currentCompanyId() || undefined;
    this.employeeService.getList({ companyId, skipCount: 0, maxResultCount: 500, sorting: '' } as any).subscribe({
      next: res => { this.employees = res.items ?? []; }
    });
    this.accountService?.getList({ companyId, skipCount: 0, maxResultCount: 500, sorting: '' } as any).subscribe({
      next: res => {
        const leaf = (res.items ?? []).filter((a: any) => !a.isGroup && (!companyId || !a.companyId || a.companyId === companyId));
        this.loanAccounts = leaf
          .filter((a: any) => a.accountType === AccountType.Asset)
          .map((a: any) => ({ id: a.id, accountCode: a.accountCode ?? '', accountName: a.accountName ?? '' }));
        this.incomeAccounts = leaf
          .filter((a: any) => a.accountType === AccountType.Revenue)
          .map((a: any) => ({ id: a.id, accountCode: a.accountCode ?? '', accountName: a.accountName ?? '' }));
      }
    });
  }

  hasUnsavedChanges(): boolean { return this.form.dirty && !this.saving; }

  save() {
    if (!this.form.valid) return;
    this.saving = true;
    const val = this.form.getRawValue();
    const dto: CreateLoanDto = {
      companyId: this.companyContext.currentCompanyId() || undefined,
      employeeId: val.employeeId || undefined,
      loanType: Number(val.loanType ?? 0),
      interestMethod: Number(val.interestMethod ?? 0),
      loanAmount: Number(val.loanAmount ?? 0),
      annualInterestRate: Number(val.annualInterestRate ?? 0),
      tenureMonths: Number(val.tenureMonths ?? 0),
      gracePeriodMonths: Number(val.gracePeriodMonths ?? 0),
      penaltyRate: Number(val.penaltyRate ?? 0),
      loanAccountId: val.loanAccountId || null,
      interestIncomeAccountId: val.interestIncomeAccountId || null,
    };
    this.loanService.create(dto).subscribe({
      next: created => {
        this.form.markAsPristine();
        this.toaster.success('::SuccessfullyCreated');
        this.router.navigate(['/hr/loans', created.id]);
      },
      error: (err) => { this.saving = false; this.toaster.error(extractAbpErrorMessage(err, '::FailedToSaveLoan')); }
    });
  }
}
