import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ProspectListComponent } from './prospect-list.component';
import { ProspectService } from '../../proxy/crm/prospect.service';

describe('ProspectListComponent', () => {
  it('shows error toast when loading prospects fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const service = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Prospects load failed' } } }))),
    };

    const injector = Injector.create({
      providers: [
        { provide: ProspectService, useValue: service },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ProspectListComponent());
    comp.loadData();

    expect(toaster.error).toHaveBeenCalledWith('Prospects load failed');
  });
});
