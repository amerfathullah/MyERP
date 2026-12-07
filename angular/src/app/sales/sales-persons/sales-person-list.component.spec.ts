import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, expect, it, vi } from 'vitest';
import { SalesPersonListComponent } from './sales-person-list.component';
import { SalesPersonService } from '../../proxy/sales/sales-person.service';

describe('SalesPersonListComponent', () => {
  it('surfaces error toast and clears loading when list load fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn(), warn: vi.fn() };
    const service = { getList: vi.fn(() => throwError(() => new Error('network'))) };

    const injector = Injector.create({
      providers: [
        { provide: SalesPersonService, useValue: service },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const component = runInInjectionContext(injector, () => new SalesPersonListComponent());
    component.ngOnInit();

    expect(component.isLoading).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('::FailedToLoadData');
  });
});
