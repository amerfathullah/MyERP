import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { MaintenanceScheduleListComponent } from './maintenance-schedule-list.component';
import { MaintenanceScheduleService } from '../../proxy/maintenance/maintenance-schedule.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('MaintenanceScheduleListComponent', () => {
  it('passes status, customer, and filter params to getList and summarises multi-item schedules', () => {
    const maintMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [{
          id: 'ms-1',
          status: 1,
          items: [{ itemName: 'Pump', periodicity: 3 }, { itemName: 'Chiller', periodicity: 3 }],
        }],
        totalCount: 1,
      })),
      submit: vi.fn().mockReturnValue(of({ id: 'ms-1', serialNoOwnershipWarning: 'Sold to another customer' })),
      cancel: vi.fn().mockReturnValue(of({ id: 'ms-1', status: 2 })),
      delete: vi.fn().mockReturnValue(of(void 0)),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn(), warn: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: MaintenanceScheduleService, useValue: maintMock },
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

    expect(maintMock.getList).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'comp-1',
      customerId: 'cust-1',
      status: 1,
      filter: 'Quarterly',
    }));
    expect(comp.getItemsLabel(comp.schedules()[0])).toBe('Pump +1');
    expect(comp.getPeriodicities(comp.schedules()[0])).toEqual(['::Quarterly']);

    comp.submitSchedule('ms-1');
    expect(toasterMock.warn).toHaveBeenCalledWith('Sold to another customer');
    expect(toasterMock.success).toHaveBeenCalledWith('::SuccessfullySubmitted');

    comp.cancelSchedule('ms-1');
    expect(maintMock.cancel).toHaveBeenCalledWith('ms-1');
    expect(toasterMock.success).toHaveBeenCalledWith('::SuccessfullyCancelled');

    comp.deleteSchedule('ms-1');
    expect(maintMock.delete).toHaveBeenCalledWith('ms-1');
    expect(toasterMock.success).toHaveBeenCalledWith('::SuccessfullyDeleted');
  });
});
