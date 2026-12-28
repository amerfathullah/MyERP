import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { MaintenanceScheduleFormComponent } from './maintenance-schedule-form.component';
import { MaintenanceScheduleService } from '../../proxy/maintenance/maintenance-schedule.service';
import { MaintenancePeriodicity } from '../../proxy/maintenance/maintenance-periodicity.enum';
import { ItemService } from '../../proxy/inventory/item.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { SalesInvoiceService } from '../../proxy/sales/sales-invoice.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

function setup(options: { id?: string; queryParams?: Record<string, string>; service?: any; salesInvoice?: any }) {
  const router = { navigate: vi.fn() };
  const toaster = { success: vi.fn(), error: vi.fn() };
  const injector = Injector.create({
    providers: [
      { provide: FormBuilder, useValue: new FormBuilder() },
      { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => options.id ?? null }, queryParams: options.queryParams ?? {} } } },
      { provide: MaintenanceScheduleService, useValue: options.service ?? {} },
      { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
      { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
      { provide: SalesInvoiceService, useValue: { get: vi.fn().mockReturnValue(of(options.salesInvoice)) } },
      { provide: Router, useValue: router },
      { provide: CompanyContextService, useValue: { load: vi.fn(), currentCompanyId: () => 'comp-1' } },
      { provide: ToasterService, useValue: toaster },
    ],
  });
  const comp = runInInjectionContext(injector, () => new MaintenanceScheduleFormComponent());
  comp.ngOnInit();
  return { comp, router, toaster };
}

describe('MaintenanceScheduleFormComponent', () => {
  it('prefills one row per distinct sales invoice item', () => {
    const { comp } = setup({
      queryParams: { customerId: 'cust-9', salesInvoiceId: 'si-10' },
      salesInvoice: {
        id: 'si-10', companyId: 'comp-2', customerId: 'cust-9',
        items: [{ itemId: 'pump' }, { itemId: 'chiller' }, { itemId: 'pump' }, { itemId: null }],
      },
    });

    expect(comp.form.value.companyId).toBe('comp-2');
    expect(comp.form.value.customerId).toBe('cust-9');
    expect(comp.rows.value.map((r: any) => r.itemId)).toEqual(['pump', 'chiller']);
  });

  it('prefills every sales order item and creates the schedule with all of them', () => {
    const row = { startDate: '2026-01-01T00:00:00', endDate: '2026-12-31T00:00:00', periodicity: MaintenancePeriodicity.Quarterly, noOfVisits: 4 };
    const service = {
      createFromSalesOrder: vi.fn().mockReturnValue(of({
        companyId: 'comp-1', customerId: 'cust-1', salesOrderId: 'so-1',
        items: [{ itemId: 'pump', ...row }, { itemId: 'chiller', ...row }],
      })),
      create: vi.fn().mockReturnValue(of({ id: 'ms-1' })),
    };
    const { comp, router } = setup({ queryParams: { salesOrderId: 'so-1' }, service });

    expect(service.createFromSalesOrder).toHaveBeenCalledWith('so-1');
    comp.save();

    const dto = service.create.mock.calls[0][0];
    expect(dto.salesOrderId).toBe('so-1');
    expect(dto.items.map((i: any) => i.itemId)).toEqual(['pump', 'chiller']);
    expect(dto.items[1]).toEqual(expect.objectContaining({ startDate: '2026-01-01', noOfVisits: 4 }));
    expect(router.navigate).toHaveBeenCalledWith(['/maintenance/schedules', 'ms-1']);
  });

  it('edits rows, keeping visits and end date in step', () => {
    const service = {
      get: vi.fn().mockReturnValue(of({
        id: 'ms-42', companyId: 'comp-1', customerId: 'cust-1',
        items: [{ itemId: 'pump', serialNoId: 'sn-1', salesPersonId: 'sp-1', startDate: '2026-01-01T00:00:00', endDate: '2026-12-31T00:00:00', periodicity: MaintenancePeriodicity.Quarterly, noOfVisits: 4 }],
      })),
      update: vi.fn().mockReturnValue(of({ id: 'ms-42' })),
    };
    const { comp, toaster } = setup({ id: 'ms-42', service });
    const row = comp.rows.at(0);

    row.patchValue({ periodicity: MaintenancePeriodicity.Weekly });
    comp.updateVisits(row);
    expect(row.value.noOfVisits).toBe(52);

    row.patchValue({ noOfVisits: 2 });
    comp.updateEndDate(row);
    expect(row.value.endDate).toBe('2026-01-15');

    comp.save();
    expect(service.update).toHaveBeenCalledWith('ms-42', expect.objectContaining({
      items: [expect.objectContaining({ serialNoId: 'sn-1', salesPersonId: 'sp-1', periodicity: MaintenancePeriodicity.Weekly, noOfVisits: 2 })],
    }));
    expect(toaster.success).toHaveBeenCalledWith('::SuccessfullyUpdated');
  });

  it('does not save a row without dates', () => {
    const service = { create: vi.fn() };
    const { comp } = setup({ queryParams: { itemId: 'pump' }, service });
    comp.save();
    expect(service.create).not.toHaveBeenCalled();
  });
});
