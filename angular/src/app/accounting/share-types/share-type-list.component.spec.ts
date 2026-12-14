import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { ShareTypeListComponent } from './share-type-list.component';
import { ShareTypeService } from '../../proxy/accounting/share-type.service';

describe('ShareTypeListComponent', () => {
  it('surfaces error toast when loading share types fails', () => {
    const toaster = { success: vi.fn(), error: vi.fn() };
    const service = {
      getList: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Share types failed' } } })),
      ),
      create: vi.fn(),
      delete: vi.fn(),
    };
    const injector = Injector.create({
      providers: [
        { provide: ShareTypeService, useValue: service },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ShareTypeListComponent());
    comp.ngOnInit();

    expect(toaster.error).toHaveBeenCalledWith('Share types failed');
  });
});
