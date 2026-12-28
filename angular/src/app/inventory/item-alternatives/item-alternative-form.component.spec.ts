import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { ToasterService } from '@abp/ng.theme.shared';
import { of } from 'rxjs';
import { describe, it, expect, vi } from 'vitest';
import { ItemAlternativeFormComponent } from './item-alternative-form.component';
import { ItemAlternativeService } from '../../proxy/inventory/item-alternative.service';
import { ItemService } from '../../proxy/inventory/item.service';
import { CompanyContextService } from '../../shared/services/company-context.service';

describe('ItemAlternativeFormComponent', () => {
  it('excludes selected base item from availableAlternativeItems and blocks same-item submission', () => {
    const serviceMock = {
      get: vi.fn(),
      create: vi.fn().mockReturnValue(of({ id: 'ia-1' })),
      update: vi.fn(),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useValue: new FormBuilder() },
        { provide: Router, useValue: { navigate: vi.fn() } },
        { provide: ActivatedRoute, useValue: { snapshot: { params: {} } } },
        { provide: ItemAlternativeService, useValue: serviceMock },
        {
          provide: ItemService,
          useValue: {
            getList: vi.fn().mockReturnValue(of({
              items: [
                { id: 'item-a', itemCode: 'A', itemName: 'Item A' },
                { id: 'item-b', itemCode: 'B', itemName: 'Item B' },
              ],
            })),
          },
        },
        { provide: CompanyContextService, useValue: { selectedCompanyId: () => 'co-1' } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ItemAlternativeFormComponent());
    comp.ngOnInit();

    comp.form.patchValue({ itemId: 'item-a', alternativeItemId: 'item-a' });
    expect(comp.availableAlternativeItems.map(i => i.id)).toEqual(['item-b']);

    comp.save();
    expect(toasterMock.error).toHaveBeenCalledWith('::AlternativeItemCannotBeSameAsBase');
    expect(serviceMock.create).not.toHaveBeenCalled();
  });
});
