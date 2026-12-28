import { Component, inject, OnInit, signal, computed, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ReactiveFormsModule, FormBuilder, FormGroup, Validators } from '@angular/forms';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { LocalizationPipe } from '@abp/ng.core';
import { MaintenanceService } from '../../proxy/assets/maintenance.service';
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
  private service = inject(MaintenanceService);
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
  selectedItemId = signal('');

  filteredSerialNos = computed(() => {
    const itemId = this.selectedItemId();
    const all = this.serialNos();
    return itemId ? all.filter(s => !s.itemId || s.itemId === itemId) : all;
  });

  periodicityOptions = [
    { value: 'Weekly', label: '::Weekly' },
    { value: 'Monthly', label: '::Monthly' },
    { value: 'Quarterly', label: '::Quarterly' },
    { value: 'HalfYearly', label: '::HalfYearly' },
    { value: 'Yearly', label: '::Yearly' },
    { value: 'Random', label: '::Random' },
  ];

  ngOnInit() {
    this.form = this.fb.group({
      companyId: ['', Validators.required],
      itemId: [''],
      serialNoId: [''],
      customerId: [''],
      salesOrderId: [''],
      salesPersonId: [''],
      startDate: ['', Validators.required],
      endDate: ['', Validators.required],
      periodicity: ['Monthly', Validators.required],
      noOfVisits: [null as number | null],
    });

    this.form.get('itemId')?.valueChanges.subscribe((val: string) => {
      this.selectedItemId.set(val || '');
    });

    this.companyContext.load?.();
    const cid = this.companyContext.currentCompanyId();
    if (cid) {
      this.form.patchValue({ companyId: cid });
    }

    this.editId = this.route?.snapshot?.paramMap?.get('id') ?? null;
    if (this.editId) {
      this.isEditMode.set(true);
      this.service.getSchedule(this.editId).subscribe({
        next: (s) => {
          this.selectedItemId.set(s.itemId ?? '');
          this.form.patchValue({
            companyId: s.companyId ?? cid ?? '',
            itemId: s.itemId ?? '',
            serialNoId: s.serialNoId ?? '',
            customerId: s.customerId ?? '',
            salesOrderId: s.salesOrderId ?? '',
            salesPersonId: s.salesPersonId ?? '',
            startDate: s.startDate ? s.startDate.substring(0, 10) : '',
            endDate: s.endDate ? s.endDate.substring(0, 10) : '',
            periodicity: s.periodicity || 'Monthly',
            noOfVisits: s.noOfVisits ?? (s.details?.length || null),
          });
          this.form.markAsPristine();
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    } else {
      const qp = this.route?.snapshot?.queryParams ?? {};
      const qCustomerId = this.route?.snapshot?.queryParamMap?.get('customerId') ?? qp['customerId'];
      const qItemId = this.route?.snapshot?.queryParamMap?.get('itemId') ?? qp['itemId'];
      const qSalesInvoiceId = this.route?.snapshot?.queryParamMap?.get('salesInvoiceId') ?? qp['salesInvoiceId'];
      const qSalesOrderId = this.route?.snapshot?.queryParamMap?.get('salesOrderId') ?? qp['salesOrderId'];

      if (qCustomerId) this.form.patchValue({ customerId: qCustomerId });
      if (qItemId) {
        this.form.patchValue({ itemId: qItemId });
        this.selectedItemId.set(qItemId);
      }
      if (qSalesInvoiceId && this.salesInvoiceService) {
        this.salesInvoiceService.get(qSalesInvoiceId).subscribe({
          next: (si) => {
            const patch: Record<string, unknown> = {};
            if (si.companyId) patch['companyId'] = si.companyId;
            if (si.customerId && !this.form.get('customerId')?.value) patch['customerId'] = si.customerId;
            const firstItemId = (si.items ?? []).find(i => !!i.itemId)?.itemId;
            if (firstItemId && !this.form.get('itemId')?.value) {
              patch['itemId'] = firstItemId;
              this.selectedItemId.set(firstItemId);
            }
            if (Object.keys(patch).length > 0) this.form.patchValue(patch);
          },
          error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
        });
      }
      if (qSalesOrderId && this.salesOrderService) {
        this.salesOrderService.get(qSalesOrderId).subscribe({
          next: (so: any) => {
            const patch: Record<string, unknown> = { salesOrderId: qSalesOrderId };
            if (so.companyId) patch['companyId'] = so.companyId;
            if (so.customerId && !this.form.get('customerId')?.value) patch['customerId'] = so.customerId;
            const firstItemId = (so.items ?? []).find((i: any) => !!i.itemId)?.itemId;
            if (firstItemId && !this.form.get('itemId')?.value) {
              patch['itemId'] = firstItemId;
              this.selectedItemId.set(firstItemId);
            }
            this.form.patchValue(patch);
          },
          error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
        });
      }
    }

    this.loadItems();
    this.loadCustomers();
    this.loadOptionalLookups();
  }

  private loadItems() {
    const companyId = this.form?.get('companyId')?.value || this.companyContext.currentCompanyId() || undefined;
    this.itemService.getList({ companyId, maxResultCount: 500 } as any).subscribe({
      next: (res) => this.items.set((res.items ?? []).map((i: any) => ({ id: i.id, name: i.itemCode || i.itemName || i.id }))),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
    });
  }

  private loadCustomers() {
    this.customerService.getList({ maxResultCount: 200 } as any).subscribe({
      next: (res) => this.customers.set((res.items ?? []).map((c: any) => ({ id: c.id, name: c.customerName || c.name || c.id }))),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'))
    });
  }

  private loadOptionalLookups() {
    const companyId = this.form?.get('companyId')?.value || this.companyContext.currentCompanyId() || undefined;
    if (this.serialNoService) {
      this.serialNoService.getList({ companyId, maxResultCount: 500 } as any).subscribe({
        next: (res) => this.serialNos.set((res.items ?? []).map((s: any) => ({
          id: s.id,
          serialNumber: s.serialNumber || s.id,
          itemId: s.itemId,
        }))),
      });
    }
    if (this.salesPersonService) {
      this.salesPersonService.getList({ maxResultCount: 200 } as any).subscribe({
        next: (res) => this.salesPersons.set((res.items ?? []).map((sp: any) => ({
          id: sp.id,
          name: sp.name || sp.id,
        }))),
      });
    }
    if (this.salesOrderService) {
      this.salesOrderService.getList({ companyId, maxResultCount: 200 } as any).subscribe({
        next: (res) => this.salesOrders.set((res.items ?? []).map((so: any) => ({
          id: so.id,
          orderNumber: so.orderNumber || so.id,
        }))),
      });
    }
  }

  recalculateEndDateFromVisits() {
    const start = this.form.get('startDate')?.value;
    const periodicity = this.form.get('periodicity')?.value;
    const noOfVisits = Number(this.form.get('noOfVisits')?.value);
    const daysMap: Record<string, number> = {
      Weekly: 7,
      Monthly: 30,
      Quarterly: 91,
      HalfYearly: 182,
      Yearly: 365,
    };
    const days = daysMap[periodicity];
    if (!start || !days || !noOfVisits || noOfVisits <= 0) return;
    const dt = new Date(start);
    if (Number.isNaN(dt.getTime())) return;
    dt.setDate(dt.getDate() + noOfVisits * days);
    this.form.patchValue({ endDate: dt.toISOString().substring(0, 10) });
  }

  save() {
    if (this.form.invalid) return;
    this.saving.set(true);
    const val = this.form.value;
    const dto = {
      companyId: val.companyId || undefined,
      itemId: val.itemId || undefined,
      serialNoId: val.serialNoId || undefined,
      customerId: val.customerId || undefined,
      salesOrderId: val.salesOrderId || undefined,
      salesPersonId: val.salesPersonId || undefined,
      startDate: val.startDate,
      endDate: val.endDate,
      periodicity: val.periodicity,
      noOfVisits: val.noOfVisits ? Number(val.noOfVisits) : undefined,
    };

    const req$ = this.isEditMode() && this.editId
      ? this.service.updateSchedule(this.editId, dto)
      : this.service.createSchedule(dto);

    req$.subscribe({
      next: (res) => {
        this.saving.set(false);
        this.form.markAsPristine();
        this.toaster.success(this.isEditMode() ? '::SuccessfullyUpdated' : '::SuccessfullyCreated');
        this.router.navigate(['/maintenance/schedules', res.id]);
      },
      error: (err: any) => {
        this.saving.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      }
    });
  }

  hasUnsavedChanges(): boolean {
    return this.form.dirty && !this.saving();
  }
}
