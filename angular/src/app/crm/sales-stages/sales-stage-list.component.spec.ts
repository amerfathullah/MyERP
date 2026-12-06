import { Injector, runInInjectionContext } from '@angular/core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { SalesStageListComponent } from './sales-stage-list.component';
import { SalesStageService } from '../../proxy/crm/sales-stage.service';

describe('SalesStageListComponent', () => {
  it('shows error toast when loading sales stages fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const service = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Stages load failed' } } }))),
      delete: vi.fn(),
    };

    const injector = Injector.create({
      providers: [
        { provide: SalesStageService, useValue: service },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SalesStageListComponent());
    comp.load();

    expect(toaster.error).toHaveBeenCalledWith('Stages load failed');
  });
});
