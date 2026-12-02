import { Injector, runInInjectionContext } from '@angular/core';
import { Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { HolidayListFormComponent } from './holiday-list-form.component';
import { HolidayListService } from '../../proxy/human-resources';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('HolidayListFormComponent', () => {
  it('passes active companyId from CompanyContextService when creating a holiday list', () => {
    const createMock = vi.fn().mockReturnValue(of({ id: 'hl-1' }));

    const injector = Injector.create({
      providers: [
        { provide: HolidayListService, useValue: { create: createMock } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new HolidayListFormComponent());
    comp.form.name = 'MY Public Holidays 2026';
    comp.save();

    expect(createMock).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'comp-1',
      name: 'MY Public Holidays 2026',
    }));
  });
});
