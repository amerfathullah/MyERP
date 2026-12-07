import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { TerritoryWiseSalesComponent } from './territory-wise-sales.component';
import { TerritoryWiseSalesService } from '../../../proxy/sales/territory-wise-sales.service';
import { TerritoryService } from '../../../proxy/core/territory.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';

describe('TerritoryWiseSalesComponent', () => {
  it('surfaces backend error via ToasterService when loadReport fails', () => {
    const reportServiceMock = {
      getReport: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Territory sales query failed' } } }))
      ),
    };
    const toasterMock = { error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: TerritoryWiseSalesService, useValue: reportServiceMock },
        { provide: TerritoryService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { selectedCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new TerritoryWiseSalesComponent());
    comp.ngOnInit();

    expect(comp.loading()).toBe(false);
    expect(toasterMock.error).toHaveBeenCalledWith('Territory sales query failed');
  });
});
