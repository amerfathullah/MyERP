import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { SubcontractingBomListComponent } from './subcontracting-bom-list.component';
import { SubcontractingBomService } from '../../proxy/purchasing/subcontracting-bom.service';

describe('SubcontractingBomListComponent', () => {
  it('paginates with skipCount and surfaces load errors', () => {
    const toaster = { success: vi.fn(), error: vi.fn() };
    const service = {
      getList: vi.fn()
        .mockReturnValueOnce(of({ items: [], totalCount: 50 }))
        .mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Subcontracting BOM load failed' } } }))),
      delete: vi.fn(),
    };
    const injector = Injector.create({
      providers: [
        { provide: SubcontractingBomService, useValue: service },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SubcontractingBomListComponent());
    comp.ngOnInit();
    expect(comp.totalCount).toBe(50);
    expect(service.getList).toHaveBeenCalledWith({ skipCount: 0, maxResultCount: 20 });

    comp.onPageChange({ pageIndex: 2, pageSize: 20 });
    expect(service.getList).toHaveBeenLastCalledWith({ skipCount: 40, maxResultCount: 20 });
    expect(toaster.error).toHaveBeenCalledWith('Subcontracting BOM load failed');
  });
});
