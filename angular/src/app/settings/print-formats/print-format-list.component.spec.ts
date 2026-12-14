import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { PrintFormatListComponent } from './print-format-list.component';
import { PrintFormatService } from '../../proxy/settings/print-format.service';

describe('PrintFormatListComponent', () => {
  it('paginates with skipCount and surfaces error toast on failure', () => {
    const toaster = { error: vi.fn() };
    const service = {
      getList: vi.fn()
        .mockReturnValueOnce(of({ items: [], totalCount: 32 }))
        .mockReturnValueOnce(throwError(() => ({ error: { error: { message: 'Print format failed' } } }))),
    };
    const injector = Injector.create({
      providers: [
        { provide: PrintFormatService, useValue: service },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PrintFormatListComponent());
    comp.ngOnInit();
    expect(comp.totalCount).toBe(32);

    comp.onPageChange({ pageIndex: 1, pageSize: 20 });
    expect(service.getList).toHaveBeenLastCalledWith({ skipCount: 20, maxResultCount: 20 });
    expect(toaster.error).toHaveBeenCalledWith('Print format failed');
  });
});
