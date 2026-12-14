import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { CashierClosingListComponent } from './cashier-closing-list.component';
import { CashierClosingService } from '../../proxy/accounting/cashier-closing.service';

describe('CashierClosingListComponent', () => {
  it('paginates with skipCount, resets on filter change, and surfaces load errors', () => {
    const toaster = { error: vi.fn() };
    const service = {
      getList: vi.fn()
        .mockReturnValueOnce(of({ items: [], totalCount: 35 }))
        .mockReturnValueOnce(of({ items: [], totalCount: 35 }))
        .mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Cashier load failed' } } }))),
    };
    const injector = Injector.create({
      providers: [
        { provide: CashierClosingService, useValue: service },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new CashierClosingListComponent());
    comp.ngOnInit();
    expect(comp.totalCount).toBe(35);

    comp.onPageChange({ pageIndex: 1, pageSize: 20 });
    expect(service.getList).toHaveBeenLastCalledWith(expect.objectContaining({ skipCount: 20, maxResultCount: 20 }));

    comp.filterText = 'CC-001';
    comp.onFilterChange();
    expect(comp.currentPage).toBe(0);
    expect(toaster.error).toHaveBeenCalledWith('Cashier load failed');
  });
});
