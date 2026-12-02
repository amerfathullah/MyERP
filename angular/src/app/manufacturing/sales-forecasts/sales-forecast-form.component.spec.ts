import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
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
});
