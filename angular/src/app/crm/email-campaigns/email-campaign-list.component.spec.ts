import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { EmailCampaignListComponent } from './email-campaign-list.component';
import { EmailCampaignService } from '../../proxy/crm/email-campaign.service';
import { CampaignService } from '../../proxy/crm/campaign.service';

describe('EmailCampaignListComponent', () => {
  it('shows error toast when loading email campaigns fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const service = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Email campaigns load failed' } } }))),
      unsubscribe: vi.fn().mockReturnValue(of({})),
      refreshStatus: vi.fn().mockReturnValue(of({})),
      delete: vi.fn().mockReturnValue(of(void 0)),
    };

    const injector = Injector.create({
      providers: [
        { provide: EmailCampaignService, useValue: service },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const component = runInInjectionContext(injector, () => new EmailCampaignListComponent());
    component.load();

    expect(toaster.error).toHaveBeenCalledWith('Email campaigns load failed');
  });

  it('passes campaignId and status filters to getList and supports refreshStatus, confirmed unsubscribe, and delete', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const confirmation = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };
    const campaignService = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'camp-1', campaignName: 'Q1 Drip' }] })),
    };
    const service = {
      getList: vi.fn().mockReturnValue(of({ items: [{ id: 'ec-1', campaignId: 'camp-1', campaignName: 'Q1 Drip', recipientName: 'Alice (a@x.com)', status: 1 }] })),
      unsubscribe: vi.fn().mockReturnValue(of({})),
      refreshStatus: vi.fn().mockReturnValue(of({})),
      delete: vi.fn().mockReturnValue(of(void 0)),
    };

    const injector = Injector.create({
      providers: [
        { provide: EmailCampaignService, useValue: service },
        { provide: CampaignService, useValue: campaignService },
        { provide: ConfirmationService, useValue: confirmation },
        { provide: ToasterService, useValue: toaster },
      ],
    });

    const component = runInInjectionContext(injector, () => new EmailCampaignListComponent());
    component.ngOnInit();
    expect(component.campaigns().length).toBe(1);

    component.filterCampaignId = 'camp-1';
    component.filterStatus = 1;
    component.load();

    expect(service.getList).toHaveBeenLastCalledWith(
      expect.objectContaining({ campaignId: 'camp-1', status: 1 }),
    );

    const row = component.items()[0];
    component.refreshStatus(row);
    expect(service.refreshStatus).toHaveBeenCalledWith('ec-1');

    component.unsubscribe(row);
    expect(confirmation.warn).toHaveBeenCalledWith('::UnsubscribeConfirmation', '::AreYouSure');
    expect(service.unsubscribe).toHaveBeenCalledWith('ec-1');

    component.delete(row);
    expect(confirmation.warn).toHaveBeenCalledWith('::AreYouSureToDelete', '::AreYouSure');
    expect(service.delete).toHaveBeenCalledWith('ec-1');
  });
});
