import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { Router, RouterModule } from '@angular/router';
import { FormBuilder, FormArray, ReactiveFormsModule, Validators } from '@angular/forms';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { TimesheetService } from '../../proxy/projects/timesheet.service';
import { CompanyService } from '../../proxy/core/company.service';
import { EmployeeService } from '../../proxy/human-resources/employee.service';
import type { CompanyDto } from '../../proxy/core/models';
import type { EmployeeDto } from '../../proxy/human-resources/models';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { ToasterService } from '@abp/ng.theme.shared';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';

import { AutoValidationDirective } from '../../shared/directives/auto-validation.directive';
import { SaveShortcutDirective } from '../../shared/directives/save-shortcut.directive';

@Component({
  selector: 'app-timesheet-form',
  standalone: true,
  imports: [AutoValidationDirective, SaveShortcutDirective, CommonModule, RouterModule, ReactiveFormsModule, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::NewTimesheet' | abpLocalization">
      <form [formGroup]="form" (ngSubmit)="save()" (appSaveShortcut)="save()">
        <div class="card mb-3">
          <div class="card-body">
            <div class="row g-3">
              <div class="col-md-4">
                <label class="form-label">{{ '::Title' | abpLocalization }}</label>
                <input type="text" class="form-control" formControlName="title">
              </div>
              <div class="col-md-4">
                <label class="form-label">{{ '::Company' | abpLocalization }} *</label>
                <select class="form-select" formControlName="companyId">
                  <option value="">{{ '::SelectCompany' | abpLocalization }}</option>
                  @for (c of companies(); track c.id) {
                    <option [value]="c.id">{{ c.name }}</option>
                  }
                </select>
              </div>
              <div class="col-md-4">
                <label class="form-label">{{ '::Employee' | abpLocalization }} *</label>
                <select class="form-select" formControlName="employeeId" (change)="onEmployeeSelected()">
                  <option value="">—</option>
                  @for (emp of employees(); track emp.id) {
                    <option [value]="emp.id">{{ emp.fullName || emp.firstName || emp.employeeId }}</option>
                  }
                </select>
              </div>
            </div>
            <div class="row g-3 mt-2">
              <div class="col-md-4">
                <label class="form-label">{{ '::EmployeeName' | abpLocalization }}</label>
                <input type="text" class="form-control" formControlName="employeeName">
              </div>
              <div class="col-md-4">
                <label class="form-label">{{ '::StartDate' | abpLocalization }} *</label>
                <input type="date" class="form-control" formControlName="startDate">
              </div>
              <div class="col-md-4">
                <label class="form-label">{{ '::EndDate' | abpLocalization }} *</label>
                <input type="date" class="form-control" formControlName="endDate">
              </div>
            </div>
          </div>
        </div>

        @if (details.length > 0) {
          <div class="row g-3 mb-3">
            <div class="col-md-4">
              <div class="card border-0 bg-light">
                <div class="card-body py-2 text-center">
                  <div class="text-muted small">{{ '::TotalHours' | abpLocalization }}</div>
                  <div class="fs-4 fw-bold text-primary">{{ totalHours | number:'1.1-1' }}h</div>
                </div>
              </div>
            </div>
            <div class="col-md-4">
              <div class="card border-0 bg-light">
                <div class="card-body py-2 text-center">
                  <div class="text-muted small">{{ '::BillableHours' | abpLocalization }}</div>
                  <div class="fs-4 fw-bold text-success">{{ totalBillableHours | number:'1.1-1' }}h</div>
                </div>
              </div>
            </div>
            <div class="col-md-4">
              <div class="card border-0 bg-light">
                <div class="card-body py-2 text-center">
                  <div class="text-muted small">{{ '::TotalBillingAmount' | abpLocalization }} ({{ companyCurrency }})</div>
                  <div class="fs-4 fw-bold">{{ companyCurrency }} {{ totalBillingAmount | number:'1.2-2' }}</div>
                </div>
              </div>
            </div>
          </div>
        }

        <div class="card mb-3">
          <div class="card-header d-flex justify-content-between align-items-center">
            <span class="fw-bold">{{ '::TimeEntries' | abpLocalization }}</span>
            <button type="button" class="btn btn-sm btn-outline-primary" (click)="addRow()">
              <i class="fa fa-plus me-1"></i>{{ '::AddItem' | abpLocalization }}
            </button>
          </div>
          <div class="card-body p-0">
            <div class="table-responsive">
              <table class="table table-sm mb-0">
                <thead>
                  <tr>
                    <th>{{ '::ActivityType' | abpLocalization }}</th>
                    <th>{{ '::TotalHours' | abpLocalization }}</th>
                    <th>{{ '::Billable' | abpLocalization }}</th>
                    <th>{{ '::BillingRate' | abpLocalization }} ({{ companyCurrency }})</th>
                    <th>{{ '::Description' | abpLocalization }}</th>
                    <th></th>
                  </tr>
                </thead>
                <tbody formArrayName="details">
                  @for (row of details.controls; track $index; let i = $index) {
                    <tr [formGroupName]="i">
                      <td><input type="text" class="form-control form-control-sm" formControlName="activityType"></td>
                      <td><input type="number" class="form-control form-control-sm text-end" formControlName="hours" step="0.5"></td>
                      <td class="text-center"><input type="checkbox" class="form-check-input" formControlName="isBillable"></td>
                      <td><input type="number" class="form-control form-control-sm text-end" formControlName="billingRate" step="1"></td>
                      <td><input type="text" class="form-control form-control-sm" formControlName="description"></td>
                      <td><button type="button" class="btn btn-sm btn-outline-danger" (click)="removeRow(i)"><i class="fa fa-trash"></i></button></td>
                    </tr>
                  }
                </tbody>
              </table>
            </div>
          </div>
        </div>

        <div class="d-flex justify-content-end gap-2">
          <a class="btn btn-secondary" routerLink="/projects/timesheets">{{ '::Cancel' | abpLocalization }}</a>
          <button type="submit" class="btn btn-primary" [disabled]="form.invalid || details.length === 0">
            <i class="fa fa-save me-1"></i>{{ '::Save' | abpLocalization }}
          </button>
        </div>
      </form>
    </abp-page>
  `,
})
export class TimesheetFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private router = inject(Router);
  private service = inject(TimesheetService);
  private companyService = inject(CompanyService, { optional: true });
  private employeeService = inject(EmployeeService, { optional: true });
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);

  companies = signal<CompanyDto[]>([]);
  employees = signal<EmployeeDto[]>([]);

  form = this.fb.group({
    title: [''],
    companyId: ['', Validators.required],
    employeeId: ['', Validators.required],
    employeeName: [''],
    startDate: [todayLocalDate(), Validators.required],
    endDate: [todayLocalDate(), Validators.required],
    details: this.fb.array([]),
  });

  get details(): FormArray { return this.form.get('details') as FormArray; }

  /**
   * Per ERPNext PR #69400: base currency labels follow the selected Company's default currency,
   * never a hardcoded global currency.
   */
  get companyCurrency(): string {
    const cid = this.form.get('companyId')?.value;
    return this.companies().find(c => c.id === cid)?.currencyCode || 'MYR';
  }

  // Per ERPNext PR #59725 (commit 632004d6de): recalculate totals when adding or changing time log rows
  get totalHours(): number {
    return (this.details.value as any[]).reduce((acc, row) => acc + (Number(row.hours) || 0), 0);
  }

  get totalBillableHours(): number {
    return (this.details.value as any[])
      .filter(row => row.isBillable)
      .reduce((acc, row) => acc + (Number(row.hours) || 0), 0);
  }

  get totalBillingAmount(): number {
    return (this.details.value as any[])
      .filter(row => row.isBillable)
      .reduce((acc, row) => acc + ((Number(row.hours) || 0) * (Number(row.billingRate) || 0)), 0);
  }

  private loadEmployees(companyId?: string | null): void {
    const cid = companyId || this.form?.get('companyId')?.value || this.companyContext?.currentCompanyId?.() || undefined;
    this.employeeService?.getList({ companyId: cid, skipCount: 0, maxResultCount: 200, sorting: '' } as any).subscribe({
      next: res => this.employees.set(res.items ?? []),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  ngOnInit(): void {
    const cid = this.companyContext.currentCompanyId();
    if (cid) this.form.patchValue({ companyId: cid });
    this.companyService?.getList({ skipCount: 0, maxResultCount: 100, sorting: '' }).subscribe({
      next: res => this.companies.set(res.items ?? []),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
    this.loadEmployees(this.form.get('companyId')?.value);
    this.form.get('companyId')?.valueChanges.subscribe((companyId) => {
      this.loadEmployees(companyId);
    });
  }

  onEmployeeSelected(): void {
    const empId = this.form.get('employeeId')?.value;
    const emp = this.employees().find(e => e.id === empId);
    if (emp) {
      this.form.patchValue({ employeeName: emp.fullName || emp.firstName || '' });
    }
  }

  addRow(): void {
    const now = new Date().toISOString();
    this.details.push(this.fb.group({
      activityType: ['Development', Validators.required],
      fromTime: [now],
      toTime: [now],
      hours: [8, [Validators.required, Validators.min(0.1)]],
      isBillable: [true],
      billingRate: [0],
      costingRate: [0],
      description: [''],
    }));
  }

  removeRow(index: number): void { this.details.removeAt(index); }

  save(): void {
    if (this.form.invalid) return;
    const val = this.form.getRawValue();
    this.service.create({
      companyId: val.companyId,
      employeeId: val.employeeId,
      employeeName: val.employeeName,
      startDate: val.startDate,
      endDate: val.endDate,
      details: (val.details ?? []).map((d: any) => ({
        activityType: d.activityType,
        fromTime: d.fromTime,
        toTime: d.toTime,
        hours: d.hours,
        isBillable: d.isBillable,
        billingRate: d.billingRate,
        costingRate: d.costingRate,
        description: d.description,
      })),
    }).subscribe({
      next: () => { this.form.markAsPristine(); this.toaster.success('::SuccessfullyCreated'); this.router.navigate(['/projects/timesheets']); },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::CreateFailed')),
    });
  }

  hasUnsavedChanges(): boolean { return this.form.dirty; }
}
