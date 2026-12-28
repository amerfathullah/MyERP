import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ItemManufacturerFormComponent } from './item-manufacturer-form.component';
import { ItemManufacturerService } from '../../proxy/inventory/item-manufacturer.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { ManufacturerService } from '../../proxy/inventory/manufacturer.service';
import { CompanyService } from '../../proxy/core/company.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('ItemManufacturerFormComponent', () => {
  it('trims manufacturerPartNo and blocks whitespace-only part numbers before saving', () => {
    const serviceMock = {
      get: vi.fn(),
      create: vi.fn().mockReturnValue(of({ id: 'im-1' })),
      update: vi.fn(),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => null } } } },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ItemManufacturerService, useValue: serviceMock },
        { provide: ItemService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: ManufacturerService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [] })) } },
        { provide: CompanyService, useValue: { getList: vi.fn().mockReturnValue(of({ items: [{ id: 'co-1' }] })) } },
        { provide: CompanyContextService, useValue: { load: vi.fn(), currentCompanyId: () => 'co-1' } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ItemManufacturerFormComponent());
    comp.ngOnInit();

    comp.form.patchValue({
      companyId: 'co-1',
      itemId: 'item-1',
      manufacturerId: 'mfr-1',
      manufacturerPartNo: '   ',
    });
    comp.save();
    expect(toasterMock.error).toHaveBeenCalledWith('::RequiredField');
    expect(serviceMock.create).not.toHaveBeenCalled();

    comp.form.patchValue({ manufacturerPartNo: '  PN-99  ', description: '  OEM  ' });
    comp.save();
    expect(serviceMock.create).toHaveBeenCalledWith(expect.objectContaining({
      manufacturerPartNo: 'PN-99',
      description: 'OEM',
    }));
  });
});
