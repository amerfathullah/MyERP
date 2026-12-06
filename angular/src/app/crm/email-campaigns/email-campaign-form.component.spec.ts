import { Injector, runInInjectionContext, signal } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { EmailCampaignFormComponent } from './email-campaign-form.component';
import { EmailCampaignService } from '../../proxy/crm/email-campaign.service';
import { CampaignService } from '../../proxy/crm/campaign.service';
import { LeadService } from '../../proxy/crm/lead.service';
import { AddressAndContactsService } from '../../proxy/crm/address-and-contacts.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('EmailCampaignFormComponent', () => {
  it('shows error toasts when campaigns, leads, and contacts fail to load', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: EmailCampaignService, useValue: { create: vi.fn().mockReturnValue(of({})) } },
        { provide: CampaignService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Campaigns failed' } } }))) } },
        { provide: LeadService, useValue: { getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Leads failed' } } }))) } },
        { provide: AddressAndContactsService, useValue: { getReport: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Contacts failed' } } }))) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: signal('comp-1') } },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const component = runInInjectionContext(injector, () => new EmailCampaignFormComponent());
    component.ngOnInit();

    expect(toaster.error).toHaveBeenCalledWith('Campaigns failed');
    expect(toaster.error).toHaveBeenCalledWith('Leads failed');
    expect(toaster.error).toHaveBeenCalledWith('Contacts failed');
  });
});
