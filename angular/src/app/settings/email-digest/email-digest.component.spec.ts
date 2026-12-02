import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { EmailDigestComponent } from './email-digest.component';
import { EmailDigestService } from '../../proxy/core/email-digest.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('EmailDigestComponent', () => {
  it('surfaces toaster errors and resets busy flags when save or sendNow fails', () => {
    const service = {
      updateSettings: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Invalid recipients' } } }))),
      sendNow: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'SMTP down' } } }))),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };

    const injector = Injector.create({
      providers: [
        { provide: EmailDigestService, useValue: service },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new EmailDigestComponent());
    comp.save();
    comp.sendNow();

    expect(comp.saving()).toBe(false);
    expect(comp.sending()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Invalid recipients');
    expect(toaster.error).toHaveBeenCalledWith('SMTP down');
  });
});
