import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { LocalizationService } from '@abp/ng.core';
import { ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { AutoRepeatListComponent } from './auto-repeat-list.component';
import { AutoRepeatService } from '../../proxy/core/auto-repeat.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('AutoRepeatListComponent', () => {
  it('prefills referenceDocumentId, type, and number from Set Recurring query params', () => {
    const autoRepeatService = {
      getList: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })),
      create: vi.fn().mockReturnValue(of({})),
    };

    const injector = Injector.create({
      providers: [
        { provide: AutoRepeatService, useValue: autoRepeatService },
        { provide: ToasterService, useValue: { success: vi.fn(), warn: vi.fn(), error: vi.fn() } },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of('cancel')) } },
        { provide: LocalizationService, useValue: { instant: (k: string) => k } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
        {
          provide: ActivatedRoute,
          useValue: {
            snapshot: {
              queryParams: {
                docType: 'SalesInvoice',
                docId: 'si-uuid-123',
                docNumber: 'SINV-2026-0001',
              },
            },
          },
        },
      ],
    });

    const comp = runInInjectionContext(injector, () => new AutoRepeatListComponent());
    comp.ngOnInit();

    expect(comp.showCreateForm).toBe(true);
    expect(comp.newRepeat.referenceDocumentType).toBe('SalesInvoice');
    expect(comp.newRepeat.referenceDocumentId).toBe('si-uuid-123');
    expect(comp.newRepeat.referenceDocumentNumber).toBe('SINV-2026-0001');

    comp.create();
    expect(autoRepeatService.create).toHaveBeenCalledWith(expect.objectContaining({
      referenceDocumentType: 'SalesInvoice',
      referenceDocumentId: 'si-uuid-123',
      referenceDocumentNumber: 'SINV-2026-0001',
      companyId: 'co-1',
    }));
  });
});
