import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { MaintenanceVisitListComponent } from './maintenance-visit-list.component';
import { MaintenanceVisitService } from '../../proxy/maintenance/maintenance-visit.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { CustomerService } from '../../proxy/sales/customer.service';

describe('MaintenanceVisitListComponent Delete Visit', () => {
  it('deletes open maintenance visit after confirmation via MaintenanceVisitService.delete', () => {
    const maintMock = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'mv-1', completionStatus: 0 }], totalCount: 1 })),
      delete: vi.fn().mockReturnValue(of(void 0)),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: MaintenanceVisitService, useValue: maintMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new MaintenanceVisitListComponent());
    comp.ngOnInit();
    comp.deleteVisit('mv-1');

    expect(maintMock.delete).toHaveBeenCalledWith('mv-1');
    expect(toasterMock.success).toHaveBeenCalledWith('::SuccessfullyDeleted');
    expect(maintMock.getList).toHaveBeenCalledTimes(2);
    expect(maintMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
  });

  it('surfaces nested ABP data.detail when deleteVisit fails', () => {
    const maintMock = {
      getList: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })),
      delete: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { data: { detail: 'Completed visits cannot be deleted' }, message: 'Failed' } } }))
      ),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: MaintenanceVisitService, useValue: maintMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new MaintenanceVisitListComponent());
    comp.deleteVisit('mv-1');

    expect(toasterMock.error).toHaveBeenCalledWith('Completed visits cannot be deleted');
  });
});
