import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { MasterProductionScheduleFormComponent } from './master-production-schedule-form.component';
import { MasterProductionScheduleService } from '../../proxy/manufacturing/master-production-schedule.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { ManufacturingService } from '../../proxy/controllers/manufacturing.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('MasterProductionScheduleFormComponent', () => {
  it('requires confirmation before cancelling a master production schedule', () => {
    const serviceMock = {
      get: vi.fn().mockReturnValue(of({ id: 'mps-1', status: 1 })),
      cancel: vi.fn().mockReturnValue(of({})),
    };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.reject)) };
    const warehouseMock = { getList: vi.fn().mockReturnValue(of({ items: [] })) };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'mps-1' } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: MasterProductionScheduleService, useValue: serviceMock },
        { provide: WarehouseService, useValue: warehouseMock },
        { provide: ManufacturingService, useValue: { getBomList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: ConfirmationService, useValue: confirmationMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new MasterProductionScheduleFormComponent());
    comp.ngOnInit();
    expect(warehouseMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'co-1' }));
    comp.cancelSchedule();
    expect(serviceMock.cancel).not.toHaveBeenCalled();

    confirmationMock.warn.mockReturnValueOnce(of(Confirmation.Status.confirm));
    comp.cancelSchedule();
    expect(serviceMock.cancel).toHaveBeenCalledWith('mps-1');
  });

  it('surfaces toaster errors and resets saving state when actions fail', () => {
    const fail = () => throwError(() => ({ error: { error: { message: 'MPS boom' } } }));
    const serviceMock = {
      get: vi.fn().mockReturnValue(of({ id: 'mps-1', status: 0, items: [] })),
      update: vi.fn().mockImplementation(fail),
      fetchSalesOrders: vi.fn().mockImplementation(fail),
      fetchMaterialRequests: vi.fn().mockImplementation(fail),
      computeActualDemand: vi.fn().mockImplementation(fail),
      submit: vi.fn().mockImplementation(fail),
      cancel: vi.fn().mockImplementation(fail),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'mps-1' } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: MasterProductionScheduleService, useValue: serviceMock },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ManufacturingService, useValue: { getBomList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: confirmationMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new MasterProductionScheduleFormComponent());
    comp.ngOnInit();

    comp.save();
    comp.fetchSalesOrders();
    comp.fetchMaterialRequests();
    comp.computeActualDemand();
    comp.submit();
    comp.cancelSchedule();

    expect(comp.saving()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledTimes(6);
    expect(toasterMock.error).toHaveBeenCalledWith('MPS boom');
  });
});
