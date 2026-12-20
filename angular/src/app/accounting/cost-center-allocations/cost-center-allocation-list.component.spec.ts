import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { CostCenterAllocationListComponent } from './cost-center-allocation-list.component';
import { CostCenterService } from '../../proxy/accounting/cost-center.service';
import { CostCenterAllocationService } from '../../proxy/accounting/cost-center-allocation.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('CostCenterAllocationListComponent', () => {
  function createComponent() {
    const ccServiceMock = { getList: vi.fn().mockReturnValue(of({ items: [] })) };
    const allocServiceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [] })),
      create: vi.fn().mockReturnValue(of({ id: 'a-1' })),
      toggleActive: vi.fn().mockReturnValue(of(void 0)),
      delete: vi.fn().mockReturnValue(of(void 0)),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };

    const injector = Injector.create({
      providers: [
        { provide: CostCenterService, useValue: ccServiceMock },
        { provide: CostCenterAllocationService, useValue: allocServiceMock },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: confirmationMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new CostCenterAllocationListComponent());
    comp.ngOnInit();
    return { comp, allocServiceMock, toasterMock };
  }

  it('surfaces error toast when allocation create, toggleActive, or delete fails', () => {
    const { comp, allocServiceMock, toasterMock } = createComponent();
    allocServiceMock.create.mockReturnValueOnce(throwError(() => ({ error: { error: { data: { detail: 'Must total 100%' } } } })));
    allocServiceMock.toggleActive.mockReturnValueOnce(throwError(() => ({ error: { error: { data: { reason: 'Allocation locked by GL' }, message: 'Overlapping allocation' } } })));
    allocServiceMock.delete.mockReturnValueOnce(throwError(() => ({})));

    comp.createAllocation();
    comp.toggleActive('a-1');
    comp.deleteAllocation('a-1');

    expect(toasterMock.error).toHaveBeenCalledWith('Must total 100%');
    expect(toasterMock.error).toHaveBeenCalledWith('Allocation locked by GL');
    expect(toasterMock.error).toHaveBeenCalledWith('::OperationFailed');
  });

  it('scopes cost centers to non-group entries of the active company', () => {
    const ccServiceMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'cc-leaf', name: 'Main - C1', companyId: 'comp-1', isGroup: false },
          { id: 'cc-group', name: 'Root - C1', companyId: 'comp-1', isGroup: true },
          { id: 'cc-other', name: 'Main - C2', companyId: 'comp-2', isGroup: false },
        ],
      })),
    };
    const injector = Injector.create({
      providers: [
        { provide: CostCenterService, useValue: ccServiceMock },
        { provide: CostCenterAllocationService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new CostCenterAllocationListComponent());
    comp.ngOnInit();

    expect(ccServiceMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'comp-1' }));
    expect(comp.costCenters().map(cc => cc.id)).toEqual(['cc-leaf']);
  });
});
