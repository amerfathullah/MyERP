import { Component, inject, OnInit, signal, computed, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { FormBuilder, FormArray, ReactiveFormsModule, Validators } from '@angular/forms';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { ServiceLevelAgreementService } from '../../proxy/support/service-level-agreement.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { CustomerGroupService } from '../../proxy/core/customer-group.service';
import { TerritoryService } from '../../proxy/core/territory.service';
import { HolidayListService } from '../../proxy/human-resources/holiday-list.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

const DAY_NAMES = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'];

@Component({
  selector: 'app-service-level-agreement-form',
  standalone: true,
  imports: [CommonModule, RouterModule, ReactiveFormsModule, PageModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="(id ? '::Edit' : '::New') | abpLocalization">
      <form [formGroup]="form" (ngSubmit)="save()">
        <div class="card mb-3"><div class="card-body">
          <div class="row g-3">
            <div class="col-md-4">
              <label class="form-label">{{ '::Name' | abpLocalization }} *</label>
              <input type="text" class="form-control" formControlName="name" maxlength="100">
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ '::EntityType' | abpLocalization }}</label>
              <select class="form-select" formControlName="entityType">
                <option value="">{{ '::CompanyDefault' | abpLocalization }}</option>
                <option value="Customer">{{ '::Customer' | abpLocalization }}</option>
                <option value="Customer Group">{{ '::CustomerGroup' | abpLocalization }}</option>
                <option value="Territory">{{ '::Territory' | abpLocalization }}</option>
              </select>
            </div>
            @if (selectedEntityType()) {
              <div class="col-md-3">
                <label class="form-label">{{ '::Entity' | abpLocalization }}</label>
                <select class="form-select" formControlName="entityId">
                  <option value="">-- {{ '::Select' | abpLocalization }} --</option>
                  @for (opt of entityOptions(); track opt.id) {
                    <option [value]="opt.id">{{ opt.name }}</option>
                  }
                </select>
              </div>
            }
            <div class="col-md-2 d-flex align-items-end gap-3">
              <div class="form-check">
                <input type="checkbox" class="form-check-input" id="isDefault" formControlName="isDefault">
                <label class="form-check-label" for="isDefault">{{ '::Default' | abpLocalization }}</label>
              </div>
              <div class="form-check">
                <input type="checkbox" class="form-check-input" id="isActive" formControlName="isActive">
                <label class="form-check-label" for="isActive">{{ '::Active' | abpLocalization }}</label>
              </div>
            </div>
          </div>
          <div class="row g-3 mt-1">
            <div class="col-md-2">
              <label class="form-label">{{ '::ResponseTimeHours' | abpLocalization }} *</label>
              <input type="number" class="form-control" formControlName="responseTimeHours" min="0">
            </div>
            <div class="col-md-2">
              <label class="form-label">{{ '::ResolutionTimeHours' | abpLocalization }} *</label>
              <input type="number" class="form-control" formControlName="resolutionTimeHours" min="0">
            </div>
            <div class="col-md-2">
              <label class="form-label">{{ '::StartDate' | abpLocalization }}</label>
              <input type="date" class="form-control" formControlName="startDate">
            </div>
            <div class="col-md-2">
              <label class="form-label">{{ '::EndDate' | abpLocalization }}</label>
              <input type="date" class="form-control" formControlName="endDate">
            </div>
            <div class="col-md-2">
              <label class="form-label">{{ '::HolidayList' | abpLocalization }}</label>
              <select class="form-select" formControlName="holidayListId">
                <option value="">{{ '::SelectHolidayList' | abpLocalization }}</option>
                @for (hl of holidayLists(); track hl.id) {
                  <option [value]="hl.id">{{ hl.name }}</option>
                }
              </select>
            </div>
            <div class="col-md-2 d-flex align-items-end">
              <div class="form-check">
                <input type="checkbox" class="form-check-input" id="applyOnResolution" formControlName="applyOnResolution">
                <label class="form-check-label" for="applyOnResolution">{{ '::PauseOnHold' | abpLocalization }}</label>
              </div>
            </div>
          </div>
        </div></div>

        <div class="card mb-3"><div class="card-body">
          <div class="d-flex justify-content-between align-items-center mb-2">
            <h6 class="mb-0">{{ '::PriorityTargets' | abpLocalization }}</h6>
            <button type="button" class="btn btn-sm btn-outline-primary" (click)="addPriority()"><i class="fa fa-plus"></i></button>
          </div>
          <table class="table table-sm align-middle">
            <thead>
              <tr>
                <th>{{ '::PriorityName' | abpLocalization }}</th>
                <th>{{ '::ResponseTimeHours' | abpLocalization }}</th>
                <th>{{ '::ResolutionTimeHours' | abpLocalization }}</th>
                <th>{{ '::DefaultPriority' | abpLocalization }}</th>
                <th></th>
              </tr>
            </thead>
            <tbody formArrayName="priorities">
              @for (row of priorities.controls; track row; let i = $index) {
                <tr [formGroupName]="i">
                  <td><input type="text" class="form-control form-control-sm" formControlName="priorityName" [placeholder]="'::Placeholder:PriorityLevels' | abpLocalization"></td>
                  <td><input type="number" class="form-control form-control-sm" formControlName="responseTimeHours" min="0" step="0.5"></td>
                  <td><input type="number" class="form-control form-control-sm" formControlName="resolutionTimeHours" min="0" step="0.5"></td>
                  <td class="text-center">
                    <input type="checkbox" class="form-check-input" formControlName="isDefault" (change)="setDefaultPriority(i)">
                  </td>
                  <td><button type="button" class="btn btn-sm btn-outline-danger" (click)="removePriority(i)"><i class="fa fa-trash"></i></button></td>
                </tr>
              }
            </tbody>
          </table>
        </div></div>

        <div class="card mb-3"><div class="card-body">
          <div class="d-flex justify-content-between align-items-center mb-2">
            <h6 class="mb-0">{{ '::ServiceDays' | abpLocalization }}</h6>
            <button type="button" class="btn btn-sm btn-outline-primary" (click)="addServiceDay()"><i class="fa fa-plus"></i></button>
          </div>
          <table class="table table-sm align-middle">
            <thead><tr><th>{{ '::DayOfWeek' | abpLocalization }}</th><th>{{ '::StartTime' | abpLocalization }}</th><th>{{ '::EndTime' | abpLocalization }}</th><th></th></tr></thead>
            <tbody formArrayName="serviceDays">
              @for (row of serviceDays.controls; track row; let i = $index) {
                <tr [formGroupName]="i">
                  <td>
                    <select class="form-select form-select-sm" formControlName="dayOfWeek">
                      @for (day of dayNames; track $index; let d = $index) { <option [ngValue]="d">{{ day }}</option> }
                    </select>
                  </td>
                  <td><input type="time" class="form-control form-control-sm" formControlName="startTime"></td>
                  <td><input type="time" class="form-control form-control-sm" formControlName="endTime"></td>
                  <td><button type="button" class="btn btn-sm btn-outline-danger" (click)="removeServiceDay(i)"><i class="fa fa-trash"></i></button></td>
                </tr>
              }
            </tbody>
          </table>
        </div></div>

        <div class="d-flex justify-content-end gap-2">
          <a class="btn btn-secondary" routerLink="/support/service-level-agreements">{{ '::Cancel' | abpLocalization }}</a>
          <button type="submit" class="btn btn-primary" [disabled]="form.invalid">
            <i class="fa fa-save me-1"></i>{{ '::Save' | abpLocalization }}
          </button>
        </div>
      </form>
    </abp-page>
  `,
})
export class ServiceLevelAgreementFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private route = inject(ActivatedRoute);
  private router = inject(Router);
  private service = inject(ServiceLevelAgreementService);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);
  private customerService = inject(CustomerService, { optional: true });
  private customerGroupService = inject(CustomerGroupService, { optional: true });
  private territoryService = inject(TerritoryService, { optional: true });
  private holidayListService = inject(HolidayListService, { optional: true });

  id: string | null = null;
  dayNames = DAY_NAMES;
  customers = signal<{ id: string; name: string }[]>([]);
  customerGroups = signal<{ id: string; name: string }[]>([]);
  territories = signal<{ id: string; name: string }[]>([]);
  holidayLists = signal<{ id: string; name: string }[]>([]);
  selectedEntityType = signal('');

  entityOptions = computed(() => {
    switch (this.selectedEntityType()) {
      case 'Customer': return this.customers();
      case 'Customer Group': return this.customerGroups();
      case 'Territory': return this.territories();
      default: return [];
    }
  });

  form = this.fb.group({
    name: ['', [Validators.required, Validators.maxLength(100)]],
    entityType: [''],
    entityId: [''],
    holidayListId: [''],
    startDate: [''],
    endDate: [''],
    isDefault: [false],
    isActive: [true],
    responseTimeHours: [24, Validators.required],
    resolutionTimeHours: [72, Validators.required],
    applyOnResolution: [true],
    priorities: this.fb.array([]),
    serviceDays: this.fb.array([]),
  });

  get priorities(): FormArray { return this.form.get('priorities') as FormArray; }
  get serviceDays(): FormArray { return this.form.get('serviceDays') as FormArray; }

  ngOnInit(): void {
    this.form.get('entityType')?.valueChanges.subscribe((val) => {
      const next = val || '';
      if (next !== this.selectedEntityType()) {
        this.selectedEntityType.set(next);
        this.form.patchValue({ entityId: '' }, { emitEvent: false });
      }
    });

    this.loadLookups();

    this.id = this.route.snapshot.paramMap.get('id');
    if (this.id && this.id !== 'new') {
      this.service.get(this.id).subscribe({
        next: (r) => {
          this.selectedEntityType.set(r.entityType ?? '');
          this.form.patchValue({
            name: r.name,
            entityType: r.entityType ?? '',
            entityId: r.entityId ?? '',
            holidayListId: r.holidayListId ?? '',
            startDate: r.startDate ? r.startDate.substring(0, 10) : '',
            endDate: r.endDate ? r.endDate.substring(0, 10) : '',
            isDefault: r.isDefault ?? false,
            isActive: r.isActive ?? true,
            responseTimeHours: r.responseTimeHours,
            resolutionTimeHours: r.resolutionTimeHours,
            applyOnResolution: r.applyOnResolution ?? true,
          }, { emitEvent: false });
          (r.priorities ?? []).forEach((p) => this.addPriority(p.priorityName, p.responseTimeHours, p.resolutionTimeHours, p.isDefault));
          (r.serviceDays ?? []).forEach((d) => this.addServiceDay(Number(d.dayOfWeek), d.startTime, d.endTime));
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    } else {
      this.id = null;
    }
  }

  private loadLookups(): void {
    const companyId = this.companyContext.currentCompanyId() || undefined;
    if (this.customerService) {
      this.customerService.getList({ maxResultCount: 500 } as any).subscribe({
        next: (r: any) => this.customers.set((r.items ?? []).map((c: any) => ({ id: c.id, name: c.name || c.id }))),
      });
    }
    if (this.customerGroupService) {
      this.customerGroupService.getList({ maxResultCount: 200 } as any).subscribe({
        next: (r: any) => this.customerGroups.set((r.items ?? []).map((g: any) => ({ id: g.id, name: g.name || g.id }))),
      });
    }
    if (this.territoryService) {
      this.territoryService.getList({ maxResultCount: 200 } as any).subscribe({
        next: (r: any) => this.territories.set((r.items ?? []).map((t: any) => ({ id: t.id, name: t.name || t.id }))),
      });
    }
    if (this.holidayListService) {
      this.holidayListService.getList({ companyId, maxResultCount: 100 } as any).subscribe({
        next: (r: any) => this.holidayLists.set((r.items ?? []).map((h: any) => ({ id: h.id, name: h.name || h.id }))),
      });
    }
  }

  addPriority(name = '', responseHours: number | undefined = undefined, resolutionHours: number | undefined = undefined, isDefault = false): void {
    this.priorities.push(this.fb.group({
      priorityName: [name, Validators.required],
      responseTimeHours: [responseHours ?? 24],
      resolutionTimeHours: [resolutionHours ?? 72],
      isDefault: [isDefault],
    }));
  }

  setDefaultPriority(index: number): void {
    const isChecked = this.priorities.at(index)?.get('isDefault')?.value;
    if (!isChecked) return;
    this.priorities.controls.forEach((ctrl, idx) => {
      if (idx !== index) ctrl.get('isDefault')?.setValue(false, { emitEvent: false });
    });
  }

  removePriority(index: number): void { this.priorities.removeAt(index); }

  addServiceDay(dayOfWeek = 1, startTime = '09:00:00', endTime = '18:00:00'): void {
    this.serviceDays.push(this.fb.group({
      dayOfWeek: [dayOfWeek],
      startTime: [startTime?.substring(0, 5) ?? '09:00'],
      endTime: [endTime?.substring(0, 5) ?? '18:00'],
    }));
  }

  removeServiceDay(index: number): void { this.serviceDays.removeAt(index); }

  save(): void {
    if (this.form.invalid) return;
    const val = this.form.getRawValue();
    const companyId = this.companyContext.currentCompanyId();
    const input = {
      companyId: companyId!,
      name: val.name!,
      entityType: val.entityType || undefined,
      entityId: val.entityType && val.entityId ? val.entityId : undefined,
      holidayListId: val.holidayListId || undefined,
      startDate: val.startDate || undefined,
      endDate: val.endDate || undefined,
      isDefault: val.isDefault ?? false,
      isActive: val.isActive ?? true,
      responseTimeHours: val.responseTimeHours!,
      resolutionTimeHours: val.resolutionTimeHours!,
      applyOnResolution: val.applyOnResolution ?? true,
      priorities: (val.priorities ?? []).map((p: any) => ({
        priorityName: p.priorityName,
        responseTimeHours: p.responseTimeHours,
        resolutionTimeHours: p.resolutionTimeHours,
        isDefault: !!p.isDefault,
      })),
      serviceDays: (val.serviceDays ?? []).map((d: any) => ({
        dayOfWeek: Number(d.dayOfWeek),
        startTime: d.startTime + ':00',
        endTime: d.endTime + ':00',
      })),
    };
    const req$ = this.id ? this.service.update(this.id, input) : this.service.create(input);
    req$.subscribe({
      next: () => {
        this.toaster.success(this.id ? '::SuccessfullyUpdated' : '::SuccessfullyCreated');
        this.router.navigate(['/support/service-level-agreements']);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::SaveFailed')),
    });
  }
}
