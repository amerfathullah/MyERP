import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { FormBuilder, FormArray, FormGroup, ReactiveFormsModule, Validators } from '@angular/forms';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { Observable, map, of } from 'rxjs';
import { TimesheetService } from '../../proxy/projects/timesheet.service';
import { ActivityTypeService } from '../../proxy/projects/activity-type.service';
import { ProjectService } from '../../proxy/projects/project.service';
import { CompanyService } from '../../proxy/core/company.service';
import { EmployeeService } from '../../proxy/human-resources/employee.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import type { CompanyDto } from '../../proxy/core/models';
import type { EmployeeDto } from '../../proxy/human-resources/models';
import type { CustomerDto } from '../../proxy/sales/models';
import type { ActivityTypeDto, CreateTimesheetDto, ProjectDto, ProjectTaskDto, TimesheetDetailDto, TimesheetDto } from '../../proxy/projects/models';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { LinkPickerComponent } from '../../shared/components/link-picker/link-picker.component';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';
import { addHours, hoursBetween, toInputDateTime } from './timesheet-time.util';

import { AutoValidationDirective } from '../../shared/directives/auto-validation.directive';
import { SaveShortcutDirective } from '../../shared/directives/save-shortcut.directive';

@Component({
  selector: 'app-timesheet-form',
  standalone: true,
  imports: [AutoValidationDirective, SaveShortcutDirective, CommonModule, RouterModule, ReactiveFormsModule, PageModule, LocalizationPipe, LinkPickerComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  templateUrl: './timesheet-form.component.html',
})
export class TimesheetFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private router = inject(Router);
  private route = inject(ActivatedRoute, { optional: true });
  private service = inject(TimesheetService);
  private companyService = inject(CompanyService, { optional: true });
  private employeeService = inject(EmployeeService, { optional: true });
  private customerService = inject(CustomerService, { optional: true });
  private projectService = inject(ProjectService, { optional: true });
  private activityTypeService = inject(ActivityTypeService, { optional: true });
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);

  readonly currencies = ['MYR', 'USD', 'SGD', 'EUR', 'GBP', 'JPY', 'CNY', 'THB', 'IDR', 'INR', 'AUD', 'HKD'];

  companies = signal<CompanyDto[]>([]);
  employees = signal<EmployeeDto[]>([]);
  projects = signal<ProjectDto[]>([]);
  activityTypes = signal<ActivityTypeDto[]>([]);
  tasksByProject = signal<Record<string, ProjectTaskDto[]>>({});
  isSaving = signal(false);

  /** Set when editing a saved timesheet. */
  timesheetId: string | null = null;
  /** Billed time logs pin the employee, customer, currency and rate. */
  hasBilledRows = false;

  form = this.fb.group({
    title: [''],
    companyId: ['', Validators.required],
    employeeId: ['', Validators.required],
    employeeName: [''],
    customerId: [null as string | null],
    currency: [''],
    exchangeRate: [0, Validators.min(0)],
    note: [''],
    details: this.fb.array([]),
  });

  get details(): FormArray { return this.form.get('details') as FormArray; }
  get rows(): FormGroup[] { return this.details.controls as FormGroup[]; }

  /**
   * Per ERPNext PR #69400: base currency labels follow the selected Company's default currency,
   * never a hardcoded global currency.
   */
  get companyCurrency(): string {
    const cid = this.form.get('companyId')?.value;
    return this.companies().find(c => c.id === cid)?.currencyCode || 'MYR';
  }

  /** Currency of the rates: the chosen one, else company currency. */
  get currency(): string { return this.form.get('currency')?.value || this.companyCurrency; }
  get isForeign(): boolean { return this.currency !== this.companyCurrency; }
  get currencyOptions(): string[] { return Array.from(new Set([this.companyCurrency, this.currency, ...this.currencies])); }

  // Per ERPNext PR #59725 (commit 632004d6de): recalculate totals when adding or changing time log rows
  get totalHours(): number { return this.sum(row => Number(row.hours) || 0); }
  get totalBillableHours(): number { return this.sum(row => row.isBillable ? this.billingHoursOf(row) : 0); }
  get totalBillingAmount(): number { return this.sum(row => this.amountOf(row)); }

  private sum(value: (row: any) => number): number {
    return (this.details.getRawValue() as any[]).reduce((acc, row) => acc + value(row), 0);
  }

  private billingHoursOf(row: any): number { return Number(row.billingHours) || Number(row.hours) || 0; }

  amountOf(row: any): number {
    return row.isBillable ? this.billingHoursOf(row) * (Number(row.billingRate) || 0) : 0;
  }

  hasActivity(name: string): boolean { return this.activityTypes().some(a => a.name === name); }

  customerSearchFn = (filter: string): Observable<CustomerDto[]> =>
    this.customerService?.getList({ filter, companyId: this.form.get('companyId')?.value || undefined, skipCount: 0, maxResultCount: 20, sorting: '' } as any)
      .pipe(map(res => res.items ?? [])) ?? of([]);
  customerGetByIdFn = (id: string): Observable<CustomerDto | null> => this.customerService?.get(id) ?? of(null);
  customerDisplayFn = (c: CustomerDto | null) => c?.name ?? '';

  ngOnInit(): void {
    this.companyService?.getList({ skipCount: 0, maxResultCount: 100, sorting: '' }).subscribe({
      next: res => this.companies.set(res.items ?? []),
      error: (err: any) => this.showError(err),
    });
    this.activityTypeService?.getList().subscribe({
      next: res => this.activityTypes.set((res ?? []).filter(a => a.isEnabled !== false)),
      error: (err: any) => this.showError(err),
    });

    this.timesheetId = this.route?.snapshot.paramMap.get('id') ?? null;
    if (this.timesheetId) {
      this.service.get(this.timesheetId).subscribe({
        next: ts => this.fill(ts),
        error: (err: any) => this.showError(err),
      });
      return;
    }

    const cid = this.companyContext.currentCompanyId();
    if (cid) this.form.patchValue({ companyId: cid });
    this.loadCompanyData(cid);
    this.form.get('companyId')?.valueChanges.subscribe(companyId => this.loadCompanyData(companyId));
    this.addRow();
  }

  private loadCompanyData(companyId?: string | null): void {
    const cid = companyId || undefined;
    this.employeeService?.getList({ companyId: cid, skipCount: 0, maxResultCount: 200, sorting: '' } as any).subscribe({
      next: res => this.employees.set(res.items ?? []),
      error: (err: any) => this.showError(err),
    });
    this.projectService?.getList({ companyId: cid, skipCount: 0, maxResultCount: 200, sorting: '' } as any).subscribe({
      next: res => this.projects.set(res.items ?? []),
      error: (err: any) => this.showError(err),
    });
  }

  private fill(ts: TimesheetDto): void {
    this.hasBilledRows = (ts.details ?? []).some(d => !!d.salesInvoiceId);
    this.form.patchValue({
      title: ts.title ?? '',
      companyId: ts.companyId ?? '',
      employeeId: ts.employeeId ?? '',
      employeeName: ts.employeeName ?? '',
      customerId: ts.customerId ?? null,
      currency: ts.currency ?? '',
      exchangeRate: ts.exchangeRate ?? 0,
      note: ts.note ?? '',
    });
    this.form.get('companyId')?.disable();
    if (this.hasBilledRows) {
      for (const name of ['employeeId', 'customerId', 'currency', 'exchangeRate']) this.form.get(name)?.disable();
    }
    this.loadCompanyData(ts.companyId);
    (ts.details ?? []).forEach(d => this.details.push(this.createRow(d)));
    this.form.markAsPristine();
  }

  onEmployeeSelected(): void {
    const empId = this.form.get('employeeId')?.value;
    const emp = this.employees().find(e => e.id === empId);
    if (emp) {
      this.form.patchValue({ employeeName: emp.fullName || emp.firstName || '' });
    }
  }

  /** A new currency needs its own rate: 0 makes the server look it up. */
  onCurrencyChanged(): void { this.form.patchValue({ exchangeRate: 0 }); }

  /** New logs continue where the last one stopped, on the same project. */
  addRow(): void {
    const last = this.rows.at(-1)?.getRawValue();
    const fromTime = last?.toTime || `${todayLocalDate()}T09:00`;
    this.details.push(this.createRow({
      activityType: last?.activityType ?? '',
      projectId: last?.projectId ?? null,
      fromTime,
      toTime: addHours(fromTime, 1),
      hours: 1,
      billingHours: 1,
      isBillable: last?.isBillable ?? true,
    }));
  }

  private createRow(d: TimesheetDetailDto): FormGroup {
    const row = this.fb.group({
      id: [d.id ?? null],
      activityType: [d.activityType ?? '', Validators.required],
      fromTime: [toInputDateTime(d.fromTime), Validators.required],
      toTime: [toInputDateTime(d.toTime), Validators.required],
      hours: [round(d.hours ?? 0), [Validators.required, Validators.min(0.01)]],
      projectId: [d.projectId ?? null],
      taskId: [d.taskId ?? null],
      isCompleted: [d.isCompleted ?? false],
      isBillable: [d.isBillable ?? true],
      billingHours: [round(d.billingHours ?? 0), Validators.min(0)],
      billingRate: [d.billingRate ?? 0, Validators.min(0)],
      costingRate: [d.costingRate ?? 0, Validators.min(0)],
      description: [d.description ?? ''],
      salesInvoiceId: [d.salesInvoiceId ?? null],
    });
    if (d.projectId) this.loadTasks(d.projectId);
    if (d.salesInvoiceId) row.disable();
    return row;
  }

  removeRow(index: number): void { this.details.removeAt(index); this.form.markAsDirty(); }

  onProjectChanged(row: FormGroup): void {
    row.patchValue({ taskId: null, isCompleted: false });
    const projectId = row.get('projectId')?.value;
    if (projectId) this.loadTasks(projectId);
  }

  private loadTasks(projectId: string): void {
    if (this.tasksByProject()[projectId]) return;
    this.projectService?.getTasks(projectId).subscribe({
      next: tasks => this.tasksByProject.update(all => ({ ...all, [projectId]: tasks ?? [] })),
      error: (err: any) => this.showError(err),
    });
  }

  /** Tasks that take time logs: no group or cancelled tasks. The current one always stays listed. */
  tasksOf(row: FormGroup): ProjectTaskDto[] {
    const { projectId, taskId } = row.getRawValue();
    return (this.tasksByProject()[projectId] ?? []).filter(t => t.id === taskId || (!t.isGroup && t.status !== 5));
  }

  /** From Time and Hours give To Time. */
  onStartOrHoursChanged(row: FormGroup): void {
    const { fromTime, hours } = row.getRawValue();
    if (!fromTime || !(Number(hours) > 0)) return;
    row.patchValue({ toTime: addHours(fromTime, Number(hours)) });
    this.followHours(row, Number(hours));
  }

  /** From Time and To Time give Hours. */
  onEndChanged(row: FormGroup): void {
    const { fromTime, toTime } = row.getRawValue();
    if (!fromTime || !toTime) return;
    const hours = round(hoursBetween(fromTime, toTime));
    row.patchValue({ hours });
    this.followHours(row, hours);
  }

  /** Hours last seen per row, to tell a typed billing figure from one that only followed the hours. */
  private lastHours = new WeakMap<FormGroup, number>();

  onHoursFocus(row: FormGroup): void { this.lastHours.set(row, Number(row.get('hours')?.value) || 0); }

  /** Billing hours follow the hours worked until someone types a different figure. */
  private followHours(row: FormGroup, hours: number): void {
    const billing = Number(row.get('billingHours')?.value) || 0;
    const previous = this.lastHours.get(row);
    if (billing === 0 || previous === undefined || billing === previous) row.patchValue({ billingHours: hours });
    this.lastHours.set(row, hours);
  }

  save(): void {
    if (this.isSaving()) return;
    if (this.form.invalid || this.details.length === 0) {
      this.form.markAllAsTouched();
      return;
    }
    const val = this.form.getRawValue();
    const details = (val.details as any[]).map(d => ({
      id: d.id ?? undefined,
      activityType: d.activityType,
      fromTime: d.fromTime,
      toTime: d.toTime,
      hours: Number(d.hours),
      projectId: d.projectId || undefined,
      taskId: d.taskId || undefined,
      isCompleted: !!d.isCompleted,
      isBillable: !!d.isBillable,
      billingHours: Number(d.billingHours) || 0,
      billingRate: Number(d.billingRate) || 0,
      costingRate: Number(d.costingRate) || 0,
      description: d.description,
    }));
    const days = details.flatMap(d => [d.fromTime.slice(0, 10), d.toTime.slice(0, 10)]).sort();
    const input = {
      companyId: val.companyId,
      employeeId: val.employeeId,
      employeeName: val.employeeName,
      title: val.title,
      customerId: val.customerId || undefined,
      currency: val.currency || undefined,
      exchangeRate: this.isForeign ? Number(val.exchangeRate) || 0 : 1,
      note: val.note,
      startDate: days[0],
      endDate: days[days.length - 1],
      details,
    } as CreateTimesheetDto;

    this.isSaving.set(true);
    const request = this.timesheetId ? this.service.update(this.timesheetId, input) : this.service.create(input);
    request.subscribe({
      next: ts => {
        this.isSaving.set(false);
        this.form.markAsPristine();
        this.toaster.success(this.timesheetId ? '::SuccessfullyUpdated' : '::SuccessfullyCreated');
        this.router.navigate(['/projects/timesheets', ts.id]);
      },
      error: (err: any) => {
        this.isSaving.set(false);
        this.toaster.error(extractAbpErrorMessage(err, this.timesheetId ? '::UpdateFailed' : '::CreateFailed'));
      },
    });
  }

  private showError(err: any): void { this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); }

  hasUnsavedChanges(): boolean { return this.form.dirty; }
}

function round(value: number): number { return Math.round(value * 1e6) / 1e6; }
