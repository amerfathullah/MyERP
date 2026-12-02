import { describe, it, expect, vi } from 'vitest';
import { of } from 'rxjs';
import { FormBuilder } from '@angular/forms';
import { Router } from '@angular/router';
import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { EmailCampaignFormComponent } from './email-campaign-form.component';
import { EmailCampaignService } from '../../proxy/crm/email-campaign.service';
import { CampaignService } from '../../proxy/crm/campaign.service';
import { LeadService } from '../../proxy/crm/lead.service';
import { AddressAndContactsService } from '../../proxy/crm/address-and-contacts.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('EmailCampaignFormComponent', () => {
  function createComponent() {
    const createSpy = vi.fn().mockReturnValue(of({ id: 'ec-1' }));
    const navigateSpy = vi.fn();

    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: navigateSpy } },
        { provide: EmailCampaignService, useValue: { create: createSpy } },
        { provide: CampaignService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'camp-1', campaignName: 'Q4 Launch' }] })) } },
        { provide: LeadService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'lead-1', fullName: 'Ali Hassan' }] })) } },
        {
          provide: AddressAndContactsService,
          useValue: {
            getReport: vi.fn().mockReturnValue(of({
              rows: [
                { contactId: 'ct-1', contactName: 'Siti Aminah', email: 'siti@buyer.my', partyName: 'Buyer Sdn Bhd' },
                { contactId: 'ct-1', contactName: 'Siti Aminah', email: 'siti@buyer.my', partyName: 'Buyer Sdn Bhd' },
                { contactId: null, contactName: null, partyName: 'No Contact Corp' },
              ],
            })),
          },
        },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const component = runInInjectionContext(injector, () => new EmailCampaignFormComponent());
    component.ngOnInit();
    return { component, createSpy, navigateSpy };
  }

  it('loads deduplicated Contact picker options and resets recipientId on recipient type switch', () => {
    const { component } = createComponent();

    expect(component.contacts()).toEqual([
      { id: 'ct-1', label: 'Siti Aminah (siti@buyer.my)' },
    ]);

    component.form.patchValue({ recipientId: 'lead-1', emailCampaignFor: 1 });
    component.onRecipientTypeChange();
    expect(component.form.get('recipientId')?.value).toBe('');
  });

  it('submits selected Contact recipient without manual GUID entry', () => {
    const { component, createSpy, navigateSpy } = createComponent();

    component.form.patchValue({
      campaignId: 'camp-1',
      emailCampaignFor: 1,
      recipientId: 'ct-1',
      startDate: '2026-12-05',
    });
    component.save();

    expect(createSpy).toHaveBeenCalledWith({
      campaignId: 'camp-1',
      emailCampaignFor: 1,
      recipientId: 'ct-1',
      startDate: '2026-12-05',
    });
    expect(navigateSpy).toHaveBeenCalledWith(['/crm/email-campaigns']);
  });
});
