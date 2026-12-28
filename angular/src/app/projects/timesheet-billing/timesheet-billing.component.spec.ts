import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { TimesheetBillingComponent } from './timesheet-billing.component';
import { TimesheetService } from '../../proxy/projects/timesheet.service';
import { ProjectService } from '../../proxy/projects/project.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('TimesheetBillingComponent', () => {
  function build(service: any, timesheetId: string | null) {
    const router = { navigate: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: { get: () => timesheetId } } } },
        { provide: Router, useValue: router },
        { provide: TimesheetService, useValue: service },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'cust-1', name: 'Acme' }] })) } },
        { provide: ProjectService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'p-1', customerId: 'cust-1' }] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'c-1' } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });
    const comp = runInInjectionContext(injector, () => new TimesheetBillingComponent());
    comp.ngOnInit();
    return { comp, router };
  }

  it('bills one timesheet, leaving out invoiced and non-billable logs', () => {
    const createInvoiceFromTimesheets = vi.fn().mockReturnValue(of({ invoiceId: 'si-1' }));
    const { comp, router } = build({
      createInvoiceFromTimesheets,
      get: vi.fn().mockReturnValue(of({
        id: 'ts-1', companyId: 'c-2', exchangeRate: 4,
        details: [
          { activityType: 'Dev', projectId: 'p-1', isBillable: true, billingHours: 2, billingAmount: 200 },
          { activityType: 'Dev', projectId: 'p-1', isBillable: true, billingHours: 1, billingAmount: 100 },
          { activityType: 'Dev', projectId: 'p-1', isBillable: true, billingHours: 5, billingAmount: 500, salesInvoiceId: 'si-0' },
          { activityType: 'Lunch', isBillable: false, billingHours: 0, billingAmount: 0 },
        ],
      })),
    }, 'ts-1');

    expect(comp.unbilledItems()).toEqual([{ activityType: 'Dev', totalHours: 3, totalAmount: 1200, entryCount: 2 }]);
    expect(comp.customerId).toBe('cust-1');
    expect(comp.canCreate).toBe(false);

    comp.itemId = 'item-1';
    comp.createInvoice();
    expect(createInvoiceFromTimesheets).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'c-2', customerId: 'cust-1', itemId: 'item-1', timesheetId: 'ts-1',
    }));
    expect(router.navigate).toHaveBeenCalledWith(['/sales/invoices', 'si-1']);
  });

  it('previews with the same filters that will be invoiced', () => {
    const getUnbilledSummary = vi.fn().mockReturnValue(of([{ activityType: 'Dev', totalHours: 1, totalAmount: 50, entryCount: 1 }]));
    const { comp } = build({ getUnbilledSummary }, null);
    comp.projectId = 'p-1';
    comp.fromDate = '2026-03-01';
    comp.onProjectChanged();

    expect(getUnbilledSummary).toHaveBeenLastCalledWith('c-1', 'p-1', '2026-03-01', '', 'cust-1');
    expect(comp.totalAmount()).toBe(50);
  });
});
