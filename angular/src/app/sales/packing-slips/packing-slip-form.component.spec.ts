import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { PackingSlipFormComponent } from './packing-slip-form.component';
import { PackingSlipService } from '../../proxy/sales/packing-slip.service';
import { DeliveryNoteService } from '../../proxy/sales/delivery-note.service';

describe('PackingSlipFormComponent', () => {
  it('surfaces toaster error and clears isSaving when create fails', () => {
    const service = {
      create: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Invalid case range' } } }))),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: { get: () => null } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: PackingSlipService, useValue: service },
        { provide: DeliveryNoteService, useValue: {} },
        { provide: ToasterService, useValue: toaster },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PackingSlipFormComponent());
    comp.deliveryNote = { companyId: 'co-1' } as any;
    comp.deliveryNoteId = 'dn-1';
    comp.rows = [{ itemId: 'item-1', qty: 1 } as any];

    comp.save();

    expect(comp.isSaving).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Invalid case range');
  });

  it('surfaces nested ABP detail when loading delivery note fails', () => {
    const dnService = {
      get: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { data: { detail: 'Delivery note not found' } } } }))),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: { get: () => 'dn-404' } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: PackingSlipService, useValue: {} },
        { provide: DeliveryNoteService, useValue: dnService },
        { provide: ToasterService, useValue: toaster },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new PackingSlipFormComponent());
    comp.ngOnInit();

    expect(comp.isLoading).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Delivery note not found');
  });
});
