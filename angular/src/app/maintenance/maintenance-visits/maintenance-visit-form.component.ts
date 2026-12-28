import { Component, inject, OnInit, signal, computed, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { FormArray, FormBuilder, FormGroup, ReactiveFormsModule, Validators } from '@angular/forms';
import { LocalizationPipe } from '@abp/ng.core';
import { MaintenanceScheduleService } from '../../proxy/maintenance/maintenance-schedule.service';
import { MaintenanceVisitService } from '../../proxy/maintenance/maintenance-visit.service';
import type { CreateMaintenanceVisitDto, MaintenanceScheduleDetailDto, MaintenanceScheduleDto } from '../../proxy/maintenance/models';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { ToasterService } from '@abp/ng.theme.shared';
import { CustomerService } from '../../proxy/sales/customer.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { SerialNoService } from '../../proxy/inventory/serial-no.service';
import { SalesPersonService } from '../../proxy/sales/sales-person.service';
import { WarrantyClaimService } from '../../proxy/maintenance/warranty-claim.service';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { MAINTENANCE_TYPE_OPTIONS } from './maintenance-visit.util';

@Component({
  selector: 'app-maintenance-visit-form',
  standalone: true,
  imports: [CommonModule, RouterModule, ReactiveFormsModule, LocalizationPipe],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <div class="card">
      <div class="card-header">
        <h5 class="mb-0">{{ (isEditMode ? 'MyERP::EditMaintenanceVisit' : 'MyERP::NewMaintenanceVisit') | abpLocalization }}</h5>
      </div>
      <div class="card-body">
        <form [formGroup]="form" (ngSubmit)="save()">
          <div class="row mb-3 g-3">
            <div class="col-md-3">
              <label class="form-label">{{ 'MyERP::VisitDate' | abpLocalization }} *</label>
              <input type="date" class="form-control" formControlName="visitDate" />
            </div>
            <div class="col-md-2">
              <label class="form-label">{{ 'MyERP::VisitTime' | abpLocalization }}</label>
              <input type="time" class="form-control" formControlName="visitTime" />
            </div>
            <div class="col-md-3">
              <label class="form-label">{{ 'MyERP::MaintenanceType' | abpLocalization }} *</label>
              <select class="form-select" formControlName="maintenanceType">
                @for (t of typeOptions; track t.value) {
                  <option [ngValue]="t.value">{{ t.label | abpLocalization }}</option>
                }
              </select>
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ 'MyERP::Customer' | abpLocalization }} *</label>
              <select class="form-select" formControlName="customerId">
                <option [ngValue]="null">{{ '::SelectCustomer' | abpLocalization }}</option>
                @for (c of customers(); track c.id) {
                  <option [value]="c.id">{{ c.name }}</option>
                }
              </select>
            </div>
          </div>

          <div class="row mb-3 g-3">
            <div class="col-md-4">
              <label class="form-label">{{ 'MyERP::MaintenanceSchedule' | abpLocalization }}</label>
              <select class="form-select" formControlName="maintenanceScheduleId">
                <option [ngValue]="null">{{ '::Select' | abpLocalization }}</option>
                @for (s of schedules(); track s.id) {
                  <option [value]="s.id">{{ formatScheduleOption(s) }}</option>
                }
              </select>
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ 'MyERP::ScheduleRow' | abpLocalization }}</label>
              <select class="form-select" formControlName="maintenanceScheduleDetailId" (change)="onScheduleRowChange()">
                <option [ngValue]="null">{{ '::SelectScheduleRow' | abpLocalization }}</option>
                @for (d of availableScheduleDetails(); track d.id) {
                  <option [value]="d.id">{{ d.scheduledDate | date:'yyyy-MM-dd' }} {{ d.itemName }} ({{ d.completionStatus }})</option>
                }
              </select>
            </div>
            <div class="col-md-4">
              <label class="form-label">{{ 'MyERP::WarrantyClaim' | abpLocalization }}</label>
              <select class="form-select" formControlName="warrantyClaimId">
                <option [ngValue]="null">{{ '::SelectWarrantyClaim' | abpLocalization }}</option>
                @for (wc of warrantyClaims(); track wc.id) {
                  <option [value]="wc.id">{{ wc.claimNumber || wc.id }}</option>
                }
              </select>
            </div>
          </div>

          <h6 class="mt-4 mb-2">{{ 'MyERP::WorkItems' | abpLocalization }}</h6>
          <div class="table-responsive">
            <table class="table table-sm table-bordered">
              <thead class="table-light">
                <tr>
                  <th style="min-width: 150px;">{{ 'MyERP::Item' | abpLocalization }}</th>
                  <th style="min-width: 140px;">{{ 'MyERP::ItemName' | abpLocalization }}</th>
                  <th style="min-width: 140px;">{{ 'MyERP::SerialNo' | abpLocalization }}</th>
                  <th style="min-width: 140px;">{{ 'MyERP::ServicePerson' | abpLocalization }}</th>
                  <th style="min-width: 160px;">{{ 'MyERP::WorkDone' | abpLocalization }} *</th>
                  <th style="min-width: 140px;">{{ 'MyERP::Details' | abpLocalization }}</th>
                  <th style="width: 44px;"></th>
                </tr>
              </thead>
              <tbody formArrayName="purposes">
                @for (purpose of purposes.controls; track purpose) {
                  <tr [formGroupName]="$index">
                    <td>
                      <select class="form-select form-select-sm" formControlName="itemId" (change)="onPurposeItemChange($index)">
                        <option [ngValue]="null">{{ '::SelectItem' | abpLocalization }}</option>
                        @for (itm of items(); track itm.id) {
                          <option [value]="itm.id">{{ itm.name }}</option>
                        }
                      </select>
                    </td>
                    <td><input type="text" class="form-control form-control-sm" formControlName="itemName" /></td>
                    <td>
                      <select class="form-select form-select-sm" formControlName="serialNoId">
                        <option [ngValue]="null">{{ '::SelectSerialNo' | abpLocalization }}</option>
                        @for (sn of getSerialNosForRow($index); track sn.id) {
                          <option [value]="sn.id">{{ sn.serialNumber }}</option>
                        }
                      </select>
                    </td>
                    <td>
                      <select class="form-select form-select-sm" formControlName="servicePersonId">
                        <option [ngValue]="null">{{ '::SelectSalesPerson' | abpLocalization }}</option>
                        @for (sp of salesPersons(); track sp.id) {
                          <option [value]="sp.id">{{ sp.name }}</option>
                        }
                      </select>
                    </td>
                    <td><input type="text" class="form-control form-control-sm" formControlName="workDone" /></td>
                    <td><input type="text" class="form-control form-control-sm" formControlName="workDetails" /></td>
                    <td>
                      <button type="button" class="btn btn-sm btn-outline-danger" (click)="removePurpose($index)">
                        <i class="bi bi-trash"></i>
                      </button>
                    </td>
                  </tr>
                }
              </tbody>
            </table>
          </div>
          <button type="button" class="btn btn-sm btn-outline-secondary mb-3" (click)="addPurpose()">
            <i class="bi bi-plus-lg me-1"></i>{{ 'MyERP::AddRow' | abpLocalization }}
          </button>

          <div class="mb-3">
            <label class="form-label">{{ 'MyERP::CustomerFeedback' | abpLocalization }}</label>
            <textarea class="form-control" rows="2" formControlName="customerFeedback"></textarea>
          </div>

          <div class="d-flex justify-content-end gap-2">
            <a routerLink="/maintenance/visits" class="btn btn-secondary">{{ 'MyERP::Cancel' | abpLocalization }}</a>
            <button type="submit" class="btn btn-primary" [disabled]="!form.valid || purposes.length === 0 || saving">
              {{ 'MyERP::Save' | abpLocalization }}
            </button>
          </div>
        </form>
      </div>
    </div>
  `,
})
export class MaintenanceVisitFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private service = inject(MaintenanceVisitService);
  private scheduleService = inject(MaintenanceScheduleService);
  private router = inject(Router);
  private route = inject(ActivatedRoute);
  private companyContext = inject(CompanyContextService);
  private toaster = inject(ToasterService);
  private customerService = inject(CustomerService);
  private itemService = inject(ItemService, { optional: true });
  private serialNoService = inject(SerialNoService, { optional: true });
  private salesPersonService = inject(SalesPersonService, { optional: true });
  private warrantyClaimService = inject(WarrantyClaimService, { optional: true });

  customers = signal<any[]>([]);
  schedules = signal<MaintenanceScheduleDto[]>([]);
  items = signal<{ id: string; name: string }[]>([]);
  serialNos = signal<{ id: string; serialNumber: string; itemId?: string }[]>([]);
  salesPersons = signal<{ id: string; name: string }[]>([]);
  warrantyClaims = signal<{ id: string; claimNumber?: string }[]>([]);
  selectedScheduleId = signal<string | null>(null);

  availableScheduleDetails = computed<MaintenanceScheduleDetailDto[]>(() => {
    const sid = this.selectedScheduleId();
    if (!sid) return [];
    const sched = this.schedules().find(s => s.id === sid);
    return sched?.scheduleDetails ?? [];
  });

  readonly typeOptions = MAINTENANCE_TYPE_OPTIONS;

  form!: FormGroup;
  saving = false;
  isEditMode = false;
  editId: string | null = null;

  get purposes(): FormArray {
    return this.form.get('purposes') as FormArray;
  }

  ngOnInit() {
    const onError = (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
    const companyId = this.companyContext.currentCompanyId() || undefined;
    this.customerService.getList({ companyId, skipCount: 0, maxResultCount: 500, sorting: '' } as any).subscribe({
      next: (r) => this.customers.set(r.items ?? []), error: onError
    });
    this.scheduleService.getList({ companyId, status: 1, skipCount: 0, maxResultCount: 100 }).subscribe({
      next: (r) => this.schedules.set(r.items ?? []), error: onError
    });
    this.loadOptionalLookups();

    this.form = this.fb.group({
      visitDate: [todayLocalDate(), Validators.required],
      visitTime: [''],
      maintenanceType: [0, Validators.required],
      customerId: [null, Validators.required],
      maintenanceScheduleId: [null],
      maintenanceScheduleDetailId: [null],
      warrantyClaimId: [null],
      customerFeedback: [''],
      purposes: this.fb.array([]),
    });

    this.form.get('maintenanceScheduleId')?.valueChanges.subscribe((val: string | null) => {
      this.selectedScheduleId.set(val || null);
      // Rows belong to one schedule; keeping the old ones would be refused on save.
      this.form.patchValue({ maintenanceScheduleDetailId: null });
      this.purposes.controls.forEach(c => c.patchValue({ maintenanceScheduleDetailId: null }));
    });

    this.editId = this.route.snapshot.paramMap.get('id');
    if (this.editId) {
      this.isEditMode = true;
      this.service.get(this.editId).subscribe({
        next: (v) => {
          this.selectedScheduleId.set(v.maintenanceScheduleId ?? null);
          this.form.patchValue({
            visitDate: v.visitDate?.substring(0, 10),
            visitTime: v.visitTime ?? '',
            maintenanceType: v.maintenanceType,
            customerId: v.customerId ?? null,
            maintenanceScheduleId: v.maintenanceScheduleId ?? null,
            maintenanceScheduleDetailId: v.maintenanceScheduleDetailId ?? null,
            warrantyClaimId: v.warrantyClaimId ?? null,
            customerFeedback: v.customerFeedback ?? '',
          });
          (v.purposes ?? []).forEach((p: any) => this.addPurpose(p));
          if ((v.purposes ?? []).length === 0) this.addPurpose();
        },
        error: onError,
      });
    } else {
      const qp = this.route.snapshot.queryParams ?? {};
      if (qp['customerId']) this.form.patchValue({ customerId: qp['customerId'] });
      if (qp['maintenanceScheduleId']) {
        this.form.patchValue({ maintenanceScheduleId: qp['maintenanceScheduleId'], maintenanceType: 0 });
        this.selectedScheduleId.set(qp['maintenanceScheduleId']);
      }
      if (qp['scheduleDetailId']) this.form.patchValue({ maintenanceScheduleDetailId: qp['scheduleDetailId'] });
      if (qp['warrantyClaimId']) this.form.patchValue({ warrantyClaimId: qp['warrantyClaimId'], maintenanceType: 2 });
      this.addPurpose();
    }
  }

  /** A scheduled row decides what is serviced and by whom, so copy it into the first purpose. */
  onScheduleRowChange() {
    const rowId = this.form.value.maintenanceScheduleDetailId;
    const row = this.availableScheduleDetails().find(d => d.id === rowId);
    if (!row) return;
    const schedule = this.schedules().find(s => s.id === this.selectedScheduleId());
    if (schedule?.customerId) this.form.patchValue({ customerId: schedule.customerId });
    if (this.purposes.length === 0) this.addPurpose();
    this.purposes.at(0).patchValue({
      itemId: row.itemId ?? null,
      itemName: row.itemName ?? '',
      serialNoId: row.serialNoId ?? null,
      servicePersonId: row.salesPersonId ?? null,
      maintenanceScheduleDetailId: row.id,
    });
  }

  private loadOptionalLookups() {
    const companyId = this.companyContext.currentCompanyId() || undefined;
    if (this.itemService) {
      this.itemService.getList({ companyId, maxResultCount: 500 } as any).subscribe({
        next: (r: any) => this.items.set((r.items ?? []).map((i: any) => ({ id: i.id, name: i.itemName || i.itemCode || i.id }))),
      });
    }
    if (this.serialNoService) {
      this.serialNoService.getList({ companyId, maxResultCount: 500 } as any).subscribe({
        next: (r: any) => this.serialNos.set((r.items ?? []).map((s: any) => ({
          id: s.id,
          serialNumber: s.serialNumber || s.id,
          itemId: s.itemId,
        }))),
      });
    }
    if (this.salesPersonService) {
      this.salesPersonService.getList({ maxResultCount: 200 } as any).subscribe({
        next: (r: any) => this.salesPersons.set((r.items ?? []).map((sp: any) => ({ id: sp.id, name: sp.name || sp.id }))),
      });
    }
    if (this.warrantyClaimService) {
      this.warrantyClaimService.getList({ companyId, maxResultCount: 200 } as any).subscribe({
        next: (r: any) => this.warrantyClaims.set((r.items ?? []).map((wc: any) => ({ id: wc.id, claimNumber: wc.claimNumber || wc.id }))),
      });
    }
  }

  formatScheduleOption(s: MaintenanceScheduleDto): string {
    const start = s.startDate ? s.startDate.substring(0, 10) : '';
    const end = s.endDate ? s.endDate.substring(0, 10) : '';
    const label = [s.scheduleNumber, s.customerName].filter(Boolean).join(' - ');
    return start && end ? `${label} (${start} - ${end})` : label;
  }

  onPurposeItemChange(idx: number) {
    const row = this.purposes.at(idx);
    const itemId = row?.get('itemId')?.value;
    if (!itemId) return;
    const found = this.items().find(i => i.id === itemId);
    if (found) {
      row.patchValue({ itemName: found.name });
    }
  }

  getSerialNosForRow(idx: number) {
    const itemId = this.purposes.at(idx)?.get('itemId')?.value;
    const all = this.serialNos();
    return itemId ? all.filter(s => !s.itemId || s.itemId === itemId) : all;
  }

  addPurpose(data?: any) {
    this.purposes.push(this.fb.group({
      itemId: [data?.itemId || null],
      itemName: [data?.itemName || ''],
      serialNoId: [data?.serialNoId || null],
      servicePersonId: [data?.servicePersonId || null],
      maintenanceScheduleDetailId: [data?.maintenanceScheduleDetailId || null],
      workDone: [data?.workDone || '', Validators.required],
      workDetails: [data?.workDetails || ''],
    }));
  }

  removePurpose(idx: number) {
    this.purposes.removeAt(idx);
  }

  save() {
    if (!this.form.valid || this.purposes.length === 0) return;
    this.saving = true;

    const val = this.form.value;
    const payload: CreateMaintenanceVisitDto = {
      companyId: this.companyContext.currentCompanyId()!,
      visitDate: val.visitDate,
      visitTime: val.visitTime || undefined,
      maintenanceType: val.maintenanceType,
      customerId: val.customerId,
      maintenanceScheduleId: val.maintenanceScheduleId || undefined,
      maintenanceScheduleDetailId: val.maintenanceScheduleDetailId || undefined,
      warrantyClaimId: val.warrantyClaimId || undefined,
      customerFeedback: val.customerFeedback || undefined,
      purposes: this.purposes.value.map((p: any) => ({
        itemId: p.itemId || undefined,
        itemName: p.itemName || undefined,
        serialNoId: p.serialNoId || undefined,
        servicePersonId: p.servicePersonId || undefined,
        maintenanceScheduleDetailId: val.maintenanceScheduleDetailId || p.maintenanceScheduleDetailId || undefined,
        workDone: p.workDone,
        workDetails: p.workDetails || undefined,
      })),
    };

    const action$ = this.isEditMode
      ? this.service.update(this.editId!, payload)
      : this.service.create(payload);

    action$.subscribe({
      next: (visit) => {
        this.saving = false;
        this.form.markAsPristine();
        this.toaster.success('MyERP::SuccessfullySaved');
        this.router.navigate(['/maintenance/visits', visit.id]);
      },
      error: (err) => { this.saving = false; this.toaster.error(extractAbpErrorMessage(err, '::FailedToSaveMaintenanceVisit')); },
    });
  }

  hasUnsavedChanges(): boolean {
    return this.form?.dirty && !this.saving;
  }
}
