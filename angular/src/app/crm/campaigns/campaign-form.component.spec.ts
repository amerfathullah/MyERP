import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { CampaignFormComponent } from './campaign-form.component';
import { CampaignService } from '../../proxy/crm/campaign.service';
import { EmailTemplateService } from '../../proxy/core/email-template.service';

describe('CampaignFormComponent', () => {
  it('shows error toasts when email templates and campaign load fail', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const service = {
      get: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Campaign load failed' } } }))),
      create: vi.fn().mockReturnValue(of({})),
      update: vi.fn().mockReturnValue(of({})),
    };
    const emailTemplateService = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Templates load failed' } } }))),
    };

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: CampaignService, useValue: service },
        { provide: EmailTemplateService, useValue: emailTemplateService },
        { provide: ToasterService, useValue: toaster },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'camp-1' } } } },
      ],
    });

    const component = runInInjectionContext(injector, () => new CampaignFormComponent());
    component.ngOnInit();

    expect(toaster.error).toHaveBeenCalledWith('Templates load failed');
    expect(toaster.error).toHaveBeenCalledWith('Campaign load failed');
  });
});
