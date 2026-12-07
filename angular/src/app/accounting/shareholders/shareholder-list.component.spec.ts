import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { ShareholderListComponent } from './shareholder-list.component';
import { ShareholderService } from '../../proxy/accounting/shareholder.service';

describe('ShareholderListComponent', () => {
  it('stops loading and surfaces an error toast when loading shareholders fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const service = {
      getList: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Shareholders load failed' } } })),
      ),
    };
    const injector = Injector.create({
      providers: [
        { provide: ShareholderService, useValue: service },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ShareholderListComponent());
    comp.load();

    expect(comp.isLoading).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Shareholders load failed');
  });
});
