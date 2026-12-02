import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { InventoryAgingService } from '../../proxy/inventory/inventory-aging.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { InventoryAgingComponent } from './inventory-aging.component';

describe('InventoryAgingComponent', () => {
  it('surfaces error toast and clears loading when loadReport fails', () => {
    const agingService = {
      getReport: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Aging query failed' } } }))
      ),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: InventoryAgingService, useValue: agingService },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new InventoryAgingComponent());
    comp.loadReport();

    expect(comp.loading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Aging query failed');
  });
});
