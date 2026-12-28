import { Injector, runInInjectionContext, signal } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { DowntimeEntryListComponent } from './downtime-entry-list.component';
import { DowntimeEntryService } from '../../proxy/manufacturing/downtime-entry.service';
import { ManufacturingService } from '../../proxy/controllers/manufacturing.service';
import { EmployeeService } from '../../proxy/human-resources/employee.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('DowntimeEntryListComponent', () => {
  it('scopes operator employee lookup to the active company', () => {
    const downtimeMock = { getList: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })), delete: vi.fn() };
    const employeeMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'emp-2', firstName: 'Hafiz', lastName: 'Razak' }] })),
    };

    const injector = Injector.create({
      providers: [
        { provide: DowntimeEntryService, useValue: downtimeMock },
        { provide: ManufacturingService, useValue: { getWorkstationList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: EmployeeService, useValue: employeeMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-mfg-2') } },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new DowntimeEntryListComponent());
    comp.ngOnInit();

    expect(downtimeMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-mfg-2' }));
    expect(employeeMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-mfg-2' }));
    expect(comp.operatorName('emp-2')).toBe('Hafiz Razak');
  });

  it('shows error toast when deleting a downtime entry fails', () => {
    const downtimeMock = {
      getList: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })),
      delete: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Delete blocked' } } }))),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: DowntimeEntryService, useValue: downtimeMock },
        { provide: ManufacturingService, useValue: { getWorkstationList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: EmployeeService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-mfg-2') } },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new DowntimeEntryListComponent());
    comp.remove({ id: 'dt-1' });
    expect(toasterMock.error).toHaveBeenCalledWith('Delete blocked');
  });
});
