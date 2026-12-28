import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ReactiveFormsModule, FormArray, FormBuilder, FormGroup, Validators } from '@angular/forms';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { LocalizationPipe } from '@abp/ng.core';
import { MaintenanceScheduleService } from '../../proxy/maintenance/maintenance-schedule.service';
import type { CreateMaintenanceScheduleDto, CreateMaintenanceScheduleItemDto } from '../../proxy/maintenance/models';
import { MaintenancePeriodicity } from '../../proxy/maintenance/maintenance-periodicity.enum';
import { ItemService } from '../../proxy/inventory/item.service';
import { SerialNoService } from '../../proxy/inventory/serial-no.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { SalesInvoiceService } from '../../proxy/sales/sales-invoice.service';
import { SalesOrderService } from '../../proxy/sales/sales-order.service';
import { SalesPersonService } from '../../proxy/sales/sales-person.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { ToasterService } from '@abp/ng.theme.shared';
import { SaveShortcutDirective } from '../../shared/directives/save-shortcut.directive';
import { AutoValidationDirective } from '../../shared/directives/auto-validation.directive';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { endDateForVisits, PERIODICITY_OPTIONS, visitsBetween } from './maintenance-schedule.util';

@Component({
  selector: 'app-maintenance-schedule-form',
  standalone: true,
  imports: [CommonModule, RouterModule, ReactiveFormsModule, LocalizationPipe, SaveShortcutDirective, AutoValidationDirective],
  changeDetection: ChangeDetectionStrategy.Eager,
  templateUrl: './maintenance-schedule-form.component.html',
})
export class MaintenanceScheduleFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private route = inject(ActivatedRoute, { optional: true });
  private service = inject(MaintenanceScheduleService);
  private itemService = inject(ItemService);
  private serialNoService = inject(SerialNoService, { optional: true });
  private customerService = inject(CustomerService);
  private salesInvoiceService = inject(SalesInvoiceService, { optional: true });
  private salesOrderService = inject(SalesOrderService, { optional: true });
  private salesPersonService = inject(SalesPersonService, { optional: true });
  private router = inject(Router);
  private companyContext = inject(CompanyContextService);
  private toaster = inject(ToasterService);

  form!: FormGroup;
  saving = signal(false);
  isEditMode = signal(false);
  editId: string | null = null;
  items = signal<{ id: string; name: string }[]>([]);
  customers = signal<{ id: string; name: string }[]>([]);
  serialNos = signal<{ id: string; serialNumber: string; itemId?: string }[]>([]);
  salesPersons = signal<{ id: string; name: string }[]>([]);
  salesOrders = signal<{ id: string; orderNumber: string }[]>([]);

  readonly periodicityOptions = PERIODICITY_OPTIONS;

  get rows(): FormArray<FormGroup> {
    return this.form.get('items') as FormArray<FormGroup>;
  }

  ngOnInit() {
    this.form = this.fb.group({
      companyId: ['', Validators.required],
      customerId: [''],
      salesOrderId: [''],
      items: this.fb.array([]),
    });

    this.companyContext.load?.();
    const cid = this.companyContext.currentCompanyId();
    if (cid) {
      this.form.patchValue({ companyId: cid });
    }

    this.editId = this.route?.snapshot?.paramMap?.get('id') ?? null;
    if (this.editId) {
      this.isEditMode.set(true);
      this.service.get(this.editId).subscribe({
        next: (s) => {
          this.fill(s as CreateMaintenanceScheduleDto);
          this.form.markAsPristine();
        },
        error: this.onError,
      });
    } else {
      this.prefillFromQuery();
    }

    this.loadLookups();
  }

  private prefillFromQuery() {
    const qp = this.route?.snapshot?.queryParams ?? {};
    if (qp['customerId']) this.form.patchValue({ customerId: qp['customerId'] });

    if (qp['salesOrderId']) {
      this.service.createFromSalesOrder(qp['salesOrderId']).subscribe({
        next: (draft) => this.fill(draft),
        error: (err: any) => {
          this.addRow();
          this.onError(err);
        },
      });
    } else if (qp['salesInvoiceId'] && this.salesInvoiceService) {
      this.salesInvoiceService.get(qp['salesInvoiceId']).subscribe({
        next: (si) => {
          const itemIds = [...new Set((si.items ?? []).map(i => i.itemId).filter((id): id is string => !!id))];
          this.fill({
            companyId: si.companyId,
            customerId: si.customerId ?? qp['customerId'],
            items: itemIds.map(itemId => ({ itemId })),
          } as CreateMaintenanceScheduleDto);
        },
        error: (err: any) => {
          this.addRow();
          this.onError(err);
        },
      });
    } else {
      this.addRow(qp['itemId'] ? { itemId: qp['itemId'] } : undefined);
    }
  }

  private fill(dto: CreateMaintenanceScheduleDto) {
    this.form.patchValue({
      companyId: dto.companyId || this.form.value.companyId,
      customerId: dto.customerId ?? '',
      salesOrderId: dto.salesOrderId ?? '',
    });
    this.rows.clear();
    (dto.items ?? []).forEach(item => this.addRow(item));
    if (this.rows.length === 0) this.addRow();
  }

  private readonly onError = (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));

  private loadLookups() {
    const companyId = this.form.value.companyId || undefined;
    this.itemService.getList({ companyId, maxResultCount: 500 } as any).subscribe({
      next: (res) => this.items.set((res.items ?? []).map((i: any) => ({
        id: i.id,
        name: [i.itemCode, i.itemName].filter(Boolean).join(' - ') || i.id,
      }))),
      error: this.onError,
    });
    this.customerService.getList({ companyId, maxResultCount: 200 } as any).subscribe({
      next: (res) => this.customers.set((res.items ?? []).map((c: any) => ({ id: c.id, name: c.name || c.id }))),
      error: this.onError,
    });
    this.serialNoService?.getList({ companyId, maxResultCount: 500 } as any).subscribe({
      next: (res) => this.serialNos.set((res.items ?? []).map((s: any) => ({
        id: s.id,
        serialNumber: s.serialNumber || s.id,
        itemId: s.itemId,
      }))),
      error: this.onError,
    });
    this.salesPersonService?.getList({ maxResultCount: 200 } as any).subscribe({
      next: (res) => this.salesPersons.set((res.items ?? []).map((sp: any) => ({ id: sp.id, name: sp.name || sp.id }))),
      error: this.onError,
    });
    this.salesOrderService?.getList({ companyId, maxResultCount: 200 } as any).subscribe({
      next: (res) => this.salesOrders.set((res.items ?? []).map((so: any) => ({ id: so.id, orderNumber: so.orderNumber || so.id }))),
      error: this.onError,
    });
  }

  addRow(item?: Partial<CreateMaintenanceScheduleItemDto>) {
    this.rows.push(this.fb.group({
      itemId: [item?.itemId ?? '', Validators.required],
      serialNoId: [item?.serialNoId ?? ''],
      salesPersonId: [item?.salesPersonId ?? ''],
      startDate: [item?.startDate?.substring(0, 10) ?? '', Validators.required],
      endDate: [item?.endDate?.substring(0, 10) ?? '', Validators.required],
      periodicity: [item?.periodicity ?? MaintenancePeriodicity.Quarterly, Validators.required],
      noOfVisits: [item?.noOfVisits ?? null, [Validators.min(1), Validators.max(365)]],
    }));
  }

  removeRow(index: number) {
    this.rows.removeAt(index);
    this.form.markAsDirty();
  }

  serialNosFor(row: FormGroup) {
    const itemId = row.value.itemId;
    return itemId ? this.serialNos().filter(s => s.itemId === itemId) : [];
  }

  onItemChange(row: FormGroup) {
    if (!this.serialNosFor(row).some(s => s.id === row.value.serialNoId)) {
      row.patchValue({ serialNoId: '' });
    }
  }

  /** Dates or periodicity changed: refit the number of visits. */
  updateVisits(row: FormGroup) {
    const { startDate, endDate, periodicity } = row.value;
    const visits = visitsBetween(startDate, endDate, periodicity);
    if (visits !== null) row.patchValue({ noOfVisits: visits });
  }

  /** Number of visits changed: move the end date to fit them. */
  updateEndDate(row: FormGroup) {
    const { startDate, noOfVisits, periodicity } = row.value;
    const endDate = endDateForVisits(startDate, Number(noOfVisits), periodicity);
    if (endDate !== null) row.patchValue({ endDate });
  }

  save() {
    if (this.saving()) return;
    if (this.form.invalid || this.rows.length === 0) {
      this.form.markAllAsTouched();
      return;
    }
    this.saving.set(true);
    const val = this.form.value;
    const dto: CreateMaintenanceScheduleDto = {
      companyId: val.companyId,
      customerId: val.customerId || undefined,
      salesOrderId: val.salesOrderId || undefined,
      items: val.items.map((row: any) => ({
        itemId: row.itemId,
        serialNoId: row.serialNoId || undefined,
        salesPersonId: row.salesPersonId || undefined,
        startDate: row.startDate,
        endDate: row.endDate,
        periodicity: row.periodicity,
        noOfVisits: row.noOfVisits ? Number(row.noOfVisits) : undefined,
      })),
    };

    const req$ = this.editId ? this.service.update(this.editId, dto) : this.service.create(dto);
    req$.subscribe({
      next: (res) => {
        this.saving.set(false);
        this.form.markAsPristine();
        this.toaster.success(this.isEditMode() ? '::SuccessfullyUpdated' : '::SuccessfullyCreated');
        this.router.navigate(['/maintenance/schedules', res.id]);
      },
      error: (err: any) => {
        this.saving.set(false);
        this.onError(err);
      },
    });
  }

  hasUnsavedChanges(): boolean {
    return this.form.dirty && !this.saving();
  }
}
