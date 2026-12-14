import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { InstallationNoteFormComponent } from './installation-note-form.component';
import { InstallationNoteService } from '../../proxy/sales/installation-note.service';
import { DeliveryNoteService } from '../../proxy/sales/delivery-note.service';

describe('InstallationNoteFormComponent', () => {
  it('surfaces toaster error and clears isSaving when create fails', () => {
    const service = {
      create: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Over-installed qty' } } }))),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: { get: () => null } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: InstallationNoteService, useValue: service },
        { provide: DeliveryNoteService, useValue: {} },
        { provide: ToasterService, useValue: toaster },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new InstallationNoteFormComponent());
    comp.deliveryNote = { companyId: 'co-1', customerId: 'cust-1' } as any;
    comp.deliveryNoteId = 'dn-1';
    comp.rows = [{ itemId: 'item-1', qty: 2 } as any];

    comp.save();

    expect(comp.isSaving).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Over-installed qty');
  });

  it('surfaces nested ABP detail when loading delivery note fails', () => {
    const dnService = {
      get: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { data: { detail: 'Delivery note cancelled' } } } }))),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: { get: () => 'dn-1' } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: InstallationNoteService, useValue: {} },
        { provide: DeliveryNoteService, useValue: dnService },
        { provide: ToasterService, useValue: toaster },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new InstallationNoteFormComponent());
    comp.ngOnInit();

    expect(comp.isLoading).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Delivery note cancelled');
  });
});
