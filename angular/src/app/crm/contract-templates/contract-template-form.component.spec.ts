import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ContractTemplateFormComponent } from './contract-template-form.component';
import { ContractTemplateService } from '../../proxy/crm/contract-template.service';

describe('ContractTemplateFormComponent', () => {
  it('shows error toast when loading contract template fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const service = {
      get: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Template load failed' } } }))),
      create: vi.fn().mockReturnValue(of({})),
      update: vi.fn().mockReturnValue(of({})),
    };

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ContractTemplateService, useValue: service },
        { provide: ToasterService, useValue: toaster },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'tpl-1' } } } },
      ],
    });

    const component = runInInjectionContext(injector, () => new ContractTemplateFormComponent());
    component.ngOnInit();

    expect(toaster.error).toHaveBeenCalledWith('Template load failed');
  });
});
