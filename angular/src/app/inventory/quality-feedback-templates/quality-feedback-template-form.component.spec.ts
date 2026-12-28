import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { QualityFeedbackTemplateFormComponent } from './quality-feedback-template-form.component';
import { QualityManagementService } from '../../proxy/inventory/quality-management.service';

describe('QualityFeedbackTemplateFormComponent', () => {
  it('loads existing template and saves via updateFeedbackTemplate', () => {
    const router = { navigate: vi.fn() };
    const toaster = { error: vi.fn(), success: vi.fn() };
    const service = {
      getFeedbackTemplate: vi.fn().mockReturnValue(of({
        id: 'tpl-1',
        templateName: 'Delivery Survey',
        parameters: [{ id: 'p1', parameter: 'Packaging' }],
      })),
      updateFeedbackTemplate: vi.fn().mockReturnValue(of({})),
      createFeedbackTemplate: vi.fn().mockReturnValue(of({})),
    };

    const injector = Injector.create({
      providers: [
        { provide: QualityManagementService, useValue: service },
        { provide: ToasterService, useValue: toaster },
        { provide: Router, useValue: router },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'tpl-1' } } } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new QualityFeedbackTemplateFormComponent());
    comp.ngOnInit();

    expect(comp.templateName).toBe('Delivery Survey');
    expect(comp.parameters).toEqual(['Packaging']);

    comp.parameters.push('Timeliness');
    comp.save();

    expect(service.updateFeedbackTemplate).toHaveBeenCalledWith('tpl-1', {
      templateName: 'Delivery Survey',
      parameters: ['Packaging', 'Timeliness'],
    });
  });
});
