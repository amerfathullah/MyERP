import { Injector, runInInjectionContext } from '@angular/core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { CompetitorListComponent } from './competitor-list.component';
import { CompetitorService } from '../../proxy/crm/competitor.service';

describe('CompetitorListComponent', () => {
  it('surfaces toaster error when load fails', () => {
    const service = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Load competitors failed' } } }))),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: CompetitorService, useValue: service },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new CompetitorListComponent());
    comp.load();

    expect(toaster.error).toHaveBeenCalledWith('Load competitors failed');
  });
});
