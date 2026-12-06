import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { EmailCampaignListComponent } from './email-campaign-list.component';
import { EmailCampaignService } from '../../proxy/crm/email-campaign.service';

describe('EmailCampaignListComponent', () => {
  it('shows error toast when loading email campaigns fails', () => {
    const toaster = { error: vi.fn(), success: vi.fn() };
    const service = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Email campaigns load failed' } } }))),
      unsubscribe: vi.fn().mockReturnValue(of({})),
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
});
