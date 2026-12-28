import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { MaintenanceScheduleFormComponent } from './maintenance-schedule-form.component';
import { MaintenanceService } from '../../proxy/assets/maintenance.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { SalesInvoiceService } from '../../proxy/sales/sales-invoice.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('MaintenanceScheduleFormComponent', () => {
  it('loads company context and prefills customerId, companyId, and itemId from salesInvoiceId queryParam', () => {
    const companyLoad = vi.fn();
    const siService = {
      get: vi.fn().mockReturnValue(of({
        id: 'si-10',
        companyId: 'comp-2',
        customerId: 'cust-9',
        items: [{ itemId: 'itm-pump-1' }],
      })),
    };
    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null }, queryParams: { customerId: 'cust-9', salesInvoiceId: 'si-10' } } } },
        { provide: MaintenanceService, useValue: { createSchedule: vi.fn().mockReturnValue(of({ id: 'ms-1' })) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: SalesInvoiceService, useValue: siService },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: CompanyContextService, useValue: { load: companyLoad, currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new MaintenanceScheduleFormComponent());
    comp.ngOnInit();

    expect(companyLoad).toHaveBeenCalled();
    expect(siService.get).toHaveBeenCalledWith('si-10');
    expect(comp.form.get('companyId')?.value).toBe('comp-2');
    expect(comp.form.get('customerId')?.value).toBe('cust-9');
    expect(comp.form.get('itemId')?.value).toBe('itm-pump-1');
  });

  it('loads existing schedule in edit mode, recalculates endDate from visits, and calls updateSchedule', () => {
    const maintMock = {
      getSchedule: vi.fn().mockReturnValue(of({
        id: 'ms-42',
        companyId: 'comp-1',
        customerId: 'cust-1',
        itemId: 'itm-1',
        serialNoId: 'sn-1',
        salesPersonId: 'sp-1',
        startDate: '2026-01-01T00:00:00Z',
        endDate: '2026-12-31T00:00:00Z',
        periodicity: 'Quarterly',
        noOfVisits: 4,
      })),
      updateSchedule: vi.fn().mockReturnValue(of({ id: 'ms-42' })),
      createSchedule: vi.fn(),
    };
    const routerMock = { navigate: vi.fn() };
    const toasterMock = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: (k: string) => k === 'id' ? 'ms-42' : null }, queryParams: {} } } },
        { provide: MaintenanceService, useValue: maintMock },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: Router, useValue: routerMock },
        { provide: CompanyContextService, useValue: { load: vi.fn(), currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new MaintenanceScheduleFormComponent());
    comp.ngOnInit();

    expect(comp.isEditMode()).toBe(true);
    expect(comp.form.get('serialNoId')?.value).toBe('sn-1');
    expect(comp.form.get('noOfVisits')?.value).toBe(4);

    comp.form.patchValue({ periodicity: 'Weekly', noOfVisits: 2 });
    comp.recalculateEndDateFromVisits();
    expect(comp.form.get('endDate')?.value).toBe('2026-01-15');

    comp.save();
    expect(maintMock.updateSchedule).toHaveBeenCalledWith('ms-42', expect.objectContaining({
      serialNoId: 'sn-1',
      salesPersonId: 'sp-1',
      periodicity: 'Weekly',
      noOfVisits: 2,
    }));
    expect(toasterMock.success).toHaveBeenCalledWith('::SuccessfullyUpdated');
    expect(routerMock.navigate).toHaveBeenCalledWith(['/maintenance/schedules', 'ms-42']);
  });
});
