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
        { provide: ActivatedRoute, useValue: { snapshot: { queryParams: { customerId: 'cust-9', salesInvoiceId: 'si-10' } } } },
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
});
