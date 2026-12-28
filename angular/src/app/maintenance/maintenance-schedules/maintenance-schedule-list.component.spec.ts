import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { MaintenanceScheduleListComponent } from './maintenance-schedule-list.component';
import { MaintenanceService } from '../../proxy/assets/maintenance.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('MaintenanceScheduleListComponent', () => {
  it('passes status, customer, and filter params to getScheduleList and computes completed count', () => {
    const maintMock = {
      getScheduleList: vi.fn().mockReturnValue(of({
        items: [{
          id: 'ms-1',
          status: 1,
          periodicity: 'Quarterly',
          details: [{ id: 'd1', isCompleted: true }, { id: 'd2', isCompleted: false }],
        }],
        totalCount: 1,
      })),
      submitSchedule: vi.fn().mockReturnValue(of({ id: 'ms-1', serialNoOwnershipWarning: 'Sold to another customer' })),
      cancelSchedule: vi.fn().mockReturnValue(of({ id: 'ms-1', status: 2 })),
      deleteSchedule: vi.fn().mockReturnValue(of(void 0)),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn(), warn: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: MaintenanceService, useValue: maintMock },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new MaintenanceScheduleListComponent());
    comp.filterStatus = 1;
    comp.filterCustomerId = 'cust-1';
    comp.searchTerm = 'Quarterly';
    comp.onSearch();

    expect(maintMock.getScheduleList).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'comp-1',
      customerId: 'cust-1',
      status: 1,
      filter: 'Quarterly',
    }));
    expect(comp.getCompletedVisitsCount(comp.schedules()[0])).toBe(1);

    comp.submitSchedule('ms-1');
    expect(toasterMock.warn).toHaveBeenCalledWith('Sold to another customer');
    expect(toasterMock.success).toHaveBeenCalledWith('::SuccessfullySubmitted');

    comp.cancelSchedule('ms-1');
    expect(maintMock.cancelSchedule).toHaveBeenCalledWith('ms-1');
    expect(toasterMock.success).toHaveBeenCalledWith('::SuccessfullyCancelled');

    comp.deleteSchedule('ms-1');
    expect(maintMock.deleteSchedule).toHaveBeenCalledWith('ms-1');
    expect(toasterMock.success).toHaveBeenCalledWith('::SuccessfullyDeleted');
  });
});
