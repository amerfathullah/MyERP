import { Injector, runInInjectionContext } from '@angular/core';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { InstallationNoteListComponent } from './installation-note-list.component';
import { InstallationNoteService } from '../../proxy/sales/installation-note.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('InstallationNoteListComponent', () => {
  it('resets page and passes selected status filter to getList', () => {
    const inMock = { getList: vi.fn().mockReturnValue(of({ items: [], totalCount: 0 })) };
    const injector = Injector.create({
      providers: [
        { provide: InstallationNoteService, useValue: inMock },
        { provide: CustomerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new InstallationNoteListComponent());
    comp.currentPage = 2;
    comp.selectedStatus = 'Submitted';
    comp.onStatusFilterChange();

    expect(comp.currentPage).toBe(0);
    expect(inMock.getList).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'co-1',
      status: 'Submitted',
      skipCount: 0,
    }));
  });
});
