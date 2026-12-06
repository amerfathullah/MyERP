import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { InventoryTurnoverComponent } from './inventory-turnover.component';
import { InventoryTurnoverService } from '../../../proxy/inventory/inventory-turnover.service';
import { CompanyContextService } from '../../../shared/services/company-context.service';

describe('InventoryTurnoverComponent', () => {
  it('surfaces toaster error and clears loading when turnover report fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: InventoryTurnoverService, useValue: { getReport: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Turnover failed' } } }))) } },
        { provide: CompanyContextService, useValue: { selectedCompanyId: () => 'co-1', currentCompanyId: () => 'co-1' } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new InventoryTurnoverComponent());
    comp.ngOnInit();

    expect(comp.loading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Turnover failed');
  });
});
