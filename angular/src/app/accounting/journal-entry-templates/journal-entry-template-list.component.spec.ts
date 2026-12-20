import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { JournalEntryTemplateListComponent } from './journal-entry-template-list.component';
import { JournalEntryTemplateService } from '../../proxy/accounting/journal-entry-template.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('JournalEntryTemplateListComponent', () => {
  it('surfaces toaster errors when loadData or delete fails', () => {
    const service = {
      getList: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Load templates failed' } } }))),
      delete: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Template in use' } } }))),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };
    const confirmation = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };

    const injector = Injector.create({
      providers: [
        { provide: JournalEntryTemplateService, useValue: service },
        { provide: ConfirmationService, useValue: confirmation },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new JournalEntryTemplateListComponent());
    comp.loadData();
    expect(comp.isLoading()).toBe(false);
    expect(toaster.error).toHaveBeenCalledWith('Load templates failed');

    comp.delete({ id: 'tpl-1' } as any);
    expect(toaster.error).toHaveBeenCalledWith('Template in use');
  });

  it('prefers nested ABP data.detail and data.reason on template list failures', () => {
    const service = {
      getList: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Generic', data: { detail: 'Company context missing' } } } }))
      ),
      delete: vi.fn().mockReturnValue(
        throwError(() => ({ error: { error: { message: 'Generic', data: { reason: 'Template referenced by recurring schedule' } } } }))
      ),
    };
    const toaster = { success: vi.fn(), error: vi.fn() };
    const confirmation = { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) };

    const injector = Injector.create({
      providers: [
        { provide: JournalEntryTemplateService, useValue: service },
        { provide: ConfirmationService, useValue: confirmation },
        { provide: ToasterService, useValue: toaster },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new JournalEntryTemplateListComponent());
    comp.loadData();
    expect(toaster.error).toHaveBeenCalledWith('Company context missing');

    comp.delete({ id: 'tpl-1' } as any);
    expect(toaster.error).toHaveBeenCalledWith('Template referenced by recurring schedule');
  });
});
