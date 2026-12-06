import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { SalesStageFormComponent } from './sales-stage-form.component';
import { SalesStageService } from '../../proxy/crm/sales-stage.service';

describe('SalesStageFormComponent', () => {
  it('shows error toast when loading sales stage fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const service = {
      get: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Stage load failed' } } }))),
      create: vi.fn().mockReturnValue(of({})),
      update: vi.fn().mockReturnValue(of({})),
    };

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: SalesStageService, useValue: service },
        { provide: ToasterService, useValue: toaster },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'stage-1' } } } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new SalesStageFormComponent());
    comp.ngOnInit();

    expect(toaster.error).toHaveBeenCalledWith('Stage load failed');
  });
});
