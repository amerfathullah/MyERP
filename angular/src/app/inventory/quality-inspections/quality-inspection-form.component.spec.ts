import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { QualityInspectionFormComponent } from './quality-inspection-form.component';
import { QualityInspectionService } from '../../proxy/inventory';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { ItemService } from '../../proxy/inventory/item.service';

describe('QualityInspectionFormComponent', () => {
  it('prefills item, inspection type, and reference from query params and submits them', () => {
    const queryMap = new Map<string, string>([
      ['itemId', 'sfg-1'],
      ['inspectionType', '2'],
      ['referenceType', 'JobCard'],
      ['referenceId', 'jc-1'],
      ['batchNo', 'B-01'],
    ]);
    const qiServiceMock = { create: vi.fn().mockReturnValue(of({ id: 'qi-1' })) };
    const routerMock = { navigate: vi.fn() };
    const itemServiceMock = { getList: vi.fn().mockReturnValue(of({ items: [] })) };

    const injector = Injector.create({
      providers: [
        { provide: QualityInspectionService, useValue: qiServiceMock },
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: { get: (k: string) => queryMap.get(k) ?? null } } } },
        { provide: Router, useValue: routerMock },
        { provide: CompanyContextService, useValue: { currentCompanyId: () => 'co-1' } },
        { provide: ItemService, useValue: itemServiceMock },
        { provide: ToasterService, useValue: { success: vi.fn(), error: vi.fn() } },
      ],
    });

    const comp = runInInjectionContext(injector, () => new QualityInspectionFormComponent());
    comp.ngOnInit();

    expect(comp.form.itemId).toBe('sfg-1');
    expect(comp.form.inspectionType).toBe(2);
    expect(comp.form.referenceType).toBe('JobCard');
    expect(comp.form.referenceId).toBe('jc-1');
    expect(comp.form.batchNo).toBe('B-01');

    comp.save();
    expect(qiServiceMock.create).toHaveBeenCalledWith(expect.objectContaining({
      companyId: 'co-1',
      itemId: 'sfg-1',
      inspectionType: 2,
      referenceType: 'JobCard',
      referenceId: 'jc-1',
      batchNo: 'B-01',
    }));
  });
});
