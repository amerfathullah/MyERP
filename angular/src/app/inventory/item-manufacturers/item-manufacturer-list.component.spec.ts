import { describe, it, expect, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { Confirmation, ConfirmationService, ToasterService } from '@abp/ng.theme.shared';
import { of, throwError } from 'rxjs';
import { filterItemManufacturers, ItemManufacturerListComponent } from './item-manufacturer-list.component';
import { ItemManufacturerService } from '../../proxy/inventory/item-manufacturer.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import type { ItemManufacturerDto } from '../../proxy/inventory/models';

describe('ItemManufacturerListComponent', () => {
  const rows: ItemManufacturerDto[] = [
    {
      id: 'im-1',
      companyId: 'comp-1',
      itemCode: 'CPU-01',
      itemName: 'Core Processor',
      manufacturerShortName: 'INTEL',
      manufacturerPartNo: 'BX8071514700K',
      isDefault: true,
    },
    {
      id: 'im-2',
      companyId: 'comp-2',
      itemCode: 'MEM-16',
      itemName: 'DDR5 16GB',
      manufacturerShortName: 'SAMSUNG',
      manufacturerPartNo: 'M323R2GA3BB0',
      isDefault: false,
    },
  ];

  it('scopes by company and filters by part number, item, or manufacturer', () => {
    expect(filterItemManufacturers(rows, '', 'comp-1')).toHaveLength(1);
    expect(filterItemManufacturers(rows, 'samsung', '')).toHaveLength(1);
    expect(filterItemManufacturers(rows, 'BX807', 'comp-1')[0].id).toBe('im-1');
  });

  it('surfaces error toast when deleting an item manufacturer fails', () => {
    const serviceMock = {
      getList: vi.fn().mockReturnValue(of({ items: [] })),
      delete: vi.fn().mockReturnValue(throwError(() => ({ error: { error: { message: 'Delete failed' } } }))),
    };
    const toasterMock = { success: vi.fn(), error: vi.fn() };
    const injector = Injector.create({
      providers: [
        { provide: ItemManufacturerService, useValue: serviceMock },
        { provide: CompanyContextService, useValue: { load: vi.fn(), currentCompanyId: () => 'comp-1' } },
        { provide: ConfirmationService, useValue: { warn: vi.fn().mockReturnValue(of(Confirmation.Status.confirm)) } },
        { provide: ToasterService, useValue: toasterMock },
      ],
    });

    const comp = runInInjectionContext(injector, () => new ItemManufacturerListComponent());
    comp.remove(rows[0]);
    expect(toasterMock.error).toHaveBeenCalledWith('Delete failed');
  });
});
