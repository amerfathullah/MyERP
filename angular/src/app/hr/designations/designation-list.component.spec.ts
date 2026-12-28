import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { DesignationListComponent } from './designation-list.component';
import { DesignationService } from '../../proxy/human-resources/designation.service';

describe('DesignationListComponent', () => {
  it('shows error toast and clears loading when loading designations fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const service = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Designations load failed' } } }))),
    };

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: DesignationService, useValue: service },
        { provide: ToasterService, useValue: toaster },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new DesignationListComponent());
    comp.loadDesignations();

    expect(comp.loading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Designations load failed');
  });

  it('trims designation name and blocks whitespace-only submissions', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const service = {
      getList: vi.fn().mockReturnValue(of({ items: [] })),
      create: vi.fn().mockReturnValue(of({})),
    };
    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: DesignationService, useValue: service },
        { provide: ToasterService, useValue: toaster },
        { provide: ConfirmationService, useValue: { warn: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new DesignationListComponent());
    comp.form.setValue({ name: '   ', description: '' });
    comp.save();
    expect(service.create).not.toHaveBeenCalled();

    comp.form.setValue({ name: '  Director  ', description: '  Exec  ' });
    comp.save();
    expect(service.create).toHaveBeenCalledWith({ name: 'Director', description: 'Exec' });
  });
});
