import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { HolidayListListComponent } from './holiday-list-list.component';
import { HolidayListService } from '../../proxy/human-resources/holiday-list.service';

describe('HolidayListListComponent', () => {
  it('shows error toast and clears loading when loading holiday lists fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const service = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Holiday lists failed' } } }))),
    };

    const injector = Injector.create({
      providers: [
        { provide: HolidayListService, useValue: service },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new HolidayListListComponent());
    comp.ngOnInit();

    expect(comp.isLoading).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Holiday lists failed');
  });
});
