import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { IndustryTypeFormComponent } from './industry-type-form.component';
import { IndustryTypeService } from '../../proxy/crm/industry-type.service';

describe('IndustryTypeFormComponent', () => {
  it('shows error toast when loading industry type fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const service = {
      get: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Industry type load failed' } } }))),
      create: vi.fn().mockReturnValue(of({})),
      update: vi.fn().mockReturnValue(of({})),
    };

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: IndustryTypeService, useValue: service },
        { provide: ToasterService, useValue: toaster },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'ind-1' } } } },
      ],
    });

    const component = runInInjectionContext(injector, () => new IndustryTypeFormComponent());
    component.ngOnInit();

    expect(toaster.error).toHaveBeenCalledWith('Industry type load failed');
  });
});
