import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ProspectFormComponent } from './prospect-form.component';
import { ProspectService } from '../../proxy/crm/prospect.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('ProspectFormComponent', () => {
  it('passes active companyId from CompanyContextService when creating a prospect', () => {
    const prospectServiceMock = {
      get: vi.fn(),
      create: vi.fn().mockReturnValue(of({ id: 'pros-1' })),
      update: vi.fn().mockReturnValue(of({ id: 'pros-1' })),
    };

    const injector = Injector.create({
      providers: [
        FormBuilder,
        { provide: ProspectService, useValue: prospectServiceMock },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null } } } },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'comp-1' } },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ProspectFormComponent());
    comp.ngOnInit();
    comp.form.patchValue({ prospectName: 'Acme Prospect', industry: 'Software' });
    comp.save();

    expect(prospectServiceMock.create).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'comp-1',
      prospectName: 'Acme Prospect',
      industry: 'Software',
    }));
  });
});
