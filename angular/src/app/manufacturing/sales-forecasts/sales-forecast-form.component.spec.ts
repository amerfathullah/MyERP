import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { SalesForecastFormComponent } from './sales-forecast-form.component';
import { SalesForecastService } from '../../proxy/manufacturing/sales-forecast.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('SalesForecastFormComponent', () => {
  it('requires confirmation before cancelling a sales forecast', () => {
    const serviceMock = {
      get: vi.fn().mockReturnValue(of({ id: 'sf-1', status: 1, frequency: 'Monthly' })),
      cancel: vi.fn().mockReturnValue(of({})),
    };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.reject)) };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'sf-1' } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: SalesForecastService, useValue: serviceMock },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: ConfirmationService, useValue: confirmationMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SalesForecastFormComponent());
    comp.ngOnInit();
    comp.cancelForecast();
    expect(serviceMock.cancel).not.toHaveBeenCalled();

    confirmationMock.warn.mockReturnValueOnce(of(Confirmation.Status.confirm));
    comp.cancelForecast();
    expect(serviceMock.cancel).toHaveBeenCalledWith('sf-1');
  });

  it('surfaces error toasts when submit, generateDemand, cancel, or createMps fails', () => {
    const serviceMock = {
      get: vi.fn().mockReturnValue(of({ id: 'sf-1', status: 0, frequency: 'Monthly' })),
      generateDemand: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'No historical data' } } }))),
      submit: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Forecast incomplete' } } }))),
      cancel: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Linked MPS exists' } } }))),
      createMps: vi.fn().mockReturnValue(throwError(() => ({}))),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const confirmationMock = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'sf-1' } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: SalesForecastService, useValue: serviceMock },
        { provide: WarehouseService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: toasterMock },
        { provide: ConfirmationService, useValue: confirmationMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SalesForecastFormComponent());
    comp.ngOnInit();
    comp.generateDemand();
    comp.submit();
    comp.cancelForecast();
    comp.createMps();

    expect(comp.saving()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('No historical data');
    expect(toasterMock.error).toHaveBeenCalledWith('Forecast incomplete');
    expect(toasterMock.error).toHaveBeenCalledWith('Linked MPS exists');
    expect(toasterMock.error).toHaveBeenCalledWith('::OperationFailed');
  });

  it('scopes parent group warehouses to the active company', () => {
    const warehouseMock = {
      getList: vi.fn().mockReturnValue(of({
        items: [
          { id: 'wh-g1', name: 'Co1 Group', companyId: 'co-1', isGroup: true },
          { id: 'wh-l1', name: 'Co1 Leaf', companyId: 'co-1', isGroup: false },
          { id: 'wh-g2', name: 'Co2 Group', companyId: 'co-2', isGroup: true },
        ],
      })),
    };
    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: SalesForecastService, useValue: {} },
        { provide: WarehouseService, useValue: warehouseMock },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SalesForecastFormComponent());
    comp.ngOnInit();

    expect(warehouseMock.getList).toHaveBeenCalledWith(expect.objectContaining({ companyId: 'co-1' }));
    expect(comp.warehouses().map(w => w.id)).toEqual(['wh-g1']);
  });
});
