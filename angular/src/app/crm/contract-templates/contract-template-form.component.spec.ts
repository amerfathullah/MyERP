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
      renderContractTerms: vi.fn().mockReturnValue(of({ contractTerms: '' })),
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

  it('previews rendered terms with JSON context and updates fulfilment terms', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const router = { navigate: vi.fn() };
    const service = {
      get: vi.fn().mockReturnValue(of({
        id: 'tpl-1',
        title: 'MSA',
        contractTerms: 'For {{ party_name }}',
        requiresFulfilment: true,
        fulfilmentTerms: [{ id: 'f1', termText: 'Deliver docs' }],
      })),
      create: vi.fn().mockReturnValue(of({})),
      update: vi.fn().mockReturnValue(of({})),
      renderContractTerms: vi.fn().mockReturnValue(of({ templateId: 'tpl-1', contractTerms: 'For Acme' })),
    };

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ContractTemplateService, useValue: service },
        { provide: ToasterService, useValue: toaster },
        { provide: Router, useValue: router },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'tpl-1' } } } },
      ],
    });

    const component = runInInjectionContext(injector, () => new ContractTemplateFormComponent());
    component.ngOnInit();

    component.previewContextJson = '{"party_name":"Acme"}';
    component.previewTerms();
    expect(service.renderContractTerms).toHaveBeenCalledWith({
      templateId: 'tpl-1',
      context: { party_name: 'Acme' },
    });
    expect(component.renderedPreview()).toBe('For Acme');

    component.addTerm('Kickoff call');
    component.save();
    expect(service.update).toHaveBeenCalledWith('tpl-1', expect.objectContaining({
      title: 'MSA',
      fulfilmentTerms: [{ termText: 'Deliver docs' }, { termText: 'Kickoff call' }],
    }));
  });
});
