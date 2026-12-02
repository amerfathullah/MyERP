import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AssetCapitalizationService } from '../../proxy/assets/asset-capitalization.service';
import { AssetCapitalizationDetailComponent } from './asset-capitalization-detail.component';

describe('AssetCapitalizationDetailComponent', () => {
  it('surfaces error toasts on load, submit, and cancel failures', () => {
    const service = {
      get: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Capitalization not found' } } }))),
      submit: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Stock insufficient' } } }))),
      cancel: vi.fn().mockReturnValue(throwError(() => ({}))),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'cap-1' } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: AssetCapitalizationService, useValue: service },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AssetCapitalizationDetailComponent());
    comp.load('cap-1');
    comp.cap.set({ id: 'cap-1', status: 0 } as any);
    comp.submit();
    comp.cancel();

    expect(comp.loading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Capitalization not found');
    expect(toaster.error).toHaveBeenCalledWith('Stock insufficient');
    expect(toaster.error).toHaveBeenCalledWith('::OperationFailed');
  });
});
