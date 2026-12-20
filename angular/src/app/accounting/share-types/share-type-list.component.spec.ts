import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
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

  it('surfaces nested ABP data.detail and data.reason errors on create and delete failure', () => {
    const toaster = { success: vi.fn(), error: vi.fn() };
    const service = {
      getList: vi.fn().mockReturnValue(of({ items: [] })),
      create: vi.fn().mockReturnValueOnce(
        throwError(() => ({ error: { error: { data: { detail: 'Duplicate share type title' }, message: 'Generic error' } } })),
      ),
      delete: vi.fn().mockReturnValueOnce(
        throwError(() => ({ error: { error: { data: { reason: 'Share type in use by transfers' }, message: 'Delete failed' } } })),
      ),
    };
    const injector = Injector.create({
      providers: [
        { provide: ShareTypeService, useValue: service },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ShareTypeListComponent());
    comp.newTitle = 'Ordinary';
    comp.add();
    comp.remove({ id: 'st-1' } as any);

    expect(toaster.error).toHaveBeenCalledWith('Duplicate share type title');
    expect(toaster.error).toHaveBeenCalledWith('Share type in use by transfers');
  });
});
